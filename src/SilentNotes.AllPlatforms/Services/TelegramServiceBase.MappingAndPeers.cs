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
        // ---- mapping ----

        private TelegramMessageModel MapMessage(AccountRuntime runtime, Message msg, string chatKey)
        {
            var model = new TelegramMessageModel
            {
                Id = msg.id,
                ChatKey = chatKey,
                Text = msg.message ?? string.Empty,
                IsOutgoing = msg.flags.HasFlag(Message.Flags.out_),
                Date = msg.date,
                IsMention = msg.flags.HasFlag(Message.Flags.mentioned),
            };

            if (msg.from_id != null)
            {
                model.FromId = msg.from_id.ID;
                model.FromName = ResolvePeerDisplayName(runtime, msg.from_id);
            }
            else if (msg.Peer != null)
            {
                model.FromId = msg.Peer.ID;
                model.FromName = ResolvePeerDisplayName(runtime, msg.Peer);
            }

            if (msg.reply_to is MessageReplyHeader replyHdr && replyHdr.flags.HasFlag(MessageReplyHeader.Flags.has_reply_to_msg_id))
            {
                model.ReplyToMsgId = replyHdr.reply_to_msg_id;
                if (!string.IsNullOrEmpty(replyHdr.quote_text))
                    model.ReplyPreview = TelegramTextUtils.FormatPlainPreview(replyHdr.quote_text);

                if (replyHdr.flags.HasFlag(MessageReplyHeader.Flags.has_reply_from) && replyHdr.reply_from != null)
                {
                    MessageFwdHeader fwd = replyHdr.reply_from;
                    if (!string.IsNullOrWhiteSpace(fwd.from_name))
                        model.ReplyFromName = fwd.from_name;
                    else if (!string.IsNullOrWhiteSpace(fwd.post_author))
                        model.ReplyFromName = fwd.post_author;
                    else if (fwd.from_id != null)
                        model.ReplyFromName = ResolvePeerDisplayName(runtime, fwd.from_id);
                }

                // Fill preview/author from an already-loaded message in this chat when available.
                TelegramMessageModel replied;
                lock (runtime.Gate)
                {
                    replied = runtime.Messages.FirstOrDefault(m =>
                        m.Id == model.ReplyToMsgId
                        && string.Equals(m.ChatKey, chatKey, StringComparison.Ordinal));
                }
                ApplyReplySource(model, replied);
            }

            var spans = new List<TelegramTextEntitySpan>();
            if (msg.entities != null)
            {
                foreach (MessageEntity entity in msg.entities)
                {
                    TelegramTextEntitySpan span = FromTlEntity(entity);
                    if (span != null)
                        spans.Add(span);
                    if (entity is MessageEntityMention or MessageEntityMentionName)
                        model.IsMention = true;
                }
            }

            model.FormattedText = TelegramTextUtils.FormatForDisplay(model.Text, spans);
            ApplyMedia(runtime, model, msg);
            model.Buttons = ParseButtons(msg);
            if (msg.flags.HasFlag(Message.Flags.has_reactions) && msg.reactions != null)
                ApplyReactions(model, msg.reactions);
            return model;
        }

        /// <summary>
        /// Fills missing reply preview / author fields by looking up quoted messages in the loaded list.
        /// </summary>
        private static void EnrichReplyMetadata(IList<TelegramMessageModel> messages)
        {
            if (messages == null || messages.Count == 0)
                return;

            var byId = new Dictionary<int, TelegramMessageModel>();
            foreach (TelegramMessageModel message in messages)
            {
                if (message == null || message.Id <= 0)
                    continue;
                byId[message.Id] = message;
            }

            foreach (TelegramMessageModel message in messages)
            {
                if (message == null || message.ReplyToMsgId <= 0)
                    continue;
                if (!byId.TryGetValue(message.ReplyToMsgId, out TelegramMessageModel replied))
                    continue;
                ApplyReplySource(message, replied);
            }
        }

        private static void ApplyReplySource(TelegramMessageModel model, TelegramMessageModel replied)
        {
            if (model == null || replied == null)
                return;

            if (string.IsNullOrWhiteSpace(model.ReplyFromName))
            {
                if (replied.IsOutgoing)
                    model.ReplyFromName = "You";
                else if (!string.IsNullOrWhiteSpace(replied.FromName))
                    model.ReplyFromName = replied.FromName;
            }

            if (!string.IsNullOrWhiteSpace(model.ReplyPreview))
                return;

            string preview = replied.Text;
            if (string.IsNullOrWhiteSpace(preview))
                preview = replied.MediaLabel;
            if (string.IsNullOrWhiteSpace(preview))
                preview = "#" + replied.Id.ToString(CultureInfo.InvariantCulture);
            model.ReplyPreview = TelegramTextUtils.FormatPlainPreview(preview);
            if (model.ReplyPreview.Length > 160)
                model.ReplyPreview = model.ReplyPreview.Substring(0, 157) + "…";
        }

        private static void ApplyReactions(TelegramMessageModel model, MessageReactions reactions)
        {
            if (model == null || reactions?.results == null)
            {
                if (model != null)
                {
                    model.ReactionCount = 0;
                    model.HasMyReaction = false;
                }
                return;
            }

            int total = 0;
            bool mine = false;
            foreach (ReactionCount rc in reactions.results)
            {
                if (rc == null)
                    continue;
                total += Math.Max(0, rc.count);
                if (rc.flags.HasFlag(ReactionCount.Flags.has_chosen_order))
                    mine = true;
            }
            model.ReactionCount = total;
            model.HasMyReaction = mine;
        }

        private void ApplyMedia(AccountRuntime runtime, TelegramMessageModel model, Message msg)
        {
            model.MediaKind = TelegramMediaKinds.None;
            model.MediaLabel = string.Empty;
            model.MediaFileName = string.Empty;
            model.HasMedia = false;

            if (msg.media == null)
                return;

            switch (msg.media)
            {
                case MessageMediaPhoto photoMedia:
                    model.MediaKind = TelegramMediaKinds.Photo;
                    model.MediaLabel = "[Photo]";
                    model.MediaFileName = "photo_" + msg.id + ".jpg";
                    model.HasMedia = photoMedia.photo is Photo;
                    if (photoMedia.photo is Photo p)
                        runtime.MediaCache[MediaCacheKey(runtime.AccountId, model.ChatKey, model.Id)] = p;
                    break;

                case MessageMediaDocument docMedia when docMedia.document is Document doc:
                    ClassifyDocument(doc, docMedia, model);
                    if (model.HasMedia)
                        runtime.MediaCache[MediaCacheKey(runtime.AccountId, model.ChatKey, model.Id)] = doc;
                    break;

                case MessageMediaStory:
                    // NEVER call Stories_* read/view APIs — show label only.
                    model.MediaKind = TelegramMediaKinds.Story;
                    model.MediaLabel = "[Story]";
                    model.HasMedia = false;
                    break;

                default:
                    model.MediaKind = TelegramMediaKinds.Other;
                    model.MediaLabel = "[Media]";
                    model.HasMedia = false;
                    break;
            }

            if (string.IsNullOrEmpty(model.Text) && !string.IsNullOrEmpty(model.MediaLabel))
            {
                model.Text = model.MediaLabel;
                model.FormattedText = TelegramTextUtils.EscapeHtml(model.MediaLabel);
            }
        }

        private static void ClassifyDocument(Document doc, MessageMediaDocument docMedia, TelegramMessageModel model)
        {
            bool isSticker = doc.attributes?.OfType<DocumentAttributeSticker>().Any() == true
                || doc.attributes?.OfType<DocumentAttributeCustomEmoji>().Any() == true;
            bool isAnimated = doc.attributes?.OfType<DocumentAttributeAnimated>().Any() == true;
            bool isVideo = docMedia.flags.HasFlag(MessageMediaDocument.Flags.video)
                || doc.attributes?.OfType<DocumentAttributeVideo>().Any() == true;
            bool isVoice = docMedia.flags.HasFlag(MessageMediaDocument.Flags.voice)
                || doc.attributes?.OfType<DocumentAttributeAudio>().Any(a => a.flags.HasFlag(DocumentAttributeAudio.Flags.voice)) == true;
            bool isAudio = doc.attributes?.OfType<DocumentAttributeAudio>().Any() == true;
            bool isRound = docMedia.flags.HasFlag(MessageMediaDocument.Flags.round);

            string fileName = !string.IsNullOrEmpty(doc.Filename)
                ? doc.Filename
                : doc.attributes?.OfType<DocumentAttributeFilename>().Select(a => a.file_name).FirstOrDefault();

            if (isSticker)
            {
                // Stickers: label only, no download needed.
                model.MediaKind = TelegramMediaKinds.Sticker;
                model.MediaLabel = "[Sticker]";
                model.HasMedia = false;
                return;
            }

            if (isAnimated && !isVideo)
            {
                model.MediaKind = TelegramMediaKinds.Gif;
                model.MediaLabel = "[GIF]";
                model.MediaFileName = string.IsNullOrEmpty(fileName) ? "animation_" + doc.id + ".mp4" : fileName;
                model.HasMedia = true;
                return;
            }

            if (isVoice || isRound)
            {
                model.MediaKind = TelegramMediaKinds.Voice;
                model.MediaLabel = "[Voice]";
                model.MediaFileName = string.IsNullOrEmpty(fileName) ? "voice_" + doc.id + ".ogg" : fileName;
                model.HasMedia = true;
                return;
            }

            if (isVideo)
            {
                model.MediaKind = TelegramMediaKinds.Video;
                model.MediaLabel = "[Video]";
                model.MediaFileName = string.IsNullOrEmpty(fileName) ? "video_" + doc.id + ".mp4" : fileName;
                model.HasMedia = true;
                return;
            }

            if (isAudio)
            {
                model.MediaKind = TelegramMediaKinds.Audio;
                model.MediaLabel = "[Audio]";
                model.MediaFileName = string.IsNullOrEmpty(fileName) ? "audio_" + doc.id + ".mp3" : fileName;
                model.HasMedia = true;
                return;
            }

            model.MediaKind = TelegramMediaKinds.Document;
            model.MediaLabel = "[Document]";
            model.MediaFileName = string.IsNullOrEmpty(fileName) ? "file_" + doc.id : fileName;
            model.HasMedia = true;
        }

        private static List<TelegramBotButtonModel> ParseButtons(Message msg)
        {
            var result = new List<TelegramBotButtonModel>();
            if (msg.reply_markup == null)
                return result;

            if (msg.reply_markup is ReplyInlineMarkup inline && inline.rows != null)
            {
                foreach (KeyboardInlineButtonRow row in inline.rows)
                {
                    if (row?.buttons == null)
                        continue;
                    foreach (KeyboardInlineButton btn in row.buttons)
                    {
                        if (btn == null)
                            continue;
                        var model = new TelegramBotButtonModel
                        {
                            Text = btn.text ?? string.Empty,
                            MessageId = msg.id,
                        };
                        switch (btn.type)
                        {
                            case InlineButtonTypeCallback cb:
                                model.Data = cb.data != null ? Encoding.UTF8.GetString(cb.data) : string.Empty;
                                break;
                            case InlineButtonTypeUrl url:
                                model.Url = url.url ?? string.Empty;
                                break;
                            case InlineButtonTypeWebView web:
                                model.Url = web.url ?? string.Empty;
                                model.IsWebApp = true;
                                break;
                        }
                        result.Add(model);
                    }
                }
            }
            else if (msg.reply_markup is ReplyKeyboardMarkup keyboard && keyboard.rows != null)
            {
                foreach (KeyboardButtonRow row in keyboard.rows)
                {
                    if (row?.buttons == null)
                        continue;
                    foreach (KeyboardButton btn in row.buttons)
                    {
                        if (btn == null)
                            continue;
                        var model = new TelegramBotButtonModel
                        {
                            Text = btn.text ?? string.Empty,
                            MessageId = msg.id,
                        };
                        if (btn.type is ButtonTypeSimpleWebView swv)
                        {
                            model.Url = swv.url ?? string.Empty;
                            model.IsWebApp = true;
                        }
                        result.Add(model);
                    }
                }
            }

            return result;
        }

        private static TelegramChatModel MapChat(Dialog dialog, IPeerInfo peerInfo, string chatKey, bool archived)
        {
            var chat = new TelegramChatModel
            {
                Id = chatKey,
                UnreadCount = dialog.unread_count,
                PeerId = dialog.Peer?.ID ?? 0,
                IsArchived = archived
                    || (dialog.flags.HasFlag(Dialog.Flags.has_folder_id) && dialog.folder_id == 1),
                IsMuted = IsDialogMuted(dialog.notify_settings),
                IsPinned = dialog.flags.HasFlag(Dialog.Flags.pinned),
            };

            switch (peerInfo)
            {
                case User user:
                    chat.Title = FormatUserName(user);
                    chat.IsBot = user.IsBot;
                    chat.IsGroup = false;
                    chat.IsChannel = false;
                    chat.PeerType = TelegramPeerTypes.User;
                    break;
                case Chat basicChat:
                    chat.Title = basicChat.Title ?? basicChat.title ?? string.Empty;
                    chat.IsGroup = true;
                    chat.IsChannel = false;
                    chat.PeerType = TelegramPeerTypes.Chat;
                    break;
                case Channel channel:
                    chat.Title = channel.Title ?? string.Empty;
                    chat.IsChannel = channel.IsChannel;
                    chat.IsGroup = channel.IsGroup;
                    chat.PeerType = TelegramPeerTypes.Channel;
                    break;
                default:
                    chat.Title = peerInfo?.ToString() ?? chatKey;
                    chat.PeerType = TelegramPeerTypes.User;
                    break;
            }

            return chat;
        }

        private static bool IsDialogMuted(PeerNotifySettings settings)
        {
            if (settings == null)
                return false;
            if (!settings.flags.HasFlag(PeerNotifySettings.Flags.has_mute_until))
                return settings.flags.HasFlag(PeerNotifySettings.Flags.has_silent) && settings.silent;
            return settings.mute_until > DateTime.UtcNow;
        }


        private static string BuildMessagePreview(Message msg)
        {
            if (!string.IsNullOrEmpty(msg.message))
                return TelegramTextUtils.ReplaceEmojisWithSymbolic(msg.message);

            return msg.media switch
            {
                MessageMediaPhoto => "[Photo]",
                MessageMediaStory => "[Story]",
                MessageMediaDocument doc when doc.document is Document d =>
                    d.attributes?.OfType<DocumentAttributeSticker>().Any() == true ? "[Sticker]"
                    : doc.flags.HasFlag(MessageMediaDocument.Flags.voice) ? "[Voice]"
                    : doc.flags.HasFlag(MessageMediaDocument.Flags.video) ? "[Video]"
                    : d.attributes?.OfType<DocumentAttributeAnimated>().Any() == true ? "[GIF]"
                    : d.attributes?.OfType<DocumentAttributeAudio>().Any() == true ? "[Audio]"
                    : "[Document]",
                _ => "[Media]",
            };
        }

        private string ResolvePeerDisplayName(AccountRuntime runtime, Peer peer)
        {
            if (peer == null)
                return string.Empty;
            if (runtime.Users.TryGetValue(peer.ID, out User user))
                return FormatUserName(user);
            if (runtime.ChatsById.TryGetValue(peer.ID, out ChatBase chat))
                return chat.Title ?? chat.ToString() ?? string.Empty;
            return peer.ID.ToString();
        }

        private static string FormatUserName(User user)
        {
            if (user == null)
                return string.Empty;
            string name = ((user.first_name ?? string.Empty) + " " + (user.last_name ?? string.Empty)).Trim();
            if (!string.IsNullOrEmpty(name))
                return name;
            if (!string.IsNullOrEmpty(user.MainUsername))
                return "@" + user.MainUsername;
            if (!string.IsNullOrEmpty(user.username))
                return "@" + user.username;
            return user.id.ToString();
        }


        // ---- peers / paths ----

        private InputPeer ResolveInputPeer(AccountRuntime runtime, string chatKey)
        {
            if (string.Equals(chatKey, "saved", StringComparison.OrdinalIgnoreCase)
                || string.Equals(chatKey, "me", StringComparison.OrdinalIgnoreCase))
                return new InputPeerSelf();

            if (runtime.PeerByChatKey.TryGetValue(chatKey, out IPeerInfo info))
                return info.ToInputPeer();

            ParseChatKey(chatKey, out string peerType, out long peerId);
            if (string.Equals(peerType, TelegramPeerTypes.User, StringComparison.OrdinalIgnoreCase)
                && runtime.Users.TryGetValue(peerId, out User user))
                return user.ToInputPeer();
            if (runtime.ChatsById.TryGetValue(peerId, out ChatBase chat))
                return chat.ToInputPeer();

            throw new InvalidOperationException("Unknown chat peer: " + chatKey + ". Refresh chats first.");
        }

        private static string BuildChatKey(Peer peer)
        {
            return peer switch
            {
                PeerUser u => TelegramPeerTypes.User + ":" + u.user_id,
                PeerChat c => TelegramPeerTypes.Chat + ":" + c.chat_id,
                PeerChannel ch => TelegramPeerTypes.Channel + ":" + ch.channel_id,
                _ => "unknown:" + (peer?.ID ?? 0),
            };
        }

        private static void ParseChatKey(string chatKey, out string peerType, out long peerId)
        {
            peerType = TelegramPeerTypes.User;
            peerId = 0;
            if (string.IsNullOrEmpty(chatKey))
                return;
            int idx = chatKey.IndexOf(':');
            if (idx <= 0)
                return;
            peerType = chatKey.Substring(0, idx);
            long.TryParse(chatKey.Substring(idx + 1), out peerId);
        }

        private static void CollectPeersFromMessages(AccountRuntime runtime, Messages_MessagesBase history)
        {
            switch (history)
            {
                case Messages_Messages mm:
                    // Also covers Messages_MessagesSlice (subclass of Messages_Messages).
                    CollectPeers(runtime, mm.users, mm.chats);
                    break;
                case Messages_ChannelMessages channel:
                    CollectPeers(runtime, channel.users, channel.chats);
                    break;
            }
        }

        private static void CollectPeers(
            AccountRuntime runtime,
            Dictionary<long, User> users,
            Dictionary<long, ChatBase> chats)
        {
            if (users != null)
            {
                foreach (var kv in users)
                {
                    runtime.Users[kv.Key] = kv.Value;
                    if (kv.Value != null)
                        runtime.PeerByChatKey[TelegramPeerTypes.User + ":" + kv.Key] = kv.Value;
                }
            }
            if (chats != null)
            {
                foreach (var kv in chats)
                {
                    runtime.ChatsById[kv.Key] = kv.Value;
                    if (kv.Value != null && kv.Value.IsActive)
                        runtime.PeerByChatKey[BuildChatKeyFromChat(kv.Value)] = kv.Value;
                }
            }
        }

        private static string BuildChatKeyFromChat(ChatBase chat)
        {
            return chat switch
            {
                Channel channel => TelegramPeerTypes.Channel + ":" + channel.id,
                Chat basic => TelegramPeerTypes.Chat + ":" + basic.id,
                _ => TelegramPeerTypes.Chat + ":" + (chat?.ID ?? 0),
            };
        }


        // ---- entities ----

        private static MessageEntity[] ToTlEntities(List<TelegramTextEntitySpan> spans)
        {
            if (spans == null || spans.Count == 0)
                return null;

            var list = new List<MessageEntity>();
            foreach (TelegramTextEntitySpan span in spans)
            {
                MessageEntity entity = span.Kind switch
                {
                    TelegramTextFormat.Bold => new MessageEntityBold { offset = span.Offset, length = span.Length },
                    TelegramTextFormat.Italic => new MessageEntityItalic { offset = span.Offset, length = span.Length },
                    TelegramTextFormat.Code => new MessageEntityCode { offset = span.Offset, length = span.Length },
                    TelegramTextFormat.Pre => new MessageEntityPre { offset = span.Offset, length = span.Length, language = span.Language ?? string.Empty },
                    TelegramTextFormat.Underline => new MessageEntityUnderline { offset = span.Offset, length = span.Length },
                    TelegramTextFormat.Strike => new MessageEntityStrike { offset = span.Offset, length = span.Length },
                    TelegramTextFormat.Spoiler => new MessageEntitySpoiler { offset = span.Offset, length = span.Length },
                    TelegramTextFormat.Link => new MessageEntityTextUrl { offset = span.Offset, length = span.Length, url = span.Url ?? string.Empty },
                    _ => null,
                };
                if (entity != null)
                    list.Add(entity);
            }
            return list.Count == 0 ? null : list.ToArray();
        }

        private static TelegramTextEntitySpan FromTlEntity(MessageEntity entity)
        {
            return entity switch
            {
                MessageEntityBold => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Bold },
                MessageEntityItalic => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Italic },
                MessageEntityCode => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Code },
                MessageEntityPre pre => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Pre, Language = pre.language },
                MessageEntityUnderline => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Underline },
                MessageEntityStrike => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Strike },
                MessageEntitySpoiler => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Spoiler },
                MessageEntityTextUrl url => new TelegramTextEntitySpan { Offset = entity.offset, Length = entity.length, Kind = TelegramTextFormat.Link, Url = url.url },
                _ => null,
            };
        }

    }
}
