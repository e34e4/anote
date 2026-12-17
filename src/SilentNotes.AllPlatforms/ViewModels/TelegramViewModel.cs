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
    /// <summary>
    /// View model for the TG tab — a privacy-oriented multi-account Telegram client.
    /// </summary>
    public partial class TelegramViewModel : ViewModelBase
    {
        private readonly ITelegramService _telegramService;
        private readonly IFilePickerService _filePickerService;
        private readonly ILanguageService _languageService;
        private readonly IFeedbackService _feedbackService;
        private readonly INativeBrowserService _nativeBrowserService;
        private readonly IQrService _qrService;
        private readonly IClipboardService _clipboardService;
        private readonly IWebdavQuickSaveService _webdavQuickSave;
        private readonly IMediaPlayerService _mediaPlayerService;

        private TelegramStoreModel _store;
        private TelegramAuthState _authState = TelegramAuthState.LoggedOut;
        private string _statusMessage = string.Empty;
        private bool _isBusy;
        private bool _isAccountsMenuOpen;
        private bool _isApiSetupOpen;
        private bool _isProxySetupOpen;
        private bool _isSearchPanelOpen;
        private TelegramSearchMode _searchMode = TelegramSearchMode.ChannelsGroups;
        private string _searchQuery = string.Empty;
        private readonly List<TelegramSearchHitModel> _searchHits = new List<TelegramSearchHitModel>();
        private string _filter = string.Empty;
        private string _composerText = string.Empty;
        private string _openChatKey;
        private string _openChatTitle = string.Empty;
        private bool _openChatIsBot;
        private bool _openChatHasBotApp;
        private string _openChatBotAppLabel = string.Empty;

        private string _apiIdText = string.Empty;
        private string _apiHash = string.Empty;
        private string _proxyName = string.Empty;
        private string _proxyServer = string.Empty;
        private string _proxyPortText = string.Empty;
        private string _proxySecret = string.Empty;
        private bool _proxyEnabled;
        private string _loginPhone = string.Empty;
        private string _loginCode = string.Empty;
        private string _loginPassword = string.Empty;
        private string _codeDeliveryHint = string.Empty;
        private string _qrLoginImageDataUrl = string.Empty;
        private string _lastRenderedQrUrl = string.Empty;
        private bool _isArchiveFolderOpen;
        private readonly HashSet<string> _selectedChatIds = new HashSet<string>(StringComparer.Ordinal);
        private bool _isLoadingOlder;
        private bool _hasMoreMessages;
        private bool _isForwardPickerOpen;
        private int _forwardMessageId;
        private bool _forwardDropAuthor;
        private int _editingMessageId;
        private int _replyToMsgId;
        private string _replyPreview = string.Empty;
        private bool _sendWithSound;
        private DateTimeOffset? _pendingScheduleAt;

        private readonly List<TelegramChatModel> _chats = new List<TelegramChatModel>();
        private readonly List<TelegramMessageModel> _messages = new List<TelegramMessageModel>();
        private readonly List<(string FileName, byte[] Content, bool IsPhoto)> _pendingAttachments =
            new List<(string FileName, byte[] Content, bool IsPhoto)>();

        public TelegramViewModel(
            ITelegramService telegramService,
            IFilePickerService filePickerService,
            ILanguageService languageService,
            IFeedbackService feedbackService,
            INativeBrowserService nativeBrowserService = null,
            IQrService qrService = null,
            IClipboardService clipboardService = null,
            IWebdavQuickSaveService webdavQuickSave = null,
            IMediaPlayerService mediaPlayerService = null)
        {
            _telegramService = telegramService;
            _filePickerService = filePickerService;
            _languageService = languageService;
            _feedbackService = feedbackService;
            _nativeBrowserService = nativeBrowserService;
            _qrService = qrService;
            _clipboardService = clipboardService;
            _webdavQuickSave = webdavQuickSave;
            _mediaPlayerService = mediaPlayerService;

            _store = _telegramService?.LoadStore() ?? new TelegramStoreModel();
            _apiIdText = _store.ApiId > 0 ? _store.ApiId.ToString() : string.Empty;
            _apiHash = _store.ApiHash ?? string.Empty;
            LoadProxyFieldsFromStore();

            RefreshCommand = new AsyncRelayCommand(RefreshAsync);
            OpenAccountsCommand = new RelayCommand(() => IsAccountsMenuOpen = !IsAccountsMenuOpen);
            CloseOverlayCommand = new RelayCommand(CloseOverlay);
            AddAccountCommand = new AsyncRelayCommand(AddAccountAsync);
            StartQrLoginCommand = new AsyncRelayCommand(StartQrLoginAsync);
            SaveApiCredentialsCommand = new AsyncRelayCommand(SaveApiCredentialsAsync);
            SaveProxyCommand = new AsyncRelayCommand(SaveProxyAsync);
            ToggleProxyCommand = new AsyncRelayCommand(ToggleProxyAsync);
            ContinueLoginCommand = new AsyncRelayCommand(ContinueLoginAsync);
            CancelLoginCommand = new AsyncRelayCommand(CancelLoginAsync);
            ResendCodeCommand = new AsyncRelayCommand(ResendCodeAsync);
            CloseChatCommand = new RelayCommand(CloseChat);
            SendCommand = new AsyncRelayCommand(SendAsync);
            AttachFileCommand = new AsyncRelayCommand(AttachFileAsync);
            AttachPhotoCommand = new AsyncRelayCommand(AttachPhotoAsync);
            ShowApiSetupCommand = new RelayCommand(() =>
            {
                IsApiSetupOpen = true;
                NotifyChanged();
            });
            ShowProxySetupCommand = new RelayCommand(() =>
            {
                IsAccountsMenuOpen = false;
                LoadProxyFieldsFromStore();
                IsProxySetupOpen = true;
                NotifyChanged();
            });

            if (_telegramService != null)
            {
                _telegramService.EnsureDirectories();
                _telegramService.ChatsChanged += OnServiceChatsChanged;
                _telegramService.MessagesChanged += OnServiceMessagesChanged;
                _telegramService.AuthChanged += OnServiceAuthChanged;
                _telegramService.MentionOrReplyReceived += OnMentionOrReply;
            }
        }

        public event Action StateChanged;

        public ICommand RefreshCommand { get; }
        public ICommand OpenAccountsCommand { get; }
        public ICommand CloseOverlayCommand { get; }
        public ICommand AddAccountCommand { get; }
        public ICommand StartQrLoginCommand { get; }
        public ICommand SaveApiCredentialsCommand { get; }
        public ICommand SaveProxyCommand { get; }
        public ICommand ToggleProxyCommand { get; }
        public ICommand ContinueLoginCommand { get; }
        public ICommand CancelLoginCommand { get; }
        public ICommand ResendCodeCommand { get; }
        public ICommand CloseChatCommand { get; }
        public ICommand SendCommand { get; }
        public ICommand AttachFileCommand { get; }
        public ICommand AttachPhotoCommand { get; }
        public ICommand ShowApiSetupCommand { get; }
        public ICommand ShowProxySetupCommand { get; }

        public IReadOnlyList<TelegramAccountModel> Accounts => _store.Accounts;

        public bool HasAccounts => _store.Accounts.Count > 0;

        public bool HasApiCredentials => _store.ApiId > 0 && !string.IsNullOrWhiteSpace(_store.ApiHash);

        public string ActiveAccountId => _store.ActiveAccountId ?? string.Empty;

        public string ActiveAccountLabel
        {
            get
            {
                TelegramAccountModel account = _store.Accounts.FirstOrDefault(a => a.Id == ActiveAccountId);
                if (account == null)
                    return _languageService?["tg_no_account"] ?? "No account";
                if (!string.IsNullOrWhiteSpace(account.DisplayName))
                    return account.DisplayName;
                if (!string.IsNullOrWhiteSpace(account.Username))
                    return "@" + account.Username;
                return account.Phone ?? account.Id;
            }
        }

        public TelegramAuthState AuthState
        {
            get => _authState;
            private set
            {
                if (SetProperty(ref _authState, value))
                    NotifyChanged();
            }
        }

        public bool NeedsApiCredentials => !HasApiCredentials || AuthState == TelegramAuthState.NeedApiCredentials || IsApiSetupOpen;

        /// <summary>
        /// True only for interactive login steps. Background reconnect (Connecting/Error with an
        /// existing account) must not replace the chat list with the login card — that felt like a hang.
        /// </summary>
        public bool IsLoginFlow
        {
            get
            {
                if (AuthState == TelegramAuthState.NeedPhone
                    || AuthState == TelegramAuthState.NeedCode
                    || AuthState == TelegramAuthState.NeedPassword
                    || AuthState == TelegramAuthState.NeedQr)
                {
                    return true;
                }

                if (AuthState != TelegramAuthState.Connecting)
                    return false;

                // Connecting during add-account / QR login keeps the login card; resume does not.
                return _telegramService?.HasPendingLogin == true || !HasAccounts;
            }
        }

        public string QrLoginImageDataUrl => _qrLoginImageDataUrl;

        /// <summary>
        /// Chat list stays visible while reconnecting or offline so Refresh remains usable.
        /// </summary>
        public bool ShowChatList =>
            HasAccounts
            && !IsChatOpen
            && !IsLoginFlow
            && !NeedsApiCredentials
            && (AuthState == TelegramAuthState.Ready
                || AuthState == TelegramAuthState.Connecting
                || AuthState == TelegramAuthState.Error
                || AuthState == TelegramAuthState.LoggedOut);

        public bool IsChatOpen => !string.IsNullOrEmpty(_openChatKey);

        public string OpenChatTitle => _openChatTitle;

        public bool OpenChatIsBot => _openChatIsBot;

        public bool OpenChatHasBotApp => _openChatHasBotApp;

        public string OpenChatBotAppLabel =>
            string.IsNullOrWhiteSpace(_openChatBotAppLabel)
                ? (_languageService?["tg_open_app"] ?? "Open")
                : _openChatBotAppLabel;

        public string OpenChatKeyIfAny => _openChatKey;

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                    NotifyChanged();
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value ?? string.Empty);
        }

        public bool IsAccountsMenuOpen
        {
            get => _isAccountsMenuOpen;
            set
            {
                if (SetProperty(ref _isAccountsMenuOpen, value))
                    NotifyChanged();
            }
        }

        public bool IsApiSetupOpen
        {
            get => _isApiSetupOpen;
            set => SetProperty(ref _isApiSetupOpen, value);
        }

        public bool IsProxySetupOpen
        {
            get => _isProxySetupOpen;
            set => SetProperty(ref _isProxySetupOpen, value);
        }

        /// <summary>True when the store has a complete MTProto proxy and it is currently enabled.</summary>
        public bool IsProxyEnabled => _store?.MtProxyEnabled == true && (_store?.HasMtProxyConfig ?? false);

        /// <summary>Display label for the configured proxy (name, or server:port).</summary>
        public string ProxyStatusLabel
        {
            get
            {
                if (_store == null || !_store.HasMtProxyConfig)
                    return _languageService?["tg_proxy_not_configured"] ?? "Not configured";
                if (!string.IsNullOrWhiteSpace(_store.MtProxyName))
                    return _store.MtProxyName.Trim();
                return _store.MtProxyServer + ":" + _store.MtProxyPort;
            }
        }

        // Login flow is NOT an overlay for back-key purposes — cancel only via the Cancel button.
        public bool IsAnyOverlayOpen => IsAccountsMenuOpen || IsApiSetupOpen || IsProxySetupOpen || IsSearchPanelOpen;

        public bool IsSearchPanelOpen
        {
            get => _isSearchPanelOpen;
            set
            {
                if (SetProperty(ref _isSearchPanelOpen, value))
                    NotifyChanged();
            }
        }

        public TelegramSearchMode SearchMode
        {
            get => _searchMode;
            set
            {
                if (SetProperty(ref _searchMode, value))
                    NotifyChanged();
            }
        }

        public string SearchQuery
        {
            get => _searchQuery;
            set => SetProperty(ref _searchQuery, value ?? string.Empty);
        }

        public IReadOnlyList<TelegramSearchHitModel> SearchHits => _searchHits;

        public string SearchModeTitle =>
            SearchMode == TelegramSearchMode.Posts
                ? (_languageService?["tg_search_posts"] ?? "Posts search")
                : (_languageService?["tg_search_channels"] ?? "Channels & groups");

        public string SearchModeHint =>
            SearchMode == TelegramSearchMode.Posts
                ? (_languageService?["tg_search_posts_hint"] ?? string.Empty)
                : (_languageService?["tg_search_channels_hint"] ?? string.Empty);

        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value ?? string.Empty))
                    NotifyChanged();
            }
        }

        public string ComposerText
        {
            get => _composerText;
            set => SetProperty(ref _composerText, value ?? string.Empty);
        }

        public string ApiIdText
        {
            get => _apiIdText;
            set => SetProperty(ref _apiIdText, value ?? string.Empty);
        }

        public string ApiHash
        {
            get => _apiHash;
            set => SetProperty(ref _apiHash, value ?? string.Empty);
        }

        public string ProxyName
        {
            get => _proxyName;
            set => SetProperty(ref _proxyName, value ?? string.Empty);
        }

        public string ProxyServer
        {
            get => _proxyServer;
            set => SetProperty(ref _proxyServer, value ?? string.Empty);
        }

        public string ProxyPortText
        {
            get => _proxyPortText;
            set => SetProperty(ref _proxyPortText, value ?? string.Empty);
        }

        public string ProxySecret
        {
            get => _proxySecret;
            set => SetProperty(ref _proxySecret, value ?? string.Empty);
        }

        public bool ProxyEnabled
        {
            get => _proxyEnabled;
            set => SetProperty(ref _proxyEnabled, value);
        }

        public string LoginPhone
        {
            get => _loginPhone;
            set => SetProperty(ref _loginPhone, value ?? string.Empty);
        }

        public string LoginCode
        {
            get => _loginCode;
            set => SetProperty(ref _loginCode, value ?? string.Empty);
        }

        public string LoginPassword
        {
            get => _loginPassword;
            set => SetProperty(ref _loginPassword, value ?? string.Empty);
        }

        public string CodeDeliveryHint
        {
            get => _codeDeliveryHint;
            private set => SetProperty(ref _codeDeliveryHint, value ?? string.Empty);
        }

        public bool IsArchiveFolderOpen
        {
            get => _isArchiveFolderOpen;
            private set
            {
                if (SetProperty(ref _isArchiveFolderOpen, value))
                    NotifyChanged();
            }
        }

        public int ArchivedChatCount => _chats.Count(c => c.IsArchived);

        public int ArchivedUnreadCount => _chats.Where(c => c.IsArchived).Sum(c => Math.Max(0, c.UnreadCount));

        public bool ShowArchivedFolderRow => ShowChatList && !IsArchiveFolderOpen && ArchivedChatCount > 0;

        public int SelectedChatCount => _selectedChatIds.Count;

        public bool HasChatSelection => _selectedChatIds.Count > 0;

        public IReadOnlyList<TelegramChatModel> FilteredChats
        {
            get
            {
                string filter = (_filter ?? string.Empty).Trim();
                IEnumerable<TelegramChatModel> query = _chats.Where(c => c.IsArchived == _isArchiveFolderOpen);
                if (!string.IsNullOrEmpty(filter))
                {
                    query = query.Where(c =>
                        (c.Title ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                        || (c.LastMessagePreview ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
                }
                // Guard against duplicate keys crashing Blazor (@key="chat.Id").
                return query
                    .GroupBy(c => c.Id, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .OrderByDescending(c => c.IsPinned)
                    .ThenByDescending(c => c.LastMessageAt)
                    .ToList();
            }
        }

        public bool SelectionHasPinned =>
            _selectedChatIds.Any(id => _chats.Any(c => string.Equals(c.Id, id, StringComparison.Ordinal) && c.IsPinned));

        public bool SelectionHasUnpinned =>
            _selectedChatIds.Any(id => _chats.Any(c => string.Equals(c.Id, id, StringComparison.Ordinal) && !c.IsPinned));

        public bool HasMoreMessages => _hasMoreMessages;

        public bool IsLoadingOlder => _isLoadingOlder;

        public bool IsForwardPickerOpen => _isForwardPickerOpen;

        public bool IsEditingMessage => _editingMessageId > 0;

        public bool IsReplying => _replyToMsgId > 0;

        public string ReplyPreview => _replyPreview;

        /// <summary>When true, this send uses notification sound; default is silent.</summary>
        public bool SendWithSound
        {
            get => _sendWithSound;
            set
            {
                if (SetProperty(ref _sendWithSound, value))
                    NotifyChanged();
            }
        }

        /// <summary>
        /// When set, the next send schedules the message for this local time (UTC converted for the API).
        /// Cleared after a successful send or when cancelled.
        /// </summary>
        public DateTimeOffset? PendingScheduleAt
        {
            get => _pendingScheduleAt;
            set
            {
                if (SetProperty(ref _pendingScheduleAt, value))
                    NotifyChanged();
            }
        }

        public bool HasPendingSchedule =>
            _pendingScheduleAt.HasValue && _pendingScheduleAt.Value.UtcDateTime > DateTime.UtcNow.AddSeconds(30);

        public void ClearPendingSchedule()
        {
            PendingScheduleAt = null;
        }

        public IReadOnlyList<TelegramChatModel> ForwardTargets
        {
            get
            {
                return _chats
                    .GroupBy(c => c.Id, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .OrderByDescending(c => c.LastMessageAt)
                    .ToList();
            }
        }

        public bool IsChatSelected(string chatId)
            => !string.IsNullOrEmpty(chatId) && _selectedChatIds.Contains(chatId);

        public void ToggleChatSelection(string chatId)
        {
            if (string.IsNullOrEmpty(chatId))
                return;
            if (!_selectedChatIds.Add(chatId))
                _selectedChatIds.Remove(chatId);
            NotifyChanged();
        }

        public void ClearChatSelection()
        {
            if (_selectedChatIds.Count == 0)
                return;
            _selectedChatIds.Clear();
            NotifyChanged();
        }

        public void OpenArchiveFolder()
        {
            ClearChatSelection();
            IsArchiveFolderOpen = true;
        }

        public void CloseArchiveFolder()
        {
            ClearChatSelection();
            IsArchiveFolderOpen = false;
        }

        public IReadOnlyList<TelegramMessageModel> Messages => _messages;

        public IReadOnlyList<(string FileName, byte[] Content, bool IsPhoto)> PendingAttachments => _pendingAttachments;

        public bool CanSend =>
            !IsBusy
            && IsChatOpen
            && (!string.IsNullOrWhiteSpace(_composerText) || _pendingAttachments.Count > 0);

        public bool HasNoChats =>
            ShowChatList
            && FilteredChats.Count == 0
            && string.IsNullOrWhiteSpace(_filter)
            && (IsArchiveFolderOpen || ArchivedChatCount == 0);

        public bool HasNoMatches => ShowChatList && FilteredChats.Count == 0 && !string.IsNullOrWhiteSpace(_filter);

        /// <summary>Initializes the tab: reconnects the active account when possible.</summary>
        public async Task InitializeAsync()
        {
            _store = _telegramService?.LoadStore() ?? new TelegramStoreModel();
            _apiIdText = _store.ApiId > 0 ? _store.ApiId.ToString() : string.Empty;
            _apiHash = _store.ApiHash ?? string.Empty;
            LoadProxyFieldsFromStore();
            _telegramService?.EnsureDirectories();

            // Prefer an in-progress login over wiping the UI (e.g. after process pause).
            TelegramAuthState pending = _telegramService?.GetAuthState() ?? TelegramAuthState.LoggedOut;
            if (pending == TelegramAuthState.NeedPhone
                || pending == TelegramAuthState.NeedCode
                || pending == TelegramAuthState.NeedPassword
                || pending == TelegramAuthState.NeedQr
                || pending == TelegramAuthState.Connecting)
            {
                AuthState = pending;
                if (!string.IsNullOrWhiteSpace(_telegramService.LastCodeDeliveryHint))
                    CodeDeliveryHint = _telegramService.LastCodeDeliveryHint;
                _ = RefreshQrImageAsync();
                NotifyChanged();
                return;
            }

            if (!HasApiCredentials)
            {
                AuthState = TelegramAuthState.NeedApiCredentials;
                IsApiSetupOpen = true;
                NotifyChanged();
                return;
            }

            if (!HasAccounts)
            {
                AuthState = TelegramAuthState.LoggedOut;
                NotifyChanged();
                return;
            }

            string accountId = ActiveAccountId;
            if (string.IsNullOrEmpty(accountId))
                accountId = _store.Accounts[0].Id;

            await ConnectAndLoadAsync(accountId);
        }


        /// <summary>Re-reads pending login / connection state from the singleton service (after resume).</summary>
        public void SyncFromService()
        {
            if (_telegramService == null)
                return;

            _store = _telegramService.LoadStore() ?? _store;
            LoadProxyFieldsFromStore();
            TelegramAuthState pending = _telegramService.GetAuthState();
            if (pending == TelegramAuthState.NeedPhone
                || pending == TelegramAuthState.NeedCode
                || pending == TelegramAuthState.NeedPassword
                || pending == TelegramAuthState.NeedQr
                || pending == TelegramAuthState.Connecting
                || pending == TelegramAuthState.NeedApiCredentials)
            {
                AuthState = pending;
                if (!string.IsNullOrWhiteSpace(_telegramService.LastCodeDeliveryHint))
                    CodeDeliveryHint = _telegramService.LastCodeDeliveryHint;
                _ = RefreshQrImageAsync();
            }
            else if (!string.IsNullOrEmpty(ActiveAccountId))
            {
                AuthState = _telegramService.GetAuthState(ActiveAccountId);
            }

            NotifyChanged();
        }

        /// <summary>
        /// After long screen-off the MTProto socket often dies. Reconnect and reload chats/messages.
        /// Failures stay non-blocking: chat list remains usable and Refresh retries later.
        /// </summary>
        public async Task ResumeConnectionAsync()
        {
            if (_telegramService == null || IsBusy || IsLoginFlow || NeedsApiCredentials || !HasAccounts)
            {
                SyncFromService();
                return;
            }

            string accountId = ActiveAccountId;
            if (string.IsNullOrEmpty(accountId))
                accountId = _store.Accounts.FirstOrDefault()?.Id;
            if (string.IsNullOrEmpty(accountId))
            {
                SyncFromService();
                return;
            }

            await ConnectAndLoadAsync(accountId);

            if (AuthState == TelegramAuthState.Ready
                && IsChatOpen
                && !string.IsNullOrEmpty(_openChatKey))
            {
                try
                {
                    TelegramOperationResult open = await _telegramService.OpenChatAsync(_openChatKey, accountId);
                    if (open.Success)
                        ReloadMessages();
                    else if (!string.IsNullOrEmpty(open.ErrorMessage))
                        StatusMessage = open.ErrorMessage;
                    NotifyChanged();
                }
                catch (Exception ex)
                {
                    StatusMessage = ex.Message;
                    NotifyChanged();
                }
            }
        }


        private async Task ConnectAndLoadAsync(string accountId)
        {
            if (_telegramService == null || string.IsNullOrEmpty(accountId))
                return;

            IsBusy = true;
            AuthState = TelegramAuthState.Connecting;
            StatusMessage = string.Empty;
            NotifyChanged();
            try
            {
                TelegramOperationResult result = await _telegramService.ConnectAccountAsync(accountId);
                AuthState = result.Success ? TelegramAuthState.Ready : result.AuthState;
                if (!result.Success)
                {
                    StatusMessage = result.ErrorMessage ?? "Connect failed";
                    // Keep any previously cached chats visible; do not block the tab.
                    _chats.Clear();
                    _chats.AddRange(_telegramService.GetChats());
                    return;
                }

                _store = _telegramService.LoadStore();
                // ConnectAccountAsync already refreshed dialogs — only sync the VM cache.
                _chats.Clear();
                _chats.AddRange(_telegramService.GetChats());
                AuthState = TelegramAuthState.Ready;
                StatusMessage = string.Empty;
            }
            catch (Exception ex)
            {
                AuthState = TelegramAuthState.Error;
                StatusMessage = ex.Message;
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task RefreshAsync()
        {
            if (_telegramService == null)
                return;

            IsBusy = true;
            StatusMessage = string.Empty;
            NotifyChanged();
            try
            {
                if (IsChatOpen)
                {
                    TelegramOperationResult open = await _telegramService.OpenChatAsync(_openChatKey);
                    if (!open.Success)
                    {
                        StatusMessage = open.ErrorMessage ?? "Could not load messages";
                        AuthState = open.AuthState;
                        return;
                    }
                    ReloadMessages();
                }

                await RefreshChatsQuietAsync();
                if (AuthState == TelegramAuthState.Error && string.IsNullOrEmpty(StatusMessage))
                    return;
                if (string.IsNullOrEmpty(StatusMessage))
                    AuthState = TelegramAuthState.Ready;
            }
            catch (Exception ex)
            {
                AuthState = TelegramAuthState.Error;
                StatusMessage = ex.Message;
            }
            finally
            {
                IsBusy = false;
                NotifyChanged();
            }
        }

        private async Task RefreshChatsQuietAsync()
        {
            if (_telegramService == null)
                return;

            TelegramOperationResult result = await _telegramService.RefreshChatsAsync();
            if (!result.Success)
            {
                if (!string.IsNullOrEmpty(result.ErrorMessage))
                    StatusMessage = result.ErrorMessage;
                if (result.AuthState == TelegramAuthState.Error)
                    AuthState = TelegramAuthState.Error;
            }

            _chats.Clear();
            _chats.AddRange(_telegramService.GetChats());
        }

        private void ReloadMessages()
        {
            _messages.Clear();
            if (_telegramService != null && !string.IsNullOrEmpty(_openChatKey))
            {
                _messages.AddRange(
                    _telegramService.GetMessages(_openChatKey)
                        .GroupBy(m => m.Id)
                        .Select(g => g.First()));
                _hasMoreMessages = _telegramService.HasMoreMessages(_openChatKey);
            }
            else
            {
                _hasMoreMessages = false;
            }
        }


        private void OnServiceChatsChanged()
        {
            try
            {
                _chats.Clear();
                if (_telegramService != null)
                    _chats.AddRange(_telegramService.GetChats());
                NotifyChanged();
            }
            catch (Exception)
            {
            }
        }

        private void OnServiceMessagesChanged(string chatKey)
        {
            try
            {
                if (!string.IsNullOrEmpty(_openChatKey) && string.Equals(_openChatKey, chatKey, StringComparison.Ordinal))
                    ReloadMessages();
                NotifyChanged();
            }
            catch (Exception)
            {
            }
        }

        private void OnServiceAuthChanged()
        {
            try
            {
                _store = _telegramService?.LoadStore() ?? _store;
                string id = ActiveAccountId;
                if (_telegramService != null)
                {
                    // Prefer pending login state while adding an account.
                    TelegramAuthState pending = _telegramService.GetAuthState();
                    if (pending == TelegramAuthState.NeedPhone
                        || pending == TelegramAuthState.NeedCode
                        || pending == TelegramAuthState.NeedPassword
                        || pending == TelegramAuthState.NeedQr
                        || pending == TelegramAuthState.Connecting
                        || pending == TelegramAuthState.NeedApiCredentials)
                    {
                        AuthState = pending;
                    }
                    else if (!string.IsNullOrEmpty(id))
                    {
                        AuthState = _telegramService.GetAuthState(id);
                    }
                    else
                    {
                        AuthState = pending;
                    }

                    if (!string.IsNullOrWhiteSpace(_telegramService.LastCodeDeliveryHint))
                        CodeDeliveryHint = _telegramService.LastCodeDeliveryHint;

                    if (pending == TelegramAuthState.NeedQr || pending == TelegramAuthState.NeedPassword)
                        _ = RefreshQrImageAsync();
                    else if (pending == TelegramAuthState.Ready || pending == TelegramAuthState.LoggedOut)
                        ClearQrImage();
                }
                NotifyChanged();
            }
            catch (Exception)
            {
            }
        }

        private void OnMentionOrReply(TelegramMessageModel message)
        {
            // System notification is raised by the Android service; refresh UI if visible.
            try
            {
                NotifyChanged();
            }
            catch (Exception)
            {
            }
        }

        private void NotifyChanged()
        {
            StateChanged?.Invoke();
        }
    }
}
