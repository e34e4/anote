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
        public async Task OpenChatAsync(TelegramChatModel chat)
        {
            if (chat == null || _telegramService == null)
                return;

            // If chats are selected, first tap clears selection instead of opening.
            if (_selectedChatIds.Count > 0)
            {
                ClearChatSelection();
                return;
            }

            IsAccountsMenuOpen = false;
            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await _telegramService.OpenChatAsync(chat.Id);
                if (!result.Success)
                {
                    StatusMessage = result.ErrorMessage ?? "Open chat failed";
                    return;
                }

                ApplyOpenedChat(chat);
                ReloadMessages();
                // Read receipts only when the user opens/interacts with the chat.
                await _telegramService.MarkChatReadOnInteractAsync(chat.Id);
                chat.UnreadCount = 0;
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        /// <summary>
        /// Opens a Telegram deep link (t.me / tg:// / Mini App path) in the TG tab.
        /// </summary>
        public async Task HandleTelegramLinkAsync(string linkOrPath)
        {
            if (_telegramService == null || string.IsNullOrWhiteSpace(linkOrPath))
                return;

            IsAccountsMenuOpen = false;
            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await _telegramService.OpenTelegramLinkAsync(linkOrPath);
                if (!result.Success)
                {
                    StatusMessage = result.ErrorMessage ?? "Could not open Telegram link";
                    return;
                }

                string chatKey = result.ChatKey;
                if (string.IsNullOrEmpty(chatKey))
                    return;

                _chats.Clear();
                _chats.AddRange(_telegramService.GetChats());
                TelegramChatModel chat = _chats.FirstOrDefault(c => string.Equals(c.Id, chatKey, StringComparison.Ordinal));
                if (chat == null)
                {
                    chat = new TelegramChatModel { Id = chatKey, Title = chatKey };
                }

                ApplyOpenedChat(chat);
                ReloadMessages();
                await _telegramService.MarkChatReadOnInteractAsync(chatKey);
                chat.UnreadCount = 0;
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private void ApplyOpenedChat(TelegramChatModel chat)
        {
            _openChatKey = chat.Id;
            _openChatTitle = chat.Title ?? string.Empty;
            _openChatIsBot = chat.IsBot;
            _openChatHasBotApp = chat.HasBotApp;
            _openChatBotAppLabel = chat.BotAppLabel ?? string.Empty;
            _editingMessageId = 0;
            CancelReply();
            _sendWithSound = false;
            CancelForwardPicker();
        }


        public async Task ArchiveSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.SetChatsArchivedAsync(keys, archived: !_isArchiveFolderOpen));
        }

        public async Task DeleteSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.DeleteChatsForMeAsync(keys));
        }

        public async Task MuteSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.SetChatsMutedAsync(keys, muted: true));
        }

        public async Task UnmuteSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.SetChatsMutedAsync(keys, muted: false));
        }

        public async Task ReadSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.MarkChatsReadAsync(keys));
        }

        public async Task PinSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.SetChatsPinnedAsync(keys, pinned: true));
        }

        public async Task UnpinSelectedChatsAsync()
        {
            await RunSelectionActionAsync(keys => _telegramService.SetChatsPinnedAsync(keys, pinned: false));
        }

        public async Task OpenBotAppAsync(TelegramChatModel chat)
        {
            if (chat == null || !chat.IsBot || _telegramService == null)
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await _telegramService.OpenBotMainAppAsync(chat.Id);
                if (!result.Success)
                {
                    StatusMessage = result.ErrorMessage ?? "Could not open bot app";
                    return;
                }

                chat.HasBotApp = true;
                if (string.Equals(_openChatKey, chat.Id, StringComparison.Ordinal))
                {
                    _openChatHasBotApp = true;
                    if (!string.IsNullOrWhiteSpace(chat.BotAppLabel))
                        _openChatBotAppLabel = chat.BotAppLabel;
                }

                if (!string.IsNullOrWhiteSpace(result.Url))
                    _nativeBrowserService?.OpenWebsiteInApp(result.Url);
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public Task OpenCurrentBotAppAsync()
        {
            if (string.IsNullOrEmpty(_openChatKey))
                return Task.CompletedTask;

            TelegramChatModel chat = _chats.FirstOrDefault(c => string.Equals(c.Id, _openChatKey, StringComparison.Ordinal));
            if (chat == null)
            {
                chat = new TelegramChatModel
                {
                    Id = _openChatKey,
                    IsBot = true,
                    HasBotApp = _openChatHasBotApp,
                    BotAppLabel = _openChatBotAppLabel,
                    Title = _openChatTitle,
                };
            }

            return OpenBotAppAsync(chat);
        }

        private async Task RunSelectionActionAsync(Func<IReadOnlyList<string>, Task<TelegramOperationResult>> action)
        {
            if (_telegramService == null || _selectedChatIds.Count == 0)
                return;

            var keys = _selectedChatIds.ToList();
            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramOperationResult result = await action(keys);
                if (!result.Success)
                    StatusMessage = result.ErrorMessage ?? "Action failed";
                ClearChatSelection();
                await RefreshChatsQuietAsync();
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public void CloseChat()
        {
            _telegramService?.CloseChat();
            _openChatKey = null;
            _openChatIsBot = false;
            _openChatHasBotApp = false;
            _openChatBotAppLabel = string.Empty;
            _editingMessageId = 0;
            _hasMoreMessages = false;
            CancelReply();
            _sendWithSound = false;
            CancelForwardPicker();
            _openChatTitle = string.Empty;
            _messages.Clear();
            _pendingAttachments.Clear();
            _composerText = string.Empty;
            NotifyChanged();
        }

        public void CloseOverlay()
        {
            if (IsSearchPanelOpen)
            {
                CloseSearchPanel();
                return;
            }

            if (IsAccountsMenuOpen)
            {
                IsAccountsMenuOpen = false;
                return;
            }

            if (IsProxySetupOpen)
            {
                IsProxySetupOpen = false;
                LoadProxyFieldsFromStore();
                NotifyChanged();
                return;
            }

            if (IsApiSetupOpen && HasApiCredentials)
            {
                IsApiSetupOpen = false;
                NotifyChanged();
                return;
            }

            if (IsChatOpen)
                CloseChat();
        }

        public void OpenSearchPanel(TelegramSearchMode mode)
        {
            IsAccountsMenuOpen = false;
            IsProxySetupOpen = false;
            SearchMode = mode;
            _searchHits.Clear();
            SearchQuery = string.Empty;
            IsSearchPanelOpen = true;
            StatusMessage = string.Empty;
            NotifyChanged();
        }

        public void CloseSearchPanel()
        {
            IsSearchPanelOpen = false;
            _searchHits.Clear();
            SearchQuery = string.Empty;
            NotifyChanged();
        }

        public async Task RunSearchAsync()
        {
            if (_telegramService == null || IsBusy)
                return;

            string query = (SearchQuery ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(query))
            {
                StatusMessage = _languageService?["tg_search_query"] ?? "Enter a search query.";
                NotifyChanged();
                return;
            }

            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                TelegramSearchResult result = SearchMode == TelegramSearchMode.Posts
                    ? await _telegramService.SearchPublicPostsAsync(query, ActiveAccountId)
                    : await _telegramService.SearchChannelsAndGroupsAsync(query, ActiveAccountId);

                _searchHits.Clear();
                if (result?.Hits != null)
                    _searchHits.AddRange(result.Hits);

                if (result == null || !result.Success)
                    StatusMessage = result?.ErrorMessage ?? "Search failed";
                else if (_searchHits.Count == 0)
                    StatusMessage = _languageService?["tg_search_empty"] ?? "No results";
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        public async Task OpenSearchHitAsync(TelegramSearchHitModel hit)
        {
            if (hit == null || string.IsNullOrEmpty(hit.ChatKey) || _telegramService == null)
                return;

            IsSearchPanelOpen = false;
            var chat = new TelegramChatModel
            {
                Id = hit.ChatKey,
                Title = string.IsNullOrWhiteSpace(hit.Title) ? hit.ChatKey : hit.Title,
                IsChannel = string.Equals(hit.Kind, TelegramSearchKinds.Channel, StringComparison.Ordinal),
                IsGroup = string.Equals(hit.Kind, TelegramSearchKinds.Group, StringComparison.Ordinal),
            };
            await OpenChatAsync(chat);
        }


        public async Task ClickBotButtonAsync(TelegramBotButtonModel button)
        {
            if (button == null || !IsChatOpen || _telegramService == null)
                return;

            IsBusy = true;
            try
            {
                TelegramOperationResult result = await _telegramService.ClickBotButtonAsync(_openChatKey, button);
                if (!result.Success)
                {
                    StatusMessage = result.ErrorMessage ?? "Button failed";
                    return;
                }

                if (!string.IsNullOrWhiteSpace(result.Url))
                    _nativeBrowserService?.OpenWebsite(result.Url);

                ReloadMessages();
                await RefreshChatsQuietAsync();
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

    }
}
