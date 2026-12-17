// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SilentNotes.Models;
using SilentNotes.Workers;
using TL;
using WTelegram;


namespace SilentNotes.Services
{
    public abstract partial class TelegramServiceBase
    {
        /// <inheritdoc/>
        public IReadOnlyList<TelegramChatModel> GetChats(string accountId = null)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime))
                return Array.Empty<TelegramChatModel>();
            lock (runtime.Gate)
            {
                return DeduplicateChats(runtime.Chats).ToList();
            }
        }

        private static List<TelegramChatModel> DeduplicateChats(IEnumerable<TelegramChatModel> chats)
        {
            var result = new List<TelegramChatModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (TelegramChatModel chat in chats ?? Enumerable.Empty<TelegramChatModel>())
            {
                if (chat == null || string.IsNullOrEmpty(chat.Id))
                    continue;
                if (!seen.Add(chat.Id))
                    continue;
                result.Add(chat);
            }
            return result;
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> RefreshChatsAsync(string accountId = null, CancellationToken cancellationToken = default)
        {
            string resolvedAccountId = accountId;
            if (string.IsNullOrEmpty(resolvedAccountId))
                resolvedAccountId = LoadStore().ActiveAccountId;

            if (!IsLiveConnected(resolvedAccountId))
            {
                if (_internetStateService != null && !_internetStateService.IsInternetConnected())
                {
                    return TelegramOperationResult.Fail(
                        "No internet connection. Tap Refresh when you are back online.",
                        TelegramAuthState.Error);
                }

                // ConnectAccountAsync already loads dialogs after a successful resume.
                return await ConnectAccountAsync(resolvedAccountId, cancellationToken).ConfigureAwait(false);
            }

            if (!TryGetRuntime(resolvedAccountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            return await RefreshChatsCoreAsync(runtime, cancellationToken).ConfigureAwait(false);
        }

        private bool IsLiveConnected(string accountId)
        {
            return !string.IsNullOrEmpty(accountId)
                && _runtimes.TryGetValue(accountId, out AccountRuntime existing)
                && existing.Client != null
                && existing.AuthState == TelegramAuthState.Ready
                && !existing.Client.Disconnected;
        }

        private async Task<TelegramOperationResult> RefreshChatsCoreAsync(
            AccountRuntime runtime,
            CancellationToken cancellationToken = default)
        {
            if (runtime?.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                return await RefreshChatsCoreOnceAsync(runtime, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPlatformLoggerException(ex))
            {
                EnsureCompatibleLogging();
                try
                {
                    return await RefreshChatsCoreOnceAsync(runtime, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception retryEx)
                {
                    AnoteFileLog.Error("Tg", "RefreshChats retry failed", retryEx);
                    return TelegramOperationResult.Fail(retryEx.Message, runtime.AuthState);
                }
            }
            catch (Exception ex)
            {
                if (IsLikelyDeadConnection(ex, runtime))
                {
                    await DisconnectAccountAsync(runtime.AccountId).ConfigureAwait(false);
                    AnoteFileLog.Warn("Tg", "RefreshChats: connection dropped");
                    return TelegramOperationResult.Fail(
                        "Telegram connection dropped. Tap Refresh to reconnect.",
                        TelegramAuthState.Error);
                }
                if (ex is TimeoutException)
                    AnoteFileLog.Warn("Tg", "RefreshChats timed out: " + ex.Message);
                else
                    AnoteFileLog.Error("Tg", "RefreshChats failed", ex);
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        private async Task<TelegramOperationResult> RefreshChatsCoreOnceAsync(
            AccountRuntime runtime,
            CancellationToken cancellationToken)
        {
            EnsureCompatibleLogging();
            // folder 0 = main list, folder 1 = Archived chats
            Messages_Dialogs mainDialogs = await WithTimeout(
                runtime.Client.Messages_GetAllDialogs(0),
                NetworkOperationTimeout,
                "Loading chats timed out. Tap Refresh.",
                cancellationToken).ConfigureAwait(false);
            Messages_Dialogs archivedDialogs = await WithTimeout(
                runtime.Client.Messages_GetAllDialogs(1),
                NetworkOperationTimeout,
                "Loading chats timed out. Tap Refresh.",
                cancellationToken).ConfigureAwait(false);
            CollectPeers(runtime, mainDialogs.users, mainDialogs.chats);
            CollectPeers(runtime, archivedDialogs.users, archivedDialogs.chats);

            var chats = new List<TelegramChatModel>();
            AppendDialogs(runtime, mainDialogs, archived: false, chats);
            AppendDialogs(runtime, archivedDialogs, archived: true, chats);

            chats = DeduplicateChats(chats)
                .OrderByDescending(c => c.IsPinned)
                .ThenByDescending(c => c.LastMessageAt)
                .ToList();

            lock (runtime.Gate)
            {
                runtime.Chats.Clear();
                runtime.Chats.AddRange(chats);
            }

            RaiseChatsChanged();
            _ = EnrichBotAppsAsync(runtime);
            return TelegramOperationResult.Ok(runtime.AuthState);
        }

        private static bool IsLikelyDeadConnection(Exception ex, AccountRuntime runtime)
        {
            if (runtime?.Client != null && runtime.Client.Disconnected)
                return true;
            if (ex is TimeoutException or IOException or ObjectDisposedException)
                return true;
            return IsLikelyDeadConnectionMessage(ex?.Message);
        }

        private async Task EnrichBotAppsAsync(AccountRuntime runtime)
        {
            if (runtime?.Client == null)
                return;

            List<TelegramChatModel> bots;
            lock (runtime.Gate)
            {
                bots = runtime.Chats.Where(c => c.IsBot && !c.HasBotApp).ToList();
            }

            bool any = false;
            foreach (TelegramChatModel bot in bots)
            {
                try
                {
                    if (!runtime.PeerByChatKey.TryGetValue(bot.Id, out IPeerInfo peerInfo) || peerInfo is not User user || !user.IsBot)
                        continue;

                    Users_UserFull full = await runtime.Client.Users_GetFullUser(new InputUser(user.id, user.access_hash))
                        .ConfigureAwait(false);
                    if (full?.full_user?.bot_info?.menu_button is BotMenuButton menu
                        && !string.IsNullOrWhiteSpace(menu.url))
                    {
                        bot.HasBotApp = true;
                        bot.BotAppLabel = string.IsNullOrWhiteSpace(menu.text) ? "Open" : menu.text;
                        any = true;
                    }
                }
                catch (Exception)
                {
                }
            }

            if (any)
                RaiseChatsChanged();
        }

        private void AppendDialogs(
            AccountRuntime runtime,
            Messages_Dialogs dialogs,
            bool archived,
            List<TelegramChatModel> chats)
        {
            if (dialogs == null)
                return;

            var messagesByPeer = dialogs.Messages?
                .OfType<Message>()
                .GroupBy(m => BuildChatKey(m.Peer))
                .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.id).First(), StringComparer.Ordinal)
                ?? new Dictionary<string, Message>(StringComparer.Ordinal);

            foreach (DialogBase dialogBase in dialogs.Dialogs ?? Array.Empty<DialogBase>())
            {
                if (dialogBase is not Dialog dialog)
                    continue;

                IPeerInfo peerInfo = dialogs.UserOrChat(dialog);
                if (peerInfo == null)
                    continue;

                string chatKey = BuildChatKey(dialog.Peer);
                var chat = MapChat(dialog, peerInfo, chatKey, archived);
                if (messagesByPeer.TryGetValue(chatKey, out Message top))
                {
                    chat.LastMessageAt = top.date;
                    chat.LastMessagePreview = BuildMessagePreview(top);
                }
                chats.Add(chat);
                runtime.PeerByChatKey[chatKey] = peerInfo;
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> OpenChatAsync(
            string chatKey,
            string accountId = null,
            int limit = 40,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey))
                return TelegramOperationResult.Fail("Chat key is required.");

            string resolvedAccountId = accountId;
            if (string.IsNullOrEmpty(resolvedAccountId))
                resolvedAccountId = LoadStore().ActiveAccountId;

            TelegramOperationResult connected = await EnsureConnectedAsync(resolvedAccountId, cancellationToken)
                .ConfigureAwait(false);
            if (!connected.Success)
                return connected;

            if (!TryGetRuntime(resolvedAccountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                Messages_MessagesBase history = await WithTimeout(
                    runtime.Client.Messages_GetHistory(
                        peer,
                        limit: Math.Clamp(limit, 1, 100)),
                    NetworkOperationTimeout,
                    "Loading messages timed out. Tap Refresh.",
                    cancellationToken).ConfigureAwait(false);

                CollectPeersFromMessages(runtime, history);

                var mapped = new List<TelegramMessageModel>();
                foreach (MessageBase msgBase in history.Messages ?? Array.Empty<MessageBase>())
                {
                    if (msgBase is not Message msg)
                        continue;
                    TelegramMessageModel model = MapMessage(runtime, msg, chatKey);
                    mapped.Add(model);
                }

                // Latest messages first (top of the conversation view).
                mapped = mapped
                    .GroupBy(m => m.Id)
                    .Select(g => g.First())
                    .OrderByDescending(m => m.Date)
                    .ThenByDescending(m => m.Id)
                    .ToList();
                EnrichReplyMetadata(mapped);

                int pageSize = Math.Clamp(limit, 1, 100);
                lock (runtime.Gate)
                {
                    runtime.OpenChatKey = chatKey;
                    runtime.Messages.Clear();
                    runtime.Messages.AddRange(mapped);
                    runtime.HasMoreMessages = mapped.Count >= pageSize;
                }

                RaiseMessagesChanged(chatKey);
                return new TelegramOperationResult
                {
                    Success = true,
                    AuthState = runtime.AuthState,
                    ChatKey = chatKey,
                };
            }
            catch (Exception ex)
            {
                if (IsLikelyDeadConnection(ex, runtime))
                {
                    await DisconnectAccountAsync(runtime.AccountId).ConfigureAwait(false);
                    return TelegramOperationResult.Fail(
                        "Telegram connection dropped. Tap Refresh to reconnect.",
                        TelegramAuthState.Error);
                }
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> OpenTelegramLinkAsync(
            string linkOrPath,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (!Workers.TelegramLinkParser.TryParse(linkOrPath, out Workers.TelegramLinkParser.ParsedLink parsed))
                return TelegramOperationResult.Fail("Not a Telegram link.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                if (!string.IsNullOrEmpty(parsed.Username))
                {
                    Contacts_ResolvedPeer resolved = await runtime.Client.Contacts_ResolveUsername(parsed.Username)
                        .ConfigureAwait(false);
                    CollectPeers(runtime, resolved.users, resolved.chats);
                    if (resolved.peer == null)
                        return TelegramOperationResult.Fail("Could not resolve @" + parsed.Username, runtime.AuthState);

                    string chatKey = BuildChatKey(resolved.peer);
                    IPeerInfo peerInfo = resolved.UserOrChat
                        ?? (runtime.PeerByChatKey.TryGetValue(chatKey, out IPeerInfo cached) ? cached : null);
                    EnsureChatInList(runtime, chatKey, peerInfo);
                    RaiseChatsChanged();
                    return await OpenChatAsync(chatKey, runtime.AccountId, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(parsed.Phone))
                {
                    Contacts_ResolvedPeer resolved = await runtime.Client.Contacts_ResolvePhone(parsed.Phone)
                        .ConfigureAwait(false);
                    CollectPeers(runtime, resolved.users, resolved.chats);
                    if (resolved.peer == null)
                        return TelegramOperationResult.Fail("Could not resolve phone +" + parsed.Phone, runtime.AuthState);

                    string chatKey = BuildChatKey(resolved.peer);
                    IPeerInfo peerInfo = resolved.UserOrChat
                        ?? (runtime.PeerByChatKey.TryGetValue(chatKey, out IPeerInfo cachedPhone) ? cachedPhone : null);
                    EnsureChatInList(runtime, chatKey, peerInfo);
                    RaiseChatsChanged();
                    return await OpenChatAsync(chatKey, runtime.AccountId, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(parsed.InviteHash))
                {
                    ChatInviteBase invite = await runtime.Client.Messages_CheckChatInvite(parsed.InviteHash)
                        .ConfigureAwait(false);
                    if (invite is ChatInviteAlready already && already.chat != null)
                    {
                        CollectPeers(runtime, null, new Dictionary<long, ChatBase> { [already.chat.ID] = already.chat });
                        string chatKey = BuildChatKeyFromChat(already.chat);
                        EnsureChatInList(runtime, chatKey, already.chat);
                        RaiseChatsChanged();
                        return await OpenChatAsync(chatKey, runtime.AccountId, cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                    }

                    Messages_ChatInviteJoinResult joinResult = await runtime.Client.Messages_ImportChatInvite(parsed.InviteHash)
                        .ConfigureAwait(false);
                    UpdatesBase updates = (joinResult as Messages_ChatInviteJoinResultOk)?.updates;
                    string joinedKey = ExtractChatKeyFromUpdates(runtime, updates);
                    if (string.IsNullOrEmpty(joinedKey))
                        return TelegramOperationResult.Fail("Joined invite but chat was not returned.", runtime.AuthState);

                    RaiseChatsChanged();
                    return await OpenChatAsync(joinedKey, runtime.AccountId, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }

                if (parsed.PrivateChannelId > 0)
                {
                    if (!runtime.ChatsById.TryGetValue(parsed.PrivateChannelId, out ChatBase privateChat)
                        || privateChat == null)
                    {
                        return TelegramOperationResult.Fail(
                            "Private channel is not in your chat list. Open it from Telegram once first.",
                            runtime.AuthState);
                    }

                    string chatKey = BuildChatKeyFromChat(privateChat);
                    EnsureChatInList(runtime, chatKey, privateChat);
                    RaiseChatsChanged();
                    return await OpenChatAsync(chatKey, runtime.AccountId, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }

                return TelegramOperationResult.Fail("Unsupported Telegram link.", runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, GetAuthState(accountId));
            }
        }

        private void EnsureChatInList(AccountRuntime runtime, string chatKey, IPeerInfo peerInfo)
        {
            if (string.IsNullOrEmpty(chatKey) || peerInfo == null)
                return;

            lock (runtime.Gate)
            {
                runtime.PeerByChatKey[chatKey] = peerInfo;
                if (peerInfo is User user)
                    runtime.Users[user.id] = user;
                if (peerInfo is ChatBase chatBase)
                    runtime.ChatsById[chatBase.ID] = chatBase;

                if (runtime.Chats.Any(c => string.Equals(c.Id, chatKey, StringComparison.Ordinal)))
                    return;

                var chat = new TelegramChatModel
                {
                    Id = chatKey,
                    PeerId = peerInfo.ID,
                };
                switch (peerInfo)
                {
                    case User u:
                        chat.Title = FormatUserName(u);
                        chat.IsBot = u.IsBot;
                        chat.PeerType = TelegramPeerTypes.User;
                        break;
                    case Chat basic:
                        chat.Title = basic.Title ?? basic.title ?? string.Empty;
                        chat.IsGroup = true;
                        chat.PeerType = TelegramPeerTypes.Chat;
                        break;
                    case Channel channel:
                        chat.Title = channel.Title ?? string.Empty;
                        chat.IsChannel = channel.IsChannel;
                        chat.IsGroup = channel.IsGroup;
                        chat.PeerType = TelegramPeerTypes.Channel;
                        break;
                    default:
                        chat.Title = peerInfo.ToString() ?? chatKey;
                        chat.PeerType = TelegramPeerTypes.User;
                        break;
                }

                runtime.Chats.Insert(0, chat);
            }
        }

        private string ExtractChatKeyFromUpdates(AccountRuntime runtime, UpdatesBase updates)
        {
            switch (updates)
            {
                case Updates u:
                    CollectPeers(runtime, u.users, u.chats);
                    if (u.chats != null)
                    {
                        foreach (ChatBase chat in u.chats.Values)
                        {
                            if (chat == null || !chat.IsActive)
                                continue;
                            string key = BuildChatKeyFromChat(chat);
                            EnsureChatInList(runtime, key, chat);
                            return key;
                        }
                    }

                    break;
                case UpdatesCombined combined:
                    CollectPeers(runtime, combined.users, combined.chats);
                    if (combined.chats != null)
                    {
                        foreach (ChatBase chat in combined.chats.Values)
                        {
                            if (chat == null || !chat.IsActive)
                                continue;
                            string key = BuildChatKeyFromChat(chat);
                            EnsureChatInList(runtime, key, chat);
                            return key;
                        }
                    }

                    break;
            }

            return null;
        }


        /// <inheritdoc/>
        public void CloseChat(string accountId = null)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime))
                return;
            string previous;
            lock (runtime.Gate)
            {
                previous = runtime.OpenChatKey;
                runtime.OpenChatKey = null;
                runtime.Messages.Clear();
                runtime.HasMoreMessages = false;
            }
            if (!string.IsNullOrEmpty(previous))
                RaiseMessagesChanged(previous);
        }


        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SetChatsPinnedAsync(
            IReadOnlyList<string> chatKeys,
            bool pinned,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);
            if (chatKeys == null || chatKeys.Count == 0)
                return TelegramOperationResult.Ok(runtime.AuthState);

            try
            {
                foreach (string key in chatKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal))
                {
                    InputPeer peer = ResolveInputPeer(runtime, key);
                    await runtime.Client.Messages_ToggleDialogPin(
                        new InputDialogPeer { peer = peer },
                        pinned: pinned).ConfigureAwait(false);
                }

                return await RefreshChatsAsync(runtime.AccountId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task MarkChatReadOnInteractAsync(string chatKey, string accountId = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey))
                return;
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return;

            try
            {
                // ONLY call ReadHistory from user interaction paths — never from update handlers.
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                await runtime.Client.ReadHistory(peer).ConfigureAwait(false);

                lock (runtime.Gate)
                {
                    TelegramChatModel chat = runtime.Chats.FirstOrDefault(c => string.Equals(c.Id, chatKey, StringComparison.Ordinal));
                    if (chat != null)
                        chat.UnreadCount = 0;
                }
                RaiseChatsChanged();
            }
            catch (Exception)
            {
            }
        }


        // Mute-until far enough to act as “forever” (Telegram’s classic max unix timestamp).
        private static readonly DateTime MuteForeverUntil = new DateTime(2038, 1, 19, 3, 14, 7, DateTimeKind.Utc);

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SetChatsArchivedAsync(
            IReadOnlyList<string> chatKeys,
            bool archived,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);
            if (chatKeys == null || chatKeys.Count == 0)
                return TelegramOperationResult.Ok(runtime.AuthState);

            try
            {
                int folderId = archived ? 1 : 0;
                var peers = new List<InputFolderPeer>();
                foreach (string key in chatKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal))
                {
                    InputPeer peer = ResolveInputPeer(runtime, key);
                    peers.Add(new InputFolderPeer { peer = peer, folder_id = folderId });
                }

                if (peers.Count > 0)
                    await runtime.Client.Folders_EditPeerFolders(peers.ToArray()).ConfigureAwait(false);

                return await RefreshChatsAsync(runtime.AccountId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> DeleteChatsForMeAsync(
            IReadOnlyList<string> chatKeys,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);
            if (chatKeys == null || chatKeys.Count == 0)
                return TelegramOperationResult.Ok(runtime.AuthState);

            try
            {
                foreach (string key in chatKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal))
                {
                    InputPeer peer = ResolveInputPeer(runtime, key);
                    if (peer is InputPeerChannel channelPeer)
                    {
                        var inputChannel = new InputChannel(channelPeer.channel_id, channelPeer.access_hash);
                        await runtime.Client.Channels_DeleteHistory(inputChannel, max_id: 0, for_everyone: false)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await runtime.Client.Messages_DeleteHistory(
                            peer,
                            max_id: 0,
                            just_clear: false,
                            revoke: false).ConfigureAwait(false);
                    }
                }

                return await RefreshChatsAsync(runtime.AccountId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SetChatsMutedAsync(
            IReadOnlyList<string> chatKeys,
            bool muted,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);
            if (chatKeys == null || chatKeys.Count == 0)
                return TelegramOperationResult.Ok(runtime.AuthState);

            try
            {
                // TL optional fields are only sent when their has_* flag is set.
                var settings = new InputPeerNotifySettings
                {
                    flags = InputPeerNotifySettings.Flags.has_mute_until,
                    mute_until = muted
                        ? MuteForeverUntil
                        : DateTime.SpecifyKind(DateTime.UnixEpoch, DateTimeKind.Utc),
                };

                var appliedKeys = new List<string>();
                foreach (string key in chatKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal))
                {
                    InputPeer peer = ResolveInputPeer(runtime, key);
                    await runtime.Client.Account_UpdateNotifySettings(
                        new InputNotifyPeer { peer = peer },
                        settings).ConfigureAwait(false);
                    appliedKeys.Add(key);
                }

                // Apply locally immediately so in-app notifications stop before dialogs refresh.
                if (appliedKeys.Count > 0)
                {
                    lock (runtime.Gate)
                    {
                        foreach (string key in appliedKeys)
                        {
                            TelegramChatModel chat = runtime.Chats.FirstOrDefault(c =>
                                string.Equals(c.Id, key, StringComparison.Ordinal));
                            if (chat != null)
                                chat.IsMuted = muted;
                        }
                    }
                    RaiseChatsChanged();
                }

                return await RefreshChatsAsync(runtime.AccountId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        private void ApplyNotifySettingsUpdate(AccountRuntime runtime, UpdateNotifySettings update)
        {
            if (runtime == null || update?.notify_settings == null)
                return;

            Peer peer = null;
            if (update.peer is NotifyPeer notifyPeer)
                peer = notifyPeer.peer;
            else if (update.peer is NotifyForumTopic notifyTopic)
                peer = notifyTopic.peer;

            if (peer == null)
                return;

            string chatKey = BuildChatKey(peer);
            bool isMuted = IsDialogMuted(update.notify_settings);
            lock (runtime.Gate)
            {
                TelegramChatModel chat = runtime.Chats.FirstOrDefault(c =>
                    string.Equals(c.Id, chatKey, StringComparison.Ordinal));
                if (chat == null || chat.IsMuted == isMuted)
                    return;
                chat.IsMuted = isMuted;
            }

            RaiseChatsChanged();
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> MarkChatsReadAsync(
            IReadOnlyList<string> chatKeys,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);
            if (chatKeys == null || chatKeys.Count == 0)
                return TelegramOperationResult.Ok(runtime.AuthState);

            try
            {
                foreach (string key in chatKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal))
                    await MarkChatReadOnInteractAsync(key, runtime.AccountId, cancellationToken).ConfigureAwait(false);

                return await RefreshChatsAsync(runtime.AccountId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramSearchResult> SearchChannelsAndGroupsAsync(
            string query,
            string accountId = null,
            int limit = 40,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(query))
                return TelegramSearchResult.Fail("Enter a search query.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramSearchResult.Fail("Account is not connected.");

            try
            {
                if (limit <= 0)
                    limit = 40;
                Contacts_Found found = await runtime.Client.Contacts_Search(query.Trim(), limit)
                    .ConfigureAwait(false);
                CollectPeers(runtime, found?.users, found?.chats);

                var hits = new List<TelegramSearchHitModel>();
                var seen = new HashSet<string>(StringComparer.Ordinal);

                void AddPeer(Peer peer)
                {
                    if (peer == null)
                        return;
                    IPeerInfo info = found.UserOrChat(peer);
                    if (info == null)
                        return;

                    string chatKey = BuildChatKey(peer);
                    if (!seen.Add(chatKey))
                        return;

                    EnsureChatInList(runtime, chatKey, info);

                    if (info is Channel channel)
                    {
                        hits.Add(new TelegramSearchHitModel
                        {
                            Kind = channel.IsGroup ? TelegramSearchKinds.Group : TelegramSearchKinds.Channel,
                            ChatKey = chatKey,
                            Title = channel.Title ?? string.Empty,
                            Username = channel.MainUsername ?? channel.username ?? string.Empty,
                            Preview = channel.IsGroup ? "Group / supergroup" : "Channel",
                        });
                    }
                    else if (info is Chat basic)
                    {
                        hits.Add(new TelegramSearchHitModel
                        {
                            Kind = TelegramSearchKinds.Group,
                            ChatKey = chatKey,
                            Title = basic.Title ?? basic.title ?? string.Empty,
                            Preview = "Group",
                        });
                    }
                    // Skip users — this search mode is channels/groups only.
                }

                if (found?.results != null)
                {
                    foreach (Peer peer in found.results)
                        AddPeer(peer);
                }

                if (found?.my_results != null)
                {
                    foreach (Peer peer in found.my_results)
                        AddPeer(peer);
                }

                // Also surface chats from the chats dictionary that match the query text.
                if (found?.chats != null)
                {
                    foreach (ChatBase chat in found.chats.Values)
                    {
                        if (chat == null || !chat.IsActive)
                            continue;
                        string chatKey = BuildChatKeyFromChat(chat);
                        if (!seen.Add(chatKey))
                            continue;
                        EnsureChatInList(runtime, chatKey, chat);
                        if (chat is Channel channel)
                        {
                            hits.Add(new TelegramSearchHitModel
                            {
                                Kind = channel.IsGroup ? TelegramSearchKinds.Group : TelegramSearchKinds.Channel,
                                ChatKey = chatKey,
                                Title = channel.Title ?? string.Empty,
                                Username = channel.MainUsername ?? channel.username ?? string.Empty,
                                Preview = channel.IsGroup ? "Group / supergroup" : "Channel",
                            });
                        }
                        else if (chat is Chat basic)
                        {
                            hits.Add(new TelegramSearchHitModel
                            {
                                Kind = TelegramSearchKinds.Group,
                                ChatKey = chatKey,
                                Title = basic.Title ?? basic.title ?? string.Empty,
                                Preview = "Group",
                            });
                        }
                    }
                }

                return TelegramSearchResult.Ok(hits);
            }
            catch (Exception ex)
            {
                return TelegramSearchResult.Fail(ex.Message);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramSearchResult> SearchPublicPostsAsync(
            string query,
            string accountId = null,
            int limit = 40,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(query))
                return TelegramSearchResult.Fail("Enter a search query.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramSearchResult.Fail("Account is not connected.");

            try
            {
                if (limit <= 0)
                    limit = 40;

                string trimmed = query.Trim();
                string hashtag = null;
                string textQuery = trimmed;
                if (trimmed.StartsWith("#", StringComparison.Ordinal) && trimmed.Length > 1 && !trimmed.Contains(' '))
                {
                    hashtag = trimmed.TrimStart('#');
                    textQuery = null;
                }

                Messages_MessagesBase result = await runtime.Client.Channels_SearchPosts(
                    offset_rate: 0,
                    offset_peer: null,
                    offset_id: 0,
                    limit: limit,
                    hashtag: hashtag,
                    query: textQuery).ConfigureAwait(false);

                CollectPeersFromMessages(runtime, result);
                var hits = new List<TelegramSearchHitModel>();
                Message[] messages = result switch
                {
                    Messages_Messages mm => mm.messages?.OfType<Message>().ToArray() ?? Array.Empty<Message>(),
                    Messages_ChannelMessages cm => cm.messages?.OfType<Message>().ToArray() ?? Array.Empty<Message>(),
                    _ => Array.Empty<Message>(),
                };

                foreach (Message msg in messages)
                {
                    if (msg == null)
                        continue;
                    string chatKey = BuildChatKey(msg.Peer);
                    IPeerInfo peerInfo = null;
                    runtime.PeerByChatKey.TryGetValue(chatKey, out peerInfo);
                    if (peerInfo != null)
                        EnsureChatInList(runtime, chatKey, peerInfo);

                    string title = ResolvePeerDisplayName(runtime, msg.Peer);
                    string username = string.Empty;
                    if (peerInfo is Channel ch)
                        username = ch.MainUsername ?? ch.username ?? string.Empty;

                    hits.Add(new TelegramSearchHitModel
                    {
                        Kind = TelegramSearchKinds.Post,
                        ChatKey = chatKey,
                        Title = title,
                        Username = username,
                        Preview = BuildMessagePreview(msg),
                        MessageId = msg.id,
                        Date = msg.date,
                    });
                }

                return TelegramSearchResult.Ok(hits);
            }
            catch (RpcException ex) when (
                ex.Code == 403
                || (ex.Message != null && ex.Message.IndexOf("PREMIUM", StringComparison.OrdinalIgnoreCase) >= 0)
                || (ex.Message != null && ex.Message.IndexOf("PAYMENT", StringComparison.OrdinalIgnoreCase) >= 0)
                || (ex.Message != null && ex.Message.IndexOf("FLOOD", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return TelegramSearchResult.Fail(
                    "Posts search needs Telegram Premium (or free search slots / Stars). " + ex.Message);
            }
            catch (Exception ex)
            {
                return TelegramSearchResult.Fail(ex.Message);
            }
        }

    }
}
