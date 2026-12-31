// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// View model of the sms tab. It shows the conversations of the device message store, allows
    /// to read them and to send text messages.
    /// </summary>
    public class SmsViewModel : ViewModelBase
    {
        private readonly IDeviceSmsService _smsService;
        private readonly ILanguageService _languageService;
        private readonly IFeedbackService _feedbackService;
        private readonly NoteRepositoryModel _repositoryModel;
        private readonly IDevicePhoneService _phoneService;

        private string _filter;
        private bool _hasPermission;
        private bool _permissionRequested;
        private List<SmsThreadItemViewModel> _threads = new List<SmsThreadItemViewModel>();

        private bool _isConversationOpen;
        private long _openThreadId;
        private string _openAddress;
        private string _openTitle;
        private List<SmsMessageItemViewModel> _messages = new List<SmsMessageItemViewModel>();
        private string _composerText;
        private bool _isSelectionMode;
        private readonly HashSet<long> _selectedMessageIds = new HashSet<long>();
        private List<SmsRecipientSuggestion> _recipientSuggestions;
        private Dictionary<string, SmsRecipientSuggestion> _recipientLookup;

        /// <summary>
        /// Initializes a new instance of the <see cref="SmsViewModel"/> class.
        /// </summary>
        public SmsViewModel(
            IDeviceSmsService smsService,
            ILanguageService languageService,
            IFeedbackService feedbackService,
            NoteRepositoryModel repositoryModel = null,
            IDevicePhoneService phoneService = null)
        {
            _smsService = smsService;
            _languageService = languageService;
            _feedbackService = feedbackService;
            _repositoryModel = repositoryModel;
            _phoneService = phoneService;

            OpenThreadCommand = new AsyncRelayCommand<SmsThreadItemViewModel>(OpenThreadAsync);
            ComposeNewCommand = new RelayCommand(ComposeNew);
            CloseConversationCommand = new RelayCommand(CloseConversation);
            SendCommand = new AsyncRelayCommand(SendAsync);
            GrantPermissionCommand = new AsyncRelayCommand(GrantPermissionAsync);
            SetDefaultAppCommand = new AsyncRelayCommand(SetDefaultAppAsync);
            DeleteThreadCommand = new AsyncRelayCommand<SmsThreadItemViewModel>(DeleteThreadAsync);
            MarkAllReadCommand = new AsyncRelayCommand(MarkAllReadAsync);
            StartSelectionCommand = new RelayCommand(() => SetSelectionMode(true));
            CancelSelectionCommand = new RelayCommand(() => SetSelectionMode(false));
            ToggleSelectionCommand = new RelayCommand<SmsMessageItemViewModel>(ToggleSelection);
            DeleteSelectedCommand = new AsyncRelayCommand(DeleteSelectedAsync);

            // Loading the conversations is deferred to InitializeAsync, so the app start is not
            // slowed down for users who never open the sms tab.
            _hasPermission = _smsService.HasReadPermission && _smsService.HasSendPermission;
        }

        /// <summary>Gets a value indicating whether the platform supports messages.</summary>
        public bool IsSupported
        {
            get { return _smsService.IsSupported; }
        }

        /// <summary>Gets a value indicating whether the messages may be read and sent.</summary>
        public bool HasPermission
        {
            get { return _hasPermission; }
            private set { SetProperty(ref _hasPermission, value); }
        }

        /// <summary>Gets a value indicating whether the message permission is missing.</summary>
        public bool NeedsPermission
        {
            get { return _smsService.IsSupported && !_hasPermission; }
        }

        /// <summary>Gets a value indicating whether aNote is the default SMS app.</summary>
        public bool IsDefaultSmsApp
        {
            get { return _smsService.IsDefaultSmsApp; }
        }

        /// <summary>Gets a value indicating whether the app should be set as default SMS app.</summary>
        public bool NeedsDefaultApp
        {
            get { return _smsService.IsSupported && _hasPermission && !_smsService.IsDefaultSmsApp; }
        }

        /// <summary>Gets or sets the search filter.</summary>
        public string Filter
        {
            get { return _filter; }
            set
            {
                if (SetProperty(ref _filter, value))
                {
                    OnPropertyChanged(nameof(FilteredThreads), nameof(HasNoMatches));
                }
            }
        }

        /// <summary>Gets the conversations matching the filter.</summary>
        public IReadOnlyList<SmsThreadItemViewModel> FilteredThreads
        {
            get
            {
                string query = _filter?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(query))
                    return _threads;
                return _threads.Where(t => t.Matches(query)).ToList();
            }
        }

        /// <summary>Gets a value indicating whether there are no conversations at all.</summary>
        public bool IsEmpty
        {
            get { return _threads.Count == 0; }
        }

        /// <summary>Gets a value indicating whether the filter has no matches.</summary>
        public bool HasNoMatches
        {
            get { return !IsEmpty && (FilteredThreads.Count == 0); }
        }

        /// <summary>Gets the text showing the number of conversations.</summary>
        public string CountText
        {
            get { return _languageService.LoadTextFmt("sms_count", _threads.Count); }
        }

        /// <summary>Gets a value indicating whether a conversation is currently open.</summary>
        public bool IsConversationOpen
        {
            get { return _isConversationOpen; }
            private set { SetProperty(ref _isConversationOpen, value); }
        }

        /// <summary>Gets a value indicating whether a new (empty) conversation is open.</summary>
        public bool IsNewConversation
        {
            get { return _openThreadId == 0; }
        }

        /// <summary>Gets the title of the open conversation.</summary>
        public string ConversationTitle
        {
            get { return _openTitle; }
        }

        /// <summary>Gets or sets the phone number of a new conversation.</summary>
        public string OpenAddress
        {
            get { return _openAddress; }
            set
            {
                if (SetProperty(ref _openAddress, value))
                    OnPropertyChanged(nameof(CanSend));
            }
        }

        /// <summary>Gets the messages of the open conversation, the oldest first.</summary>
        public IReadOnlyList<SmsMessageItemViewModel> Messages
        {
            get { return _messages; }
        }

        /// <summary>Gets a value indicating whether the open conversation has no messages.</summary>
        public bool HasNoMessages
        {
            get { return _messages.Count == 0; }
        }

        /// <summary>Gets or sets the text which is about to be sent.</summary>
        public string ComposerText
        {
            get { return _composerText; }
            set
            {
                if (SetProperty(ref _composerText, value))
                    OnPropertyChanged(nameof(CanSend));
            }
        }

        /// <summary>Gets a value indicating whether the message can be sent.</summary>
        public bool CanSend
        {
            get
            {
                bool hasAddress = (_openThreadId != 0) || !string.IsNullOrWhiteSpace(_openAddress);
                return !string.IsNullOrWhiteSpace(_composerText) && hasAddress;
            }
        }

        public ICommand OpenThreadCommand { get; }
        public ICommand ComposeNewCommand { get; }
        public ICommand CloseConversationCommand { get; }
        public ICommand SendCommand { get; }
        public ICommand GrantPermissionCommand { get; }
        public ICommand SetDefaultAppCommand { get; }
        public ICommand DeleteThreadCommand { get; }
        public ICommand MarkAllReadCommand { get; }
        public ICommand StartSelectionCommand { get; }
        public ICommand CancelSelectionCommand { get; }
        public ICommand ToggleSelectionCommand { get; }
        public ICommand DeleteSelectedCommand { get; }

        /// <summary>Gets or sets a value indicating whether messages can be selected.</summary>
        public bool IsSelectionMode
        {
            get { return _isSelectionMode; }
            private set
            {
                if (SetProperty(ref _isSelectionMode, value))
                    OnPropertyChanged(nameof(SelectedCount), nameof(HasSelection));
            }
        }

        /// <summary>Gets the number of selected messages.</summary>
        public int SelectedCount
        {
            get { return _selectedMessageIds.Count; }
        }

        /// <summary>Gets a value indicating whether at least one message is selected.</summary>
        public bool HasSelection
        {
            get { return _selectedMessageIds.Count > 0; }
        }

        /// <summary>Gets the text showing the number of selected messages.</summary>
        public string SelectionText
        {
            get { return _languageService.LoadTextFmt("sms_selected_count", _selectedMessageIds.Count); }
        }

        /// <summary>Determines whether a message is currently selected.</summary>
        public bool IsSelected(SmsMessageItemViewModel message)
        {
            return (message != null) && _selectedMessageIds.Contains(message.Model.Id);
        }

        /// <summary>Enters the selection mode and selects the given message.</summary>
        public void SelectMessage(SmsMessageItemViewModel message)
        {
            if (message == null)
                return;
            _selectedMessageIds.Clear();
            _selectedMessageIds.Add(message.Model.Id);
            IsSelectionMode = true;
            RefreshSelection();
        }

        /// <summary>Toggles the selection of a message.</summary>
        public void ToggleSelection(SmsMessageItemViewModel message)
        {
            if (message == null)
                return;
            if (!IsSelectionMode)
            {
                SelectMessage(message);
                return;
            }

            long id = message.Model.Id;
            if (!_selectedMessageIds.Remove(id))
                _selectedMessageIds.Add(id);
            RefreshSelection();
        }

        private void SetSelectionMode(bool enabled)
        {
            if (!enabled)
                _selectedMessageIds.Clear();
            IsSelectionMode = enabled;
            RefreshSelection();
        }

        private void RefreshSelection()
        {
            OnPropertyChanged(nameof(SelectedCount), nameof(HasSelection), nameof(SelectionText), nameof(Messages));
        }

        /// <summary>
        /// Initializes the sms tab, requests the permission if necessary and loads the threads.
        /// </summary>
        public async Task InitializeAsync()
        {
            if (!_smsService.IsSupported)
                return;

            HasPermission = _smsService.HasReadPermission && _smsService.HasSendPermission;
            if (!HasPermission && !_permissionRequested)
            {
                _permissionRequested = true;
                HasPermission = await _smsService.RequestPermissionsAsync();
            }

            Reload();
            OnPropertyChanged(nameof(IsDefaultSmsApp), nameof(NeedsDefaultApp), nameof(NeedsPermission));
        }

        /// <summary>Reloads the conversations, and the open conversation if any.</summary>
        public void Reload()
        {
            ReloadThreads();

            // Do not replace the message list while the user is selecting messages.
            if (_isConversationOpen && (_openThreadId != 0) && !IsSelectionMode)
                LoadMessages();

            OnPropertyChanged(nameof(HasPermission), nameof(IsDefaultSmsApp), nameof(NeedsDefaultApp), nameof(NeedsPermission));
        }

        /// <summary>Reloads only the conversation list.</summary>
        public void ReloadThreads()
        {
            _hasPermission = _smsService.HasReadPermission && _smsService.HasSendPermission;
            try
            {
                IReadOnlyList<SmsThreadModel> threads = _hasPermission
                    ? _smsService.GetThreadsAsync().GetAwaiter().GetResult()
                    : new List<SmsThreadModel>();
                _threads = threads.Select(t => new SmsThreadItemViewModel(t)).ToList();
            }
            catch (Exception)
            {
                _threads = new List<SmsThreadItemViewModel>();
            }

            OnPropertyChanged(nameof(FilteredThreads), nameof(IsEmpty), nameof(HasNoMatches), nameof(CountText));
        }

        /// <summary>
        /// Re-reads the permission and default-app state, e.g. after returning from the system
        /// settings.
        /// </summary>
        public void RefreshState()
        {
            _hasPermission = _smsService.HasReadPermission && _smsService.HasSendPermission;
            OnPropertyChanged(nameof(HasPermission), nameof(NeedsPermission), nameof(IsDefaultSmsApp), nameof(NeedsDefaultApp));
        }

        /// <summary>Closes the open conversation.</summary>
        public void CloseConversation()
        {
            SetSelectionMode(false);
            IsConversationOpen = false;
            _openThreadId = 0;
            _openAddress = null;
            _openTitle = null;
            _messages = new List<SmsMessageItemViewModel>();
            _recipientSuggestions = null;
            _recipientLookup = null;
            OnPropertyChanged(nameof(Messages), nameof(IsNewConversation), nameof(HasNoMessages), nameof(CanSend));
        }

        private async Task OpenThreadAsync(SmsThreadItemViewModel thread)
        {
            if (thread == null)
                return;

            SetSelectionMode(false);
            _openThreadId = thread.Model.ThreadId;
            _openAddress = thread.Model.Address;
            _openTitle = thread.Model.Title;
            _messages = new List<SmsMessageItemViewModel>();
            IsConversationOpen = true;
            OnPropertyChanged(nameof(IsNewConversation), nameof(ConversationTitle), nameof(OpenAddress), nameof(Messages), nameof(HasNoMessages), nameof(CanSend));

            LoadMessages();

            // Opening a conversation marks its messages as read.
            try
            {
                await _smsService.MarkThreadReadAsync(_openThreadId);
            }
            catch (Exception)
            {
            }
            ReloadThreads();
        }

        private void ComposeNew()
        {
            ComposeNew(null, null);
        }

        /// <summary>
        /// Opens a new conversation composer, optionally pre-filled with a phone number and body.
        /// </summary>
        /// <param name="phoneNumber">Phone number to send to, or null for an empty To field.</param>
        /// <param name="body">Optional message body to pre-fill.</param>
        public void ComposeNew(string phoneNumber, string body = null)
        {
            SetSelectionMode(false);
            _openThreadId = 0;
            _openAddress = phoneNumber?.Trim() ?? string.Empty;
            _openTitle = _languageService["sms_new_message"];
            _messages = new List<SmsMessageItemViewModel>();
            _composerText = body ?? string.Empty;
            _recipientSuggestions = null;
            _recipientLookup = null;
            IsConversationOpen = true;
            OnPropertyChanged(
                nameof(IsNewConversation),
                nameof(ConversationTitle),
                nameof(OpenAddress),
                nameof(Messages),
                nameof(HasNoMessages),
                nameof(ComposerText),
                nameof(CanSend));
        }

        /// <summary>
        /// Handles a pending SMS request (either opening an existing conversation from a
        /// notification/floating popup, or composing a new message from a contact action or
        /// external sms/smsto intent).
        /// </summary>
        /// <param name="request">The SMS request.</param>
        public void HandleIntent(SmsIntentRequest request)
        {
            if (request == null)
                return;

            if (request.OpenConversation || request.ThreadId > 0)
            {
                OpenConversationByIntent(request);
                return;
            }

            ComposeNew(request.PhoneNumber, request.Body);
        }

        private void OpenConversationByIntent(SmsIntentRequest request)
        {
            ReloadThreads();

            SmsThreadItemViewModel match = null;
            if (request.ThreadId > 0)
                match = _threads.FirstOrDefault(t => t.Model.ThreadId == request.ThreadId);

            if (match == null && !string.IsNullOrWhiteSpace(request.PhoneNumber))
            {
                string targetNormalized = NormalizePhoneDigits(request.PhoneNumber);
                match = _threads.FirstOrDefault(t =>
                {
                    if (string.IsNullOrWhiteSpace(t.Model.Address))
                        return false;
                    if (string.Equals(t.Model.Address.Trim(), request.PhoneNumber.Trim(), StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (!string.IsNullOrEmpty(targetNormalized))
                        return string.Equals(NormalizePhoneDigits(t.Model.Address), targetNormalized, StringComparison.Ordinal);
                    return false;
                });
            }

            if (match != null)
            {
                _ = OpenThreadAsync(match);
                return;
            }

            if (request.ThreadId > 0)
            {
                var fallback = new SmsThreadItemViewModel(new SmsThreadModel
                {
                    ThreadId = request.ThreadId,
                    Address = request.PhoneNumber,
                });
                _ = OpenThreadAsync(fallback);
                return;
            }

            ComposeNew(request.PhoneNumber, request.Body);
        }

        private static string NormalizePhoneDigits(string number)
        {
            if (string.IsNullOrWhiteSpace(number))
                return null;
            string digits = new string(number.Where(char.IsDigit).ToArray());
            if (digits.Length > 9)
                digits = digits.Substring(digits.Length - 9);
            return string.IsNullOrEmpty(digits) ? null : digits;
        }

        private static string ExtractAllDigits(string number)
        {
            if (string.IsNullOrWhiteSpace(number))
                return string.Empty;
            return new string(number.Where(char.IsDigit).ToArray());
        }

        /// <summary>
        /// Searches aNote's internal contacts storage and device call history for matching recipients.
        /// </summary>
        public async Task<IReadOnlyList<SmsRecipientSuggestion>> SearchRecipientsAsync(string query, CancellationToken cancellationToken = default)
        {
            await EnsureRecipientSuggestionsLoadedAsync().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || _recipientSuggestions == null || _recipientSuggestions.Count == 0)
                return Array.Empty<SmsRecipientSuggestion>();

            string trimmed = query?.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return _recipientSuggestions.Take(30).ToList();

            string queryLower = trimmed.ToLowerInvariant();
            string queryDigits = ExtractAllDigits(trimmed);

            return _recipientSuggestions
                .Where(s => s.Matches(queryLower, queryDigits))
                .Take(30)
                .ToList();
        }

        /// <summary>
        /// Gets the cached recipient suggestion metadata for a phone number, if any.
        /// </summary>
        public SmsRecipientSuggestion GetRecipientSuggestion(string phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber) || _recipientLookup == null)
                return null;
            _recipientLookup.TryGetValue(phoneNumber.Trim(), out SmsRecipientSuggestion suggestion);
            return suggestion;
        }

        private async Task EnsureRecipientSuggestionsLoadedAsync()
        {
            if (_recipientSuggestions != null)
                return;

            var suggestions = new List<SmsRecipientSuggestion>();
            var lookup = new Dictionary<string, SmsRecipientSuggestion>(StringComparer.Ordinal);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Internal aNote contacts first (sorted by name, then phone).
            if (_repositoryModel?.Contacts != null)
            {
                var contactEntries = new List<SmsRecipientSuggestion>();
                foreach (ContactModel contact in _repositoryModel.Contacts)
                {
                    if (contact?.Phones == null)
                        continue;
                    string name = contact.Name?.Trim();
                    foreach (string rawPhone in contact.Phones)
                    {
                        string phone = rawPhone?.Trim();
                        if (string.IsNullOrEmpty(phone))
                            continue;
                        contactEntries.Add(new SmsRecipientSuggestion(name, phone, SmsRecipientSource.Contact));
                    }
                }

                contactEntries.Sort((a, b) =>
                {
                    int nameCmp = string.Compare(a.DisplayName ?? string.Empty, b.DisplayName ?? string.Empty, StringComparison.CurrentCultureIgnoreCase);
                    if (nameCmp != 0)
                        return nameCmp;
                    return string.Compare(a.PhoneNumber, b.PhoneNumber, StringComparison.OrdinalIgnoreCase);
                });

                foreach (SmsRecipientSuggestion entry in contactEntries)
                {
                    string key = NormalizePhoneDigits(entry.PhoneNumber) ?? entry.PhoneNumber;
                    if (seenKeys.Add(key))
                    {
                        suggestions.Add(entry);
                        lookup[entry.PhoneNumber] = entry;
                    }
                }
            }

            // Recent call history next (newest first, deduped against contacts and earlier calls).
            if (_phoneService != null && _phoneService.IsSupported && _phoneService.HasPermissions)
            {
                try
                {
                    IReadOnlyList<CallLogEntryModel> callLog = await _phoneService.GetCallLogAsync().ConfigureAwait(false);
                    if (callLog != null)
                    {
                        foreach (CallLogEntryModel call in callLog)
                        {
                            string phone = call?.Number?.Trim();
                            if (string.IsNullOrEmpty(phone))
                                continue;
                            string key = NormalizePhoneDigits(phone) ?? phone;
                            if (seenKeys.Add(key))
                            {
                                var entry = new SmsRecipientSuggestion(call.DisplayName?.Trim(), phone, SmsRecipientSource.CallLog);
                                suggestions.Add(entry);
                                lookup[entry.PhoneNumber] = entry;
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            _recipientSuggestions = suggestions;
            _recipientLookup = lookup;
        }

        private void LoadMessages()
        {
            try
            {
                IReadOnlyList<SmsMessageModel> messages = _smsService.GetMessagesAsync(_openThreadId).GetAwaiter().GetResult();
                _messages = messages.Select(m => new SmsMessageItemViewModel(m)).ToList();
            }
            catch (Exception)
            {
                _messages = new List<SmsMessageItemViewModel>();
            }
            OnPropertyChanged(nameof(Messages), nameof(HasNoMessages));
        }

        /// <summary>Sends the text of the composer to the open conversation.</summary>
        public async Task SendAsync()
        {
            string body = _composerText?.Trim();
            if (string.IsNullOrEmpty(body))
                return;

            string address = _openAddress?.Trim();
            if (string.IsNullOrEmpty(address))
                return;

            try
            {
                await _smsService.SendSmsAsync(address, body);
                ComposerText = string.Empty;
                _feedbackService?.ShowToast(_languageService["sms_sent"]);

                // Show the sent message immediately: the provider may not contain it yet, and when
                // aNote is not the default SMS app it does not record sent messages at all.
                // Newest messages are shown at the top of the conversation.
                _messages.Insert(0, new SmsMessageItemViewModel(new SmsMessageModel
                {
                    Id = -DateTime.UtcNow.Ticks,
                    ThreadId = _openThreadId,
                    Address = address,
                    Body = body,
                    Incoming = false,
                    DateUtc = DateTime.UtcNow,
                }));
                OnPropertyChanged(nameof(Messages), nameof(HasNoMessages));

                ReloadThreads();
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["sms_send_failed"], FeedbackSeverity.Warning);
            }
        }

        /// <summary>Asks the user for the message permissions.</summary>
        public async Task GrantPermissionAsync()
        {
            HasPermission = await _smsService.RequestPermissionsAsync();
            Reload();
            OnPropertyChanged(nameof(NeedsPermission), nameof(NeedsDefaultApp));
        }

        /// <summary>Asks the user to make aNote the default SMS app.</summary>
        public async Task SetDefaultAppAsync()
        {
            await _smsService.RequestDefaultSmsAppAsync();
            RefreshState();
        }

        /// <summary>Deletes a whole conversation after a confirmation.</summary>
        public async Task DeleteThreadAsync(SmsThreadItemViewModel thread)
        {
            if (thread == null)
                return;
            if (!EnsureDefaultApp())
                return;

            MessageBoxResult answer = await _feedbackService.ShowMessageAsync(
                _languageService["sms_delete_thread_confirm"], _languageService["sms_delete"], MessageBoxButtons.YesNoCancel, false);
            if (answer != MessageBoxResult.Yes)
                return;

            try
            {
                await _smsService.DeleteThreadAsync(thread.Model.ThreadId);
            }
            catch (Exception)
            {
            }
            ReloadThreads();
        }

        /// <summary>Marks all messages of all conversations as read.</summary>
        public async Task MarkAllReadAsync()
        {
            if (!EnsureDefaultApp())
                return;

            try
            {
                await _smsService.MarkAllThreadsReadAsync();
            }
            catch (Exception)
            {
            }
            ReloadThreads();
        }

        /// <summary>Deletes the selected messages after a confirmation.</summary>
        public async Task DeleteSelectedAsync()
        {
            if (_selectedMessageIds.Count == 0)
                return;
            if (!EnsureDefaultApp())
                return;

            MessageBoxResult answer = await _feedbackService.ShowMessageAsync(
                _languageService.LoadTextFmt("sms_delete_messages_confirm", _selectedMessageIds.Count),
                _languageService["sms_delete"], MessageBoxButtons.YesNoCancel, false);
            if (answer != MessageBoxResult.Yes)
                return;

            try
            {
                await _smsService.DeleteMessagesAsync(_selectedMessageIds.ToList());
            }
            catch (Exception)
            {
            }

            SetSelectionMode(false);
            LoadMessages();
            ReloadThreads();
        }

        private bool EnsureDefaultApp()
        {
            if (_smsService.IsDefaultSmsApp)
                return true;

            _feedbackService?.ShowToast(_languageService["sms_needs_default_short"], FeedbackSeverity.Warning);
            return false;
        }
    }

    /// <summary>
    /// View model for a single conversation.
    /// </summary>
    public class SmsThreadItemViewModel
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SmsThreadItemViewModel"/> class.
        /// </summary>
        public SmsThreadItemViewModel(SmsThreadModel model)
        {
            Model = model;
        }

        /// <summary>Gets the wrapped thread.</summary>
        public SmsThreadModel Model { get; }

        /// <summary>Gets the name to show for the conversation.</summary>
        public string Title
        {
            get { return Model.Title; }
        }

        /// <summary>Gets the last message.</summary>
        public string Snippet
        {
            get { return Model.Snippet; }
        }

        /// <summary>Gets the time of the last message.</summary>
        public string TimeText
        {
            get
            {
                DateTime local = Model.DateUtc.ToLocalTime();
                return (local.Date == DateTime.Today)
                    ? local.ToString("HH:mm")
                    : local.ToString("d MMM");
            }
        }

        /// <summary>Gets a value indicating whether the conversation has unread messages.</summary>
        public bool HasUnread
        {
            get { return Model.UnreadCount > 0; }
        }

        /// <summary>Determines whether the conversation matches a search query.</summary>
        public bool Matches(string query)
        {
            if (string.IsNullOrEmpty(query))
                return true;
            if (Title != null && Title.ToLowerInvariant().Contains(query))
                return true;
            if (Model.Address != null && Model.Address.ToLowerInvariant().Contains(query.Replace(" ", "")))
                return true;
            return false;
        }
    }

    /// <summary>
    /// View model for a single message.
    /// </summary>
    public class SmsMessageItemViewModel
    {
        private IReadOnlyList<SmsEntity> _detectedEntities;
        private IReadOnlyList<SmsEntity> _uniqueEntities;

        /// <summary>
        /// Initializes a new instance of the <see cref="SmsMessageItemViewModel"/> class.
        /// </summary>
        public SmsMessageItemViewModel(SmsMessageModel model)
        {
            Model = model;
        }

        /// <summary>Gets the wrapped message.</summary>
        public SmsMessageModel Model { get; }

        /// <summary>Gets the text of the message.</summary>
        public string Body
        {
            get { return Model.Body; }
        }

        /// <summary>Gets a value indicating whether the message was received.</summary>
        public bool IsIncoming
        {
            get { return Model.Incoming; }
        }

        /// <summary>Gets the time of the message.</summary>
        public string TimeText
        {
            get { return Model.DateUtc.ToLocalTime().ToString("g"); }
        }

        /// <summary>Gets all URLs and phone numbers detected in the message body.</summary>
        public IReadOnlyList<SmsEntity> DetectedEntities
        {
            get { return _detectedEntities ??= SmsEntityExtractor.Extract(Model?.Body); }
        }

        /// <summary>Gets unique URLs and phone numbers detected in the message body.</summary>
        public IReadOnlyList<SmsEntity> UniqueEntities
        {
            get { return _uniqueEntities ??= SmsEntityExtractor.ExtractUnique(Model?.Body); }
        }
    }

    /// <summary>
    /// Origin of a recipient suggestion shown in the SMS "To" autocomplete dropdown.
    /// </summary>
    public enum SmsRecipientSource
    {
        Contact,
        CallLog,
    }

    /// <summary>
    /// Represents a contact or recent caller suggested in the SMS "To" field.
    /// </summary>
    public class SmsRecipientSuggestion
    {
        private readonly string _displayNameLower;
        private readonly string _phoneLower;
        private readonly string _phoneDigits;

        public SmsRecipientSuggestion(string displayName, string phoneNumber, SmsRecipientSource source)
        {
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
            PhoneNumber = phoneNumber?.Trim() ?? string.Empty;
            Source = source;
            _displayNameLower = DisplayName?.ToLowerInvariant() ?? string.Empty;
            _phoneLower = PhoneNumber.ToLowerInvariant();
            _phoneDigits = new string(PhoneNumber.Where(char.IsDigit).ToArray());
        }

        public string DisplayName { get; }

        public string PhoneNumber { get; }

        public SmsRecipientSource Source { get; }

        public bool Matches(string queryLower, string queryDigits)
        {
            if (string.IsNullOrEmpty(queryLower))
                return true;
            if (_displayNameLower.Contains(queryLower, StringComparison.Ordinal))
                return true;
            if (_phoneLower.Contains(queryLower, StringComparison.Ordinal))
                return true;
            if (!string.IsNullOrEmpty(queryDigits) && _phoneDigits.Contains(queryDigits, StringComparison.Ordinal))
                return true;
            return false;
        }
    }
}
