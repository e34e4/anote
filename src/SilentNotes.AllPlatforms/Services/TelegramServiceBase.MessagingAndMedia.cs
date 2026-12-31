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
        public bool HasMoreMessages(string chatKey = null, string accountId = null)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime))
                return false;
            lock (runtime.Gate)
            {
                if (!string.IsNullOrEmpty(chatKey)
                    && !string.Equals(chatKey, runtime.OpenChatKey, StringComparison.Ordinal))
                    return false;
                return runtime.HasMoreMessages;
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> LoadOlderMessagesAsync(
            string chatKey,
            string accountId = null,
            int limit = 40,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey))
                return TelegramOperationResult.Fail("Chat key is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            int oldestId;
            lock (runtime.Gate)
            {
                if (!string.Equals(runtime.OpenChatKey, chatKey, StringComparison.Ordinal))
                    return TelegramOperationResult.Fail("Chat is not open.");
                if (!runtime.HasMoreMessages || runtime.Messages.Count == 0)
                    return TelegramOperationResult.Ok(runtime.AuthState);
                oldestId = runtime.Messages.Min(m => m.Id);
            }

            try
            {
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                int pageSize = Math.Clamp(limit, 1, 100);
                Messages_MessagesBase history = await runtime.Client.Messages_GetHistory(
                    peer,
                    offset_id: oldestId,
                    limit: pageSize).ConfigureAwait(false);

                CollectPeersFromMessages(runtime, history);

                var mapped = new List<TelegramMessageModel>();
                foreach (MessageBase msgBase in history.Messages ?? Array.Empty<MessageBase>())
                {
                    if (msgBase is not Message msg)
                        continue;
                    if (msg.id >= oldestId)
                        continue;
                    mapped.Add(MapMessage(runtime, msg, chatKey));
                }

                mapped = mapped
                    .GroupBy(m => m.Id)
                    .Select(g => g.First())
                    .OrderByDescending(m => m.Date)
                    .ThenByDescending(m => m.Id)
                    .ToList();

                lock (runtime.Gate)
                {
                    var existing = new HashSet<int>(runtime.Messages.Select(m => m.Id));
                    foreach (TelegramMessageModel model in mapped)
                    {
                        if (existing.Add(model.Id))
                            runtime.Messages.Add(model);
                    }
                    runtime.Messages.Sort((a, b) =>
                    {
                        int cmp = b.Date.CompareTo(a.Date);
                        return cmp != 0 ? cmp : b.Id.CompareTo(a.Id);
                    });
                    EnrichReplyMetadata(runtime.Messages);
                    runtime.HasMoreMessages = mapped.Count >= pageSize;
                }

                RaiseMessagesChanged(chatKey);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> ForwardMessageAsync(
            string fromChatKey,
            int messageId,
            string toChatKey,
            bool dropAuthor,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(fromChatKey) || string.IsNullOrEmpty(toChatKey) || messageId <= 0)
                return TelegramOperationResult.Fail("Forward requires source, target, and message id.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                InputPeer from = ResolveInputPeer(runtime, fromChatKey);
                InputPeer to = ResolveInputPeer(runtime, toChatKey);
                long randomId = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0);
                await runtime.Client.Messages_ForwardMessages(
                    from_peer: from,
                    id: new[] { messageId },
                    random_id: new[] { randomId },
                    to_peer: to,
                    drop_author: dropAuthor).ConfigureAwait(false);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> DeleteMessageForMeAsync(
            string chatKey,
            int messageId,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey) || messageId <= 0)
                return TelegramOperationResult.Fail("Message id is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                if (peer is InputPeerChannel channelPeer)
                {
                    var inputChannel = new InputChannel(channelPeer.channel_id, channelPeer.access_hash);
                    await runtime.Client.Channels_DeleteMessages(inputChannel, new[] { messageId }).ConfigureAwait(false);
                }
                else
                {
                    await runtime.Client.Messages_DeleteMessages(new[] { messageId }, revoke: false).ConfigureAwait(false);
                }

                lock (runtime.Gate)
                {
                    if (string.Equals(runtime.OpenChatKey, chatKey, StringComparison.Ordinal))
                        runtime.Messages.RemoveAll(m => m.Id == messageId);
                }
                RaiseMessagesChanged(chatKey);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> EditMessageTextAsync(
            string chatKey,
            int messageId,
            string newText,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey) || messageId <= 0)
                return TelegramOperationResult.Fail("Message id is required.");
            if (string.IsNullOrWhiteSpace(newText))
                return TelegramOperationResult.Fail("Edited text is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                UpdatesBase updates = await runtime.Client.Messages_EditMessage(
                    peer,
                    messageId,
                    message: newText.Trim()).ConfigureAwait(false);

                Message edited = null;
                if (updates is Updates upd)
                    edited = upd.UpdateList?.OfType<UpdateEditMessage>().Select(u => u.message).OfType<Message>().FirstOrDefault()
                        ?? upd.UpdateList?.OfType<UpdateEditChannelMessage>().Select(u => u.message).OfType<Message>().FirstOrDefault();
                else if (updates is UpdateShortSentMessage)
                {
                    // Rare for edits; fall through to local patch.
                }

                lock (runtime.Gate)
                {
                    TelegramMessageModel existing = runtime.Messages.FirstOrDefault(m => m.Id == messageId);
                    if (edited != null)
                    {
                        TelegramMessageModel mapped = MapMessage(runtime, edited, chatKey);
                        int idx = runtime.Messages.FindIndex(m => m.Id == messageId);
                        if (idx >= 0)
                            runtime.Messages[idx] = mapped;
                    }
                    else if (existing != null)
                    {
                        existing.Text = newText.Trim();
                        existing.FormattedText = TelegramTextUtils.ReplaceEmojisWithSymbolic(existing.Text);
                    }
                }

                RaiseMessagesChanged(chatKey);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> ToggleLikeReactionAsync(
            string chatKey,
            int messageId,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(chatKey) || messageId <= 0)
                return TelegramOperationResult.Fail("Message id is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                bool hasMine;
                lock (runtime.Gate)
                {
                    TelegramMessageModel existing = runtime.Messages.FirstOrDefault(m => m.Id == messageId);
                    hasMine = existing?.HasMyReaction == true;
                }

                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                Reaction[] reactions = hasMine
                    ? Array.Empty<Reaction>()
                    : new Reaction[] { new ReactionEmoji { emoticon = "👍" } };

                UpdatesBase updates = await runtime.Client.Messages_SendReaction(
                    peer,
                    messageId,
                    reaction: reactions,
                    add_to_recent: true).ConfigureAwait(false);

                MessageReactions newReactions = null;
                if (updates is Updates upd)
                {
                    newReactions = upd.UpdateList?.OfType<UpdateMessageReactions>()
                        .Where(u => u.msg_id == messageId)
                        .Select(u => u.reactions)
                        .FirstOrDefault();
                }

                lock (runtime.Gate)
                {
                    TelegramMessageModel existing = runtime.Messages.FirstOrDefault(m => m.Id == messageId);
                    if (existing != null)
                    {
                        if (newReactions != null)
                            ApplyReactions(existing, newReactions);
                        else
                        {
                            existing.HasMyReaction = !hasMine;
                            existing.ReactionCount = Math.Max(0, existing.ReactionCount + (hasMine ? -1 : 1));
                        }
                    }
                }

                RaiseMessagesChanged(chatKey);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }


        /// <inheritdoc/>
        public IReadOnlyList<TelegramMessageModel> GetMessages(string chatKey = null, string accountId = null)
        {
            if (!TryGetRuntime(accountId, out AccountRuntime runtime))
                return Array.Empty<TelegramMessageModel>();
            lock (runtime.Gate)
            {
                if (!string.IsNullOrEmpty(chatKey) && !string.Equals(chatKey, runtime.OpenChatKey, StringComparison.Ordinal))
                    return Array.Empty<TelegramMessageModel>();
                return runtime.Messages.ToList();
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SendTextMessageAsync(
            string chatKey,
            string text,
            string accountId = null,
            int replyToMsgId = 0,
            TelegramTextFormat format = TelegramTextFormat.MarkdownLite,
            bool useTelegramMarkdownV2 = false,
            bool silent = true,
            DateTimeOffset? scheduleAt = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(text))
                return TelegramOperationResult.Fail("Message text is required.");
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                string plain = text;
                MessageEntity[] entities = null;

                if (useTelegramMarkdownV2)
                {
                    // Prefer WTelegram MarkdownV2 helpers when explicitly requested.
                    plain = text;
                    entities = Markdown.MarkdownToEntities(runtime.Client, ref plain);
                }
                else if (format.HasFlag(TelegramTextFormat.MarkdownLite) || format == TelegramTextFormat.None)
                {
                    var parsed = TelegramTextUtils.ParseMarkdownLite(text);
                    plain = parsed.PlainText;
                    entities = ToTlEntities(parsed.Entities);
                }

                DateTime? scheduleDate = ToScheduleDateUtc(scheduleAt);

                // NEVER call Messages_SetTyping. Default silent=true → no notification sound for peers.
                UpdatesBase updates = await runtime.Client.Messages_SendMessage(
                    peer,
                    plain,
                    NewSendRandomId(),
                    reply_to: BuildReplyTo(replyToMsgId),
                    entities: entities,
                    schedule_date: scheduleDate,
                    silent: silent).ConfigureAwait(false);

                // Scheduled messages live in the scheduled folder — only append when sent now.
                if (scheduleDate == null)
                {
                    Message sent = ExtractSentMessage(updates, plain);
                    if (sent != null)
                    {
                        TelegramMessageModel model = MapMessage(runtime, sent, chatKey);
                        AppendMessage(runtime, chatKey, model);
                    }
                }

                await MarkChatReadOnInteractAsync(chatKey, runtime.AccountId, cancellationToken).ConfigureAwait(false);
                _ = RefreshChatsAsync(runtime.AccountId, cancellationToken);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SendToSavedMessagesAsync(
            string text,
            string accountId = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(text))
                return TelegramOperationResult.Fail("Message text is required.");
            if (text.Length > 4000)
                text = text.Substring(0, 4000);

            if (string.IsNullOrEmpty(accountId))
                accountId = LoadStore()?.ActiveAccountId;
            if (string.IsNullOrEmpty(accountId))
                return TelegramOperationResult.Fail("No Telegram account is set up.");

            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
            {
                TelegramOperationResult connected = await ConnectAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
                if (connected == null || !connected.Success)
                    return connected ?? TelegramOperationResult.Fail("Could not connect Telegram.");
                if (!TryGetRuntime(accountId, out runtime) || runtime.Client == null)
                    return TelegramOperationResult.Fail("Telegram is not connected.");
            }

            try
            {
                // Saved Messages is the user's own chat. Do not send typing or mark other chats read.
                await runtime.Client.Messages_SendMessage(
                    new InputPeerSelf(),
                    text,
                    NewSendRandomId(),
                    silent: true).ConfigureAwait(false);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SendFileAttachmentAsync(
            string chatKey,
            byte[] content,
            string fileName,
            string accountId = null,
            string caption = null,
            int replyToMsgId = 0,
            bool silent = true,
            DateTimeOffset? scheduleAt = null,
            CancellationToken cancellationToken = default)
        {
            return await SendUploadedMediaAsync(
                chatKey, content, fileName, accountId, caption, asPhoto: false, replyToMsgId, silent, scheduleAt, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> SendPhotoAttachmentAsync(
            string chatKey,
            byte[] content,
            string fileName,
            string accountId = null,
            string caption = null,
            int replyToMsgId = 0,
            bool silent = true,
            DateTimeOffset? scheduleAt = null,
            CancellationToken cancellationToken = default)
        {
            return await SendUploadedMediaAsync(
                chatKey, content, fileName, accountId, caption, asPhoto: true, replyToMsgId, silent, scheduleAt, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task<TelegramOperationResult> DownloadMediaAsync(TelegramMediaRef mediaRef, CancellationToken cancellationToken = default)
        {
            if (mediaRef == null)
                return TelegramOperationResult.Fail("Media reference is required.");
            if (string.Equals(mediaRef.MediaKind, TelegramMediaKinds.Sticker, StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaRef.MediaKind, TelegramMediaKinds.Story, StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaRef.MediaKind, TelegramMediaKinds.None, StringComparison.OrdinalIgnoreCase))
            {
                return TelegramOperationResult.Fail("This media kind is not downloadable.");
            }

            if (!TryGetRuntime(mediaRef.AccountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                EnsureDirectories();
                string fileName = string.IsNullOrWhiteSpace(mediaRef.FileName)
                    ? BuildDefaultFileName(mediaRef)
                    : SanitizeFileName(mediaRef.FileName);
                string targetPath = Path.Combine(GetExternalTgRoot(), fileName);
                targetPath = MakeUniquePath(targetPath);

                if (!runtime.MediaCache.TryGetValue(MediaCacheKey(mediaRef), out object mediaObj))
                {
                    // Re-fetch the message to obtain Photo/Document handles.
                    InputPeer peer = ResolveInputPeer(runtime, mediaRef.ChatKey);
                    Messages_MessagesBase history = await runtime.Client.Messages_GetHistory(
                        peer,
                        offset_id: mediaRef.MessageId + 1,
                        limit: 5).ConfigureAwait(false);
                    CollectPeersFromMessages(runtime, history);
                    Message msg = history.Messages?.OfType<Message>().FirstOrDefault(m => m.id == mediaRef.MessageId);
                    if (msg?.media != null)
                    {
                        mediaObj = ExtractDownloadableMedia(msg.media);
                        if (mediaObj != null)
                            runtime.MediaCache[MediaCacheKey(mediaRef)] = mediaObj;
                    }
                }

                if (mediaObj == null)
                    return TelegramOperationResult.Fail("Media is no longer available.");

                await using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (mediaObj is Photo photo)
                        await runtime.Client.DownloadFileAsync(photo, fs).ConfigureAwait(false);
                    else if (mediaObj is Document document)
                        await runtime.Client.DownloadFileAsync(document, fs).ConfigureAwait(false);
                    else
                        return TelegramOperationResult.Fail("Unsupported media type.");
                }

                return new TelegramOperationResult
                {
                    Success = true,
                    AuthState = runtime.AuthState,
                    LocalPath = targetPath,
                };
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Tg", "DownloadMedia failed", ex);
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }


        private void AttachUpdateManager(AccountRuntime runtime)
        {
            string statePath = Path.Combine(GetCacheDirectory(), "updates_" + runtime.AccountId + ".state");
            runtime.UpdateManager = runtime.Client.WithUpdateManager(
                update => OnAccountUpdateAsync(runtime, update),
                statePath);
        }

        private async Task OnAccountUpdateAsync(AccountRuntime runtime, Update update)
        {
            try
            {
                Message msg = null;
                if (update is UpdateNewMessage unm && unm.message is Message m1)
                    msg = m1;
                else if (update is UpdateNewChannelMessage uncm && uncm.message is Message m2)
                    msg = m2;

                if (msg != null)
                {
                    HandleIncomingMessageUpdate(runtime, msg);
                }
                else if (update is UpdateNotifySettings uns)
                {
                    ApplyNotifySettingsUpdate(runtime, uns);
                }
                else if (update is UpdateEditMessage or UpdateEditChannelMessage
                    or UpdateDeleteMessages or UpdateDeleteChannelMessages
                    or UpdateReadHistoryInbox or UpdateReadHistoryOutbox
                    or UpdateReadChannelInbox)
                {
                    // Skip full dialog reloads during short background wake-ups to save battery/data.
                    if (!runtime.IsBackgroundCheck)
                    {
                        // Lightweight refresh of chat list previews; do NOT mark read here.
                        _ = RefreshChatsAsync(runtime.AccountId);
                    }
                }
            }
            catch (Exception)
            {
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        private void HandleIncomingMessageUpdate(AccountRuntime runtime, Message msg)
        {
            string chatKey = BuildChatKey(msg.Peer);
            TelegramMessageModel model = MapMessage(runtime, msg, chatKey);
            bool isOutgoing = msg.flags.HasFlag(Message.Flags.out_);

            bool isMention = model.IsMention
                || (msg.entities?.Any(e => e is MessageEntityMention or MessageEntityMentionName) ?? false);
            bool isReplyToUs = false;
            if (msg.reply_to is MessageReplyHeader reply && reply.reply_to_msg_id != 0)
            {
                lock (runtime.Gate)
                {
                    isReplyToUs = runtime.Messages.Any(m =>
                        m.Id == reply.reply_to_msg_id && m.IsOutgoing
                        && string.Equals(m.ChatKey, chatKey, StringComparison.Ordinal));
                }
            }

            bool isOpen;
            bool isMuted;
            string chatTitle;
            lock (runtime.Gate)
            {
                isOpen = string.Equals(runtime.OpenChatKey, chatKey, StringComparison.Ordinal);
                if (isOpen)
                {
                    runtime.Messages.RemoveAll(m => m.Id == model.Id);
                    runtime.Messages.Add(model);
                    runtime.Messages.Sort((a, b) =>
                    {
                        int cmp = b.Date.CompareTo(a.Date);
                        return cmp != 0 ? cmp : b.Id.CompareTo(a.Id);
                    });
                    EnrichReplyMetadata(runtime.Messages);
                }

                TelegramChatModel chat = runtime.Chats.FirstOrDefault(c => string.Equals(c.Id, chatKey, StringComparison.Ordinal));
                if (chat != null)
                {
                    chat.LastMessageAt = model.Date;
                    chat.LastMessagePreview = string.IsNullOrEmpty(model.Text) ? model.MediaLabel : model.Text;
                    if (!isOutgoing)
                        chat.UnreadCount = Math.Max(0, chat.UnreadCount) + 1;
                    isMuted = chat.IsMuted;
                    chatTitle = chat.Title;
                }
                else
                {
                    isMuted = false;
                    chatTitle = model.FromName;
                }
            }

            if (!isOutgoing)
            {
                if (isMention || isReplyToUs)
                    MentionOrReplyReceived?.Invoke(model);

                // Notify for unmuted chats, and also for mentions/replies even in muted chats.
                if (ShouldNotifyIncomingMessage(isOpen, isMuted, isMention, isReplyToUs))
                {
                    string title = string.IsNullOrWhiteSpace(chatTitle)
                        ? (string.IsNullOrEmpty(model.FromName) ? "Telegram" : model.FromName)
                        : chatTitle;
                    string body = string.IsNullOrEmpty(model.Text) ? model.MediaLabel : model.Text;
                    if (string.IsNullOrEmpty(body))
                        body = "New message";
                    bool silent = msg.flags.HasFlag(Message.Flags.silent);
                    ShowIncomingMessageNotification(title, body, chatKey, silent);
                    Interlocked.Increment(ref runtime.BackgroundNotificationsPosted);
                }
            }

            RaiseChatsChanged();
            if (isOpen)
                RaiseMessagesChanged(chatKey);
        }


        // ---- media send ----

        private async Task<TelegramOperationResult> SendUploadedMediaAsync(
            string chatKey,
            byte[] content,
            string fileName,
            string accountId,
            string caption,
            bool asPhoto,
            int replyToMsgId,
            bool silent,
            DateTimeOffset? scheduleAt,
            CancellationToken cancellationToken)
        {
            if (content == null || content.Length == 0)
                return TelegramOperationResult.Fail("File content is required.");
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = asPhoto ? "photo.jpg" : "file.bin";
            if (!TryGetRuntime(accountId, out AccountRuntime runtime) || runtime.Client == null)
                return TelegramOperationResult.Fail("Account is not connected.", TelegramAuthState.LoggedOut);

            try
            {
                InputPeer peer = ResolveInputPeer(runtime, chatKey);
                await using var stream = new MemoryStream(content, writable: false);
                InputFileBase uploaded = await runtime.Client.UploadFileAsync(stream, fileName).ConfigureAwait(false);

                InputMedia media;
                if (asPhoto)
                {
                    media = new InputMediaUploadedPhoto { file = uploaded };
                }
                else
                {
                    media = new InputMediaUploadedDocument
                    {
                        file = uploaded,
                        mime_type = GuessMime(fileName),
                        attributes = new DocumentAttribute[]
                        {
                            new DocumentAttributeFilename { file_name = fileName },
                        },
                    };
                }

                DateTime? scheduleDate = ToScheduleDateUtc(scheduleAt);
                UpdatesBase updates = await runtime.Client.Messages_SendMedia(
                    peer,
                    media,
                    caption ?? string.Empty,
                    NewSendRandomId(),
                    reply_to: BuildReplyTo(replyToMsgId),
                    schedule_date: scheduleDate,
                    silent: silent).ConfigureAwait(false);

                if (scheduleDate == null)
                {
                    Message sent = ExtractSentMessage(updates, caption ?? string.Empty);
                    if (sent != null)
                        AppendMessage(runtime, chatKey, MapMessage(runtime, sent, chatKey));
                }

                await MarkChatReadOnInteractAsync(chatKey, runtime.AccountId, cancellationToken).ConfigureAwait(false);
                _ = RefreshChatsAsync(runtime.AccountId, cancellationToken);
                return TelegramOperationResult.Ok(runtime.AuthState);
            }
            catch (Exception ex)
            {
                return TelegramOperationResult.Fail(ex.Message, runtime.AuthState);
            }
        }

        private static DateTime? ToScheduleDateUtc(DateTimeOffset? scheduleAt)
        {
            if (!scheduleAt.HasValue)
                return null;
            DateTime utc = scheduleAt.Value.UtcDateTime;
            if (utc <= DateTime.UtcNow.AddSeconds(30))
                return null;
            return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        }

        private static InputReplyTo BuildReplyTo(int replyToMsgId)
        {
            if (replyToMsgId <= 0)
                return null;
            return new InputReplyToMessage { reply_to_msg_id = replyToMsgId };
        }

        private static long NewSendRandomId()
            => BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0);

        private static Message ExtractSentMessage(UpdatesBase updates, string fallbackText)
        {
            if (updates == null)
                return null;

            foreach (Update upd in updates.UpdateList ?? Array.Empty<Update>())
            {
                if (upd is UpdateNewMessage { message: Message m })
                    return m;
                if (upd is UpdateNewChannelMessage { message: Message m2 })
                    return m2;
            }

            if (updates is UpdateShortSentMessage shortSent)
            {
                var msg = new Message
                {
                    id = shortSent.id,
                    date = shortSent.date,
                    message = fallbackText ?? string.Empty,
                    entities = shortSent.entities,
                    media = shortSent.media,
                    flags = Message.Flags.out_,
                };
                return msg;
            }

            return null;
        }


        // ---- misc helpers ----

        private void AppendMessage(AccountRuntime runtime, string chatKey, TelegramMessageModel model)
        {
            lock (runtime.Gate)
            {
                if (string.Equals(runtime.OpenChatKey, chatKey, StringComparison.Ordinal))
                {
                    runtime.Messages.RemoveAll(m => m.Id == model.Id);
                    runtime.Messages.Insert(0, model);
                }
            }
            RaiseMessagesChanged(chatKey);
        }

        private static object ExtractDownloadableMedia(MessageMedia media)
        {
            return media switch
            {
                MessageMediaPhoto photo when photo.photo is Photo p => p,
                MessageMediaDocument doc when doc.document is Document d => d,
                _ => null,
            };
        }

        private static string MediaCacheKey(TelegramMediaRef mediaRef)
            => MediaCacheKey(mediaRef.AccountId, mediaRef.ChatKey, mediaRef.MessageId);

        private static string MediaCacheKey(string accountId, string chatKey, int messageId)
            => (accountId ?? string.Empty) + "|" + (chatKey ?? string.Empty) + "|" + messageId;

        private static string BuildDefaultFileName(TelegramMediaRef mediaRef)
        {
            string ext = mediaRef.MediaKind switch
            {
                TelegramMediaKinds.Photo => ".jpg",
                TelegramMediaKinds.Video => ".mp4",
                TelegramMediaKinds.Gif => ".mp4",
                TelegramMediaKinds.Audio => ".mp3",
                TelegramMediaKinds.Voice => ".ogg",
                _ => ".bin",
            };
            return "tg_" + mediaRef.MessageId + ext;
        }

        private static string SanitizeFileName(string fileName)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '_');
            return string.IsNullOrWhiteSpace(fileName) ? "download.bin" : fileName;
        }

        private static string MakeUniquePath(string path)
        {
            if (!File.Exists(path))
                return path;
            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int i = 1; i < 1000; i++)
            {
                string candidate = Path.Combine(dir, name + "_" + i + ext);
                if (!File.Exists(candidate))
                    return candidate;
            }
            return Path.Combine(dir, name + "_" + Guid.NewGuid().ToString("N") + ext);
        }

        private static string GuessMime(string fileName)
        {
            string ext = Path.GetExtension(fileName)?.ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".mp4" => "video/mp4",
                ".mp3" => "audio/mpeg",
                ".ogg" => "audio/ogg",
                ".pdf" => "application/pdf",
                ".txt" => "text/plain",
                ".zip" => "application/zip",
                _ => "application/octet-stream",
            };
        }

    }
}
