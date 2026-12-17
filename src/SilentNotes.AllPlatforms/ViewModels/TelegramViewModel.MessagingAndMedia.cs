// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;


namespace SilentNotes.ViewModels
{
    public partial class TelegramViewModel
    {
        public async Task LoadOlderMessagesAsync()
        {
            if (_telegramService == null || string.IsNullOrEmpty(_openChatKey) || _isLoadingOlder || !_hasMoreMessages)
                return;

            _isLoadingOlder = true;
            NotifyChanged();
            try
            {
                TelegramOperationResult result = await _telegramService.LoadOlderMessagesAsync(_openChatKey);
                if (!result.Success)
                    StatusMessage = result.ErrorMessage ?? "Could not load older messages";
                ReloadMessages();
            }
            finally
            {
                _isLoadingOlder = false;
                NotifyChanged();
            }
        }

        public void BeginForward(TelegramMessageModel message, bool dropAuthor)
        {
            if (message == null)
                return;
            _forwardMessageId = message.Id;
            _forwardDropAuthor = dropAuthor;
            _isForwardPickerOpen = true;
            NotifyChanged();
        }

        public void CancelForwardPicker()
        {
            _isForwardPickerOpen = false;
            _forwardMessageId = 0;
            NotifyChanged();
        }

        public async Task CompleteForwardAsync(string toChatKey)
        {
            if (_telegramService == null || string.IsNullOrEmpty(_openChatKey) || _forwardMessageId <= 0 || string.IsNullOrEmpty(toChatKey))
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await _telegramService.ForwardMessageAsync(
                    _openChatKey,
                    _forwardMessageId,
                    toChatKey,
                    _forwardDropAuthor);
                if (!result.Success)
                    StatusMessage = result.ErrorMessage ?? "Forward failed";
                else
                    StatusMessage = _languageService?["tg_forwarded"] ?? "Forwarded.";
                CancelForwardPicker();
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public async Task CopyMessageTextAsync(TelegramMessageModel message)
        {
            if (message == null || _clipboardService == null)
                return;
            string text = message.Text ?? string.Empty;
            if (string.IsNullOrEmpty(text))
                text = message.MediaLabel ?? string.Empty;
            await _clipboardService.SetTextAsync(text);
            StatusMessage = _languageService?["tg_copied"] ?? "Copied.";
            NotifyChanged();
        }

        public async Task SaveMessageToWebdavAsync(TelegramMessageModel message)
        {
            if (message == null || _webdavQuickSave == null)
                return;
            if (!_webdavQuickSave.IsConfigured)
            {
                StatusMessage = _languageService?["tg_webdav_missing"] ?? "WebDAV is not configured (File tab).";
                NotifyChanged();
                return;
            }

            IsBusy = true;
            try
            {
                string text = message.Text ?? string.Empty;
                if (string.IsNullOrEmpty(text))
                    text = message.MediaLabel ?? string.Empty;
                bool ok = await _webdavQuickSave.SaveTextAsync("tg", text);
                StatusMessage = ok
                    ? (_languageService?["tg_webdav_saved"] ?? "Saved to WebDAV: ") + (_webdavQuickSave.LastFileName ?? string.Empty)
                    : (_webdavQuickSave.LastError ?? "WebDAV save failed");
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public async Task DeleteMessageAsync(TelegramMessageModel message)
        {
            if (message == null || _telegramService == null || string.IsNullOrEmpty(_openChatKey))
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await _telegramService.DeleteMessageForMeAsync(_openChatKey, message.Id);
                if (!result.Success)
                    StatusMessage = result.ErrorMessage ?? "Delete failed";
                ReloadMessages();
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public void BeginEditMessage(TelegramMessageModel message)
        {
            if (message == null || !message.IsOutgoing)
                return;
            CancelReply();
            _editingMessageId = message.Id;
            _composerText = message.Text ?? string.Empty;
            NotifyChanged();
        }

        public void CancelEditMessage()
        {
            _editingMessageId = 0;
            NotifyChanged();
        }

        public void BeginReply(TelegramMessageModel message)
        {
            if (message == null)
                return;
            CancelEditMessage();
            _replyToMsgId = message.Id;
            string preview = message.Text;
            if (string.IsNullOrWhiteSpace(preview))
                preview = message.MediaLabel;
            if (string.IsNullOrWhiteSpace(preview))
                preview = "#" + message.Id;
            string who = message.IsOutgoing
                ? (_languageService?["tg_you"] ?? "You")
                : (string.IsNullOrEmpty(message.FromName) ? string.Empty : message.FromName);
            _replyPreview = string.IsNullOrEmpty(who) ? preview : (who + ": " + preview);
            if (_replyPreview.Length > 120)
                _replyPreview = _replyPreview.Substring(0, 117) + "…";
            NotifyChanged();
        }

        public void CancelReply()
        {
            if (_replyToMsgId == 0 && string.IsNullOrEmpty(_replyPreview))
                return;
            _replyToMsgId = 0;
            _replyPreview = string.Empty;
            NotifyChanged();
        }

        public async Task ToggleLikeAsync(TelegramMessageModel message)
        {
            if (message == null || _telegramService == null || string.IsNullOrEmpty(_openChatKey))
                return;

            try
            {
                TelegramOperationResult result = await _telegramService.ToggleLikeReactionAsync(_openChatKey, message.Id);
                if (!result.Success)
                    StatusMessage = result.ErrorMessage ?? "Reaction failed";
                ReloadMessages();
            }
            finally
            {
                NotifyChanged();
            }
        }


        public void WrapComposerFormat(string prefix, string suffix = null)
        {
            suffix ??= prefix;
            string text = _composerText ?? string.Empty;
            _composerText = prefix + text + suffix;
            NotifyChanged();
        }

        public void InsertComposerSnippet(string snippet)
        {
            _composerText = (_composerText ?? string.Empty) + snippet;
            NotifyChanged();
        }

        public void ClearPendingAttachments()
        {
            _pendingAttachments.Clear();
            NotifyChanged();
        }

        public void RemovePendingAttachment(int index)
        {
            if (index < 0 || index >= _pendingAttachments.Count)
                return;
            _pendingAttachments.RemoveAt(index);
            NotifyChanged();
        }

        public async Task DownloadMediaAsync(TelegramMessageModel message)
        {
            if (message == null || !message.HasMedia || _telegramService == null)
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                var mediaRef = new TelegramMediaRef
                {
                    AccountId = ActiveAccountId,
                    ChatKey = message.ChatKey,
                    MessageId = message.Id,
                    MediaKind = message.MediaKind,
                    FileName = message.MediaFileName,
                };
                TelegramOperationResult result = await _telegramService.DownloadMediaAsync(mediaRef);
                if (result.Success)
                {
                    AnoteFileLog.Info("Tg", "Media download succeeded");
                    StatusMessage = string.Format(_languageService?["tg_downloaded"] ?? "Saved: {0}", result.LocalPath ?? string.Empty);
                    // Finish the busy/status UI update before launching the viewer so Blazor can
                    // paint "Saved…" and so StartActivity runs after the download continuation.
                    IsBusy = false;
                    NotifyChanged();
                    await TryOpenDownloadedMediaAsync(message, result.LocalPath);
                }
                else
                {
                    AnoteFileLog.Error("Tg", "Media download failed: " + (result.ErrorMessage ?? "unknown"));
                    StatusMessage = result.ErrorMessage ?? "Download failed";
                }
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task TryOpenDownloadedMediaAsync(TelegramMessageModel message, string localPath)
        {
            if (_mediaPlayerService == null || string.IsNullOrWhiteSpace(localPath))
                return;

            bool isImage = IsViewableImageDownload(message, localPath);
            bool isVideo = IsViewableVideoDownload(message, localPath);
            if (!isImage && !isVideo)
                return;

            try
            {
                // Brief delay + readiness wait: download ends on a background thread and the file
                // may not be fully visible to the decoder for a moment.
                await Task.Delay(300).ConfigureAwait(true);
                if (!await WaitForReadableFileAsync(localPath).ConfigureAwait(true))
                    return;

                string title = !string.IsNullOrWhiteSpace(message?.MediaFileName)
                    ? message.MediaFileName
                    : System.IO.Path.GetFileName(localPath);

                if (isImage)
                    await _mediaPlayerService.OpenImagePathAsync(localPath, title, floating: true).ConfigureAwait(true);
                else
                    await _mediaPlayerService.PlayUriAsync(localPath, "video/*", title).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Download already succeeded; viewing is best-effort.
                AnoteFileLog.Warn("Tg", "Open downloaded media failed", ex);
            }
        }

        private static async Task<bool> WaitForReadableFileAsync(string localPath)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    var info = new System.IO.FileInfo(localPath);
                    if (info.Exists && info.Length > 0)
                        return true;
                }
                catch
                {
                }

                await Task.Delay(100).ConfigureAwait(true);
            }

            return false;
        }

        private static bool IsViewableImageDownload(TelegramMessageModel message, string localPath)
        {
            if (message != null &&
                string.Equals(message.MediaKind, TelegramMediaKinds.Photo, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string ext = System.IO.Path.GetExtension(localPath)?.ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".heic" or ".heif";
        }

        private static bool IsViewableVideoDownload(TelegramMessageModel message, string localPath)
        {
            if (message != null &&
                (string.Equals(message.MediaKind, TelegramMediaKinds.Video, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(message.MediaKind, TelegramMediaKinds.Gif, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            string ext = System.IO.Path.GetExtension(localPath)?.ToLowerInvariant();
            return ext is ".mp4" or ".mkv" or ".avi" or ".webm" or ".mov" or ".3gp" or ".m4v" or ".wmv" or ".flv" or ".ts" or ".mpeg" or ".mpg";
        }


        private async Task SendAsync()
        {
            if (!CanSend || _telegramService == null)
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                bool silent = !_sendWithSound;
                int replyTo = _replyToMsgId;
                bool replyConsumed = false;
                DateTimeOffset? scheduleAt = (_editingMessageId > 0) ? null : _pendingScheduleAt;
                if (scheduleAt.HasValue && scheduleAt.Value.UtcDateTime <= DateTime.UtcNow.AddSeconds(30))
                    scheduleAt = null;

                foreach (var attachment in _pendingAttachments.ToList())
                {
                    int attachReply = replyConsumed ? 0 : replyTo;
                    TelegramOperationResult attachResult = attachment.IsPhoto
                        ? await _telegramService.SendPhotoAttachmentAsync(
                            _openChatKey, attachment.Content, attachment.FileName, caption: null,
                            replyToMsgId: attachReply, silent: silent, scheduleAt: scheduleAt)
                        : await _telegramService.SendFileAttachmentAsync(
                            _openChatKey, attachment.Content, attachment.FileName, caption: null,
                            replyToMsgId: attachReply, silent: silent, scheduleAt: scheduleAt);
                    if (!attachResult.Success)
                    {
                        StatusMessage = attachResult.ErrorMessage ?? "Send attachment failed";
                        return;
                    }
                    replyConsumed = true;
                }

                _pendingAttachments.Clear();

                string text = (_composerText ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    TelegramOperationResult sendResult;
                    if (_editingMessageId > 0)
                    {
                        sendResult = await _telegramService.EditMessageTextAsync(_openChatKey, _editingMessageId, text);
                        _editingMessageId = 0;
                    }
                    else
                    {
                        sendResult = await _telegramService.SendTextMessageAsync(
                            _openChatKey,
                            text,
                            replyToMsgId: replyConsumed ? 0 : replyTo,
                            format: TelegramTextFormat.MarkdownLite,
                            silent: silent,
                            scheduleAt: scheduleAt);
                        replyConsumed = true;
                    }

                    if (!sendResult.Success)
                    {
                        StatusMessage = sendResult.ErrorMessage ?? "Send failed";
                        return;
                    }

                    _composerText = string.Empty;
                }

                CancelReply();
                _sendWithSound = false;
                _pendingScheduleAt = null;

                if (scheduleAt.HasValue)
                {
                    string when = scheduleAt.Value.ToLocalTime().ToString("g");
                    string toast = _languageService != null
                        ? string.Format(System.Globalization.CultureInfo.CurrentCulture, _languageService["tg_scheduled_ok"], when)
                        : ("Scheduled for " + when);
                    StatusMessage = toast;
                    _feedbackService?.ShowToast(toast);
                }

                await _telegramService.MarkChatReadOnInteractAsync(_openChatKey);
                ReloadMessages();
                await RefreshChatsQuietAsync();
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task AttachFileAsync()
        {
            if (_filePickerService == null)
                return;

            bool picked = await _filePickerService.PickFile();
            if (!picked)
                return;

            byte[] content = await _filePickerService.ReadPickedFile();
            string name = _filePickerService.GetPickedFileName() ?? "file.bin";
            if (content == null || content.Length == 0)
                return;

            _pendingAttachments.Add((name, content, false));
            NotifyChanged();
        }

        private async Task AttachPhotoAsync()
        {
            if (_filePickerService == null)
                return;

            bool picked = await _filePickerService.PickImage();
            if (!picked)
                return;

            byte[] content = await _filePickerService.ReadPickedFile();
            string name = _filePickerService.GetPickedFileName() ?? "photo.jpg";
            if (content == null || content.Length == 0)
                return;

            _pendingAttachments.Add((name, content, true));
            NotifyChanged();
        }

    }
}
