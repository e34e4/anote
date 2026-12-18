// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// Searches all local tabs at once: notes, clips, bookmarks, contacts, calendar events, SMS,
    /// call history, mail, passwords, Telegram, RSS articles and AI conversation history.
    /// Results are grouped per source, can be filtered by source chips, and opened in their tab.
    /// </summary>
    public class GlobalSearchViewModel : IDisposable
    {
        /// <summary>Default debounce delay in milliseconds for incremental typing.</summary>
        public const int DefaultDebounceMs = 200;

        private const int MaxNotes = 40;
        private const int MaxClips = 25;
        private const int MaxBookmarks = 25;
        private const int MaxContacts = 25;
        private const int MaxCalendar = 25;
        private const int MaxSms = 25;
        private const int MaxCalls = 25;
        private const int MaxMail = 30;
        private const int MaxTelegram = 20;
        private const int MaxRss = 30;
        private const int MaxPasswords = 20;
        private const int MaxAiHistory = 25;
        private const int CalendarSearchRangeDays = 365;

        private static readonly SourceDescriptor[] AllSourceDescriptors =
        {
            new SourceDescriptor(GlobalSearchKind.Note, "global_search_group_notes", "📝", 0),
            new SourceDescriptor(GlobalSearchKind.Clip, "global_search_group_clip", "📋", 1),
            new SourceDescriptor(GlobalSearchKind.Bookmark, "global_search_group_bookmarks", "🔖", 2),
            new SourceDescriptor(GlobalSearchKind.Contact, "global_search_group_contacts", "👤", 3),
            new SourceDescriptor(GlobalSearchKind.Calendar, "global_search_group_calendar", "📅", 5),
            new SourceDescriptor(GlobalSearchKind.Sms, "global_search_group_sms", "💬", 7),
            new SourceDescriptor(GlobalSearchKind.CallHistory, "global_search_group_calls", "📞", 11),
            new SourceDescriptor(GlobalSearchKind.Mail, "global_search_group_mail", "✉️", 13),
            new SourceDescriptor(GlobalSearchKind.Password, "global_search_group_password", "🔑", 16),
            new SourceDescriptor(GlobalSearchKind.Telegram, "global_search_group_tg", "✈", 17),
            new SourceDescriptor(GlobalSearchKind.Rss, "global_search_group_rss", "📰", 18),
            new SourceDescriptor(GlobalSearchKind.AiHistory, "global_search_group_ai", "✨", 19),
        };

        private readonly IRepositoryStorageService _repositoryService;
        private readonly IClipboardHistoryService _clipboardHistoryService;
        private readonly IMailService _mailService;
        private readonly ITelegramService _telegramService;
        private readonly IRssArticleCacheService _rssArticleCacheService;
        private readonly IPasswordVaultService _passwordVaultService;
        private readonly ISafeKeyService _safeKeyService;
        private readonly ILanguageService _languageService;
        private readonly ISettingsService _settingsService;
        private readonly ILanBridgeService _lanBridgeService;
        private readonly IDeviceSmsService _deviceSmsService;
        private readonly IDevicePhoneService _devicePhoneService;
        private readonly IDeviceCalendarService _deviceCalendarService;
        private readonly IAbroAiStoreService _abroAiStoreService;

        private readonly object _stateLock = new object();
        private readonly object _debounceLock = new object();
        private readonly List<GlobalSearchGroup> _allGroups = new List<GlobalSearchGroup>();
        private readonly List<GlobalSearchGroup> _groups = new List<GlobalSearchGroup>();
        private readonly HashSet<GlobalSearchKind> _selectedSources = new HashSet<GlobalSearchKind>();
        private readonly List<CommandPaletteAction> _matchingActions = new List<CommandPaletteAction>();
        private readonly List<CommandPaletteTab> _matchingTabs = new List<CommandPaletteTab>();
        private CancellationTokenSource _debounceCts;
        private int _searchSequence;
        private bool _isSearching;
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="GlobalSearchViewModel"/> class.
        /// </summary>
        public GlobalSearchViewModel(
            IRepositoryStorageService repositoryService,
            IClipboardHistoryService clipboardHistoryService,
            IMailService mailService,
            ITelegramService telegramService,
            IRssArticleCacheService rssArticleCacheService,
            IPasswordVaultService passwordVaultService,
            ISafeKeyService safeKeyService,
            ILanguageService languageService = null,
            ISettingsService settingsService = null,
            ILanBridgeService lanBridgeService = null,
            IDeviceSmsService deviceSmsService = null,
            IDevicePhoneService devicePhoneService = null,
            IDeviceCalendarService deviceCalendarService = null,
            IAbroAiStoreService abroAiStoreService = null)
        {
            _repositoryService = repositoryService;
            _clipboardHistoryService = clipboardHistoryService;
            _mailService = mailService;
            _telegramService = telegramService;
            _rssArticleCacheService = rssArticleCacheService;
            _passwordVaultService = passwordVaultService;
            _safeKeyService = safeKeyService;
            _languageService = languageService;
            _settingsService = settingsService;
            _lanBridgeService = lanBridgeService;
            _deviceSmsService = deviceSmsService;
            _devicePhoneService = devicePhoneService;
            _deviceCalendarService = deviceCalendarService;
            _abroAiStoreService = abroAiStoreService;

            RefreshCommandPalette(string.Empty);
        }

        /// <summary>
        /// Raised when <see cref="IsSearching"/>, <see cref="Groups"/>, or source filters change.
        /// </summary>
        public event EventHandler SearchStateChanged;

        /// <summary>Gets or sets the search text.</summary>
        public string Query { get; set; }

        /// <summary>Gets a value indicating whether an asynchronous search is currently running.</summary>
        public bool IsSearching
        {
            get
            {
                lock (_stateLock)
                    return _isSearching;
            }
        }

        /// <summary>Gets the filtered result groups of the last search.</summary>
        public IReadOnlyList<GlobalSearchGroup> Groups
        {
            get
            {
                lock (_stateLock)
                    return _groups.ToList();
            }
        }

        /// <summary>Gets the currently selected source filters. Empty means all sources.</summary>
        public IReadOnlyCollection<GlobalSearchKind> SelectedSources
        {
            get
            {
                lock (_stateLock)
                    return _selectedSources.ToList();
            }
        }

        /// <summary>Gets a value indicating whether one or more source filter chips are active.</summary>
        public bool HasActiveSourceFilter
        {
            get
            {
                lock (_stateLock)
                    return _selectedSources.Count > 0;
            }
        }

        /// <summary>Gets the source filter chips with live hit counts and selection state.</summary>
        public IReadOnlyList<GlobalSearchSourceChip> SourceChips
        {
            get
            {
                lock (_stateLock)
                {
                    var chips = new List<GlobalSearchSourceChip>(AllSourceDescriptors.Length);
                    foreach (SourceDescriptor descriptor in AllSourceDescriptors)
                    {
                        int hitCount = 0;
                        foreach (GlobalSearchGroup group in _allGroups)
                        {
                            if (group.Kind == descriptor.Kind)
                            {
                                hitCount = group.Hits.Count;
                                break;
                            }
                        }

                        chips.Add(new GlobalSearchSourceChip
                        {
                            Kind = descriptor.Kind,
                            TitleKey = descriptor.TitleKey,
                            Emoji = descriptor.Emoji,
                            TabIndex = descriptor.TabIndex,
                            HitCount = hitCount,
                            IsSelected = _selectedSources.Contains(descriptor.Kind),
                        });
                    }
                    return chips;
                }
            }
        }

        /// <summary>Gets the quick actions matching the current query.</summary>
        public IReadOnlyList<CommandPaletteAction> MatchingActions => _matchingActions;

        /// <summary>Gets the main view tabs matching the current query.</summary>
        public IReadOnlyList<CommandPaletteTab> MatchingTabs => _matchingTabs;

        /// <summary>Gets a value indicating whether the user prefixed the query with '>' for commands only.</summary>
        public bool IsCommandOnlyMode => (Query ?? string.Empty).TrimStart().StartsWith(">", StringComparison.Ordinal);

        /// <summary>Gets the number of hits over all currently visible (filtered) groups.</summary>
        public int TotalCount
        {
            get
            {
                lock (_stateLock)
                    return _groups.Sum(group => group.Hits.Count);
            }
        }

        /// <summary>Gets the number of hits across all sources before source filter chips are applied.</summary>
        public int TotalUnfilteredCount
        {
            get
            {
                lock (_stateLock)
                    return _allGroups.Sum(group => group.Hits.Count);
            }
        }

        /// <summary>Gets a value indicating whether any action, tab, or content hit matched.</summary>
        public bool HasAnyMatches => _matchingActions.Count > 0 || _matchingTabs.Count > 0 || TotalCount > 0;

        /// <summary>Gets a value indicating whether a search text was entered.</summary>
        public bool HasQuery => !IsCommandOnlyMode && !string.IsNullOrWhiteSpace(Query) && Query.Trim().Length >= 2;

        /// <summary>Gets a value indicating whether the search completed and returned nothing.</summary>
        public bool IsEmpty => HasQuery && !IsSearching && TotalCount == 0;

        /// <summary>Gets the hint shown when the query is too short.</summary>
        public bool NeedsMoreCharacters => !HasQuery;

        /// <summary>Returns whether a specific source filter chip is selected.</summary>
        public bool IsSourceSelected(GlobalSearchKind kind)
        {
            lock (_stateLock)
                return _selectedSources.Contains(kind);
        }

        /// <summary>Returns the unfiltered hit count for a specific source from the last search.</summary>
        public int GetSourceHitCount(GlobalSearchKind kind)
        {
            lock (_stateLock)
            {
                GlobalSearchGroup group = _allGroups.FirstOrDefault(g => g.Kind == kind);
                return group?.Hits.Count ?? 0;
            }
        }

        /// <summary>Toggles a source filter chip and immediately updates <see cref="Groups"/>.</summary>
        public void ToggleSourceFilter(GlobalSearchKind kind)
        {
            lock (_stateLock)
            {
                if (!_selectedSources.Remove(kind))
                    _selectedSources.Add(kind);
                RebuildFilteredGroupsLocked();
            }
            RaiseSearchStateChanged();
        }

        /// <summary>Clears all active source filter chips (back to "All").</summary>
        public void ClearSourceFilters()
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _selectedSources.Count > 0;
                _selectedSources.Clear();
                RebuildFilteredGroupsLocked();
            }
            if (changed)
                RaiseSearchStateChanged();
        }

        /// <summary>
        /// Synchronously runs the search over all sources and rebuilds command palette + content groups.
        /// Prefer <see cref="SearchAsync"/> or <see cref="SearchDebouncedAsync"/> on UI threads.
        /// </summary>
        public void Search()
        {
            SearchAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Cancels any pending debounced search, refreshes the command palette immediately,
        /// waits <paramref name="debounceMs"/>, and executes <see cref="SearchAsync"/> off the UI thread.
        /// </summary>
        /// <returns>True when the search completed; false when cancelled or superseded by a newer query.</returns>
        public async Task<bool> SearchDebouncedAsync(int debounceMs = DefaultDebounceMs, CancellationToken externalToken = default)
        {
            CancellationTokenSource cts = ReplaceDebounceCts(externalToken);
            CancellationToken token = cts.Token;

            string raw = (Query ?? string.Empty).Trim();
            bool commandOnly = raw.StartsWith(">", StringComparison.Ordinal);
            string commandQuery = commandOnly ? raw.Substring(1).Trim() : raw;
            RefreshCommandPalette(commandQuery);

            if (commandOnly || raw.Length < 2)
            {
                Interlocked.Increment(ref _searchSequence);
                lock (_stateLock)
                {
                    _allGroups.Clear();
                    _groups.Clear();
                    _isSearching = false;
                }
                RaiseSearchStateChanged();
                return true;
            }

            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, token).ConfigureAwait(false);

                await SearchAsync(token).ConfigureAwait(false);
                return !token.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
        }

        /// <summary>
        /// Runs the search over all 12 sources off the UI thread, supporting cancellation and
        /// concurrent I/O across independent providers.
        /// </summary>
        public async Task SearchAsync(CancellationToken cancellationToken = default)
        {
            int version = Interlocked.Increment(ref _searchSequence);
            string raw = (Query ?? string.Empty).Trim();
            bool commandOnly = raw.StartsWith(">", StringComparison.Ordinal);
            string commandQuery = commandOnly ? raw.Substring(1).Trim() : raw;
            RefreshCommandPalette(commandQuery);

            if (commandOnly || raw.Length < 2)
            {
                lock (_stateLock)
                {
                    if (version == Volatile.Read(ref _searchSequence))
                    {
                        _allGroups.Clear();
                        _groups.Clear();
                        _isSearching = false;
                    }
                }
                RaiseSearchStateChanged();
                return;
            }

            lock (_stateLock)
            {
                if (version == Volatile.Read(ref _searchSequence))
                    _isSearching = true;
            }
            RaiseSearchStateChanged();

            try
            {
                List<GlobalSearchGroup> results = await Task.Run(
                    () => ExecuteAllSourcesAsync(raw, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                lock (_stateLock)
                {
                    if (version != Volatile.Read(ref _searchSequence))
                        return;

                    _allGroups.Clear();
                    _allGroups.AddRange(results);
                    RebuildFilteredGroupsLocked();
                    _isSearching = false;
                }
                RaiseSearchStateChanged();
            }
            catch (OperationCanceledException)
            {
                lock (_stateLock)
                {
                    if (version == Volatile.Read(ref _searchSequence))
                        _isSearching = false;
                }
                RaiseSearchStateChanged();
                throw;
            }
            catch (Exception)
            {
                lock (_stateLock)
                {
                    if (version == Volatile.Read(ref _searchSequence))
                        _isSearching = false;
                }
                RaiseSearchStateChanged();
            }
        }

        /// <summary>Cancels any pending debounced or in-flight debounced search.</summary>
        public void CancelPendingSearch()
        {
            CancellationTokenSource previous;
            lock (_debounceLock)
            {
                previous = _debounceCts;
                _debounceCts = null;
            }

            if (previous != null)
            {
                try { previous.Cancel(); }
                catch (ObjectDisposedException) { }
                previous.Dispose();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            CancelPendingSearch();
        }

        /// <summary>
        /// Refreshes only the quick actions and tab jumps for instant filtering while typing.
        /// </summary>
        public void RefreshCommandPalette(string commandQuery = null)
        {
            if (commandQuery == null)
            {
                string raw = (Query ?? string.Empty).Trim();
                commandQuery = raw.StartsWith(">", StringComparison.Ordinal) ? raw.Substring(1).Trim() : raw;
            }

            _matchingActions.Clear();
            foreach (CommandPaletteAction action in BuildQuickActions())
            {
                if (string.IsNullOrEmpty(commandQuery)
                    || Contains(action.Title, commandQuery)
                    || Contains(action.Detail, commandQuery)
                    || Contains(action.Keywords, commandQuery)
                    || Contains(action.Emoji, commandQuery))
                {
                    _matchingActions.Add(action);
                }
            }

            _matchingTabs.Clear();
            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            List<int> tabOrder = settings != null
                ? settings.GetEffectiveMainTabOrder()
                : SettingsModel.GetDefaultMainTabOrder();

            foreach (int tabIndex in tabOrder)
            {
                if (!MainViewTabCatalog.TryGetTab(tabIndex, out MainViewTabCatalog.TabDescriptor tab))
                    continue;

                string title = L(tab.LanguageKey, tab.LanguageKey);
                if (string.IsNullOrEmpty(commandQuery)
                    || Contains(title, commandQuery)
                    || Contains(tab.LanguageKey, commandQuery)
                    || Contains(tab.Emoji, commandQuery))
                {
                    _matchingTabs.Add(new CommandPaletteTab
                    {
                        TabIndex = tab.Index,
                        Emoji = tab.Emoji,
                        Title = title,
                        IsHidden = settings != null && settings.IsMainTabHidden(tab.Index),
                    });
                }
            }
        }

        /// <summary>
        /// Creates a new text or checklist note in the repository and returns its route.
        /// </summary>
        public string CreateNewNote(NoteType noteType)
        {
            _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
            if (repository == null)
                return null;

            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            var note = new NoteModel
            {
                NoteType = noteType,
                BackgroundColorHex = settings?.DefaultNoteColorHex ?? SettingsModel.StartDefaultNoteColorHex,
            };
            NoteInsertionMode insertionMode = settings?.DefaultNoteInsertion ?? NoteInsertionMode.AtTop;
            int insertionIndex = repository.Notes.IndexToInsertNewNote(insertionMode);
            repository.Notes.Insert(insertionIndex, note);
            repository.RefreshOrderModifiedAt();
            _repositoryService.TrySaveRepository(repository);
            return RouteNames.Combine(note.NoteType.GetRouteName(), note.Id);
        }

        /// <summary>
        /// Ensures today's daily journal note exists and returns its route.
        /// </summary>
        public string OpenOrCreateDailyJournal()
        {
            _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
            if (repository == null)
                return null;

            NoteModel today = DailyNoteHelper.EnsureTodayWithoutCalendar(repository, out bool changed);
            if (changed)
                _repositoryService.TrySaveRepository(repository);
            return today != null ? RouteNames.Combine(today.NoteType.GetRouteName(), today.Id) : null;
        }

        private CancellationTokenSource ReplaceDebounceCts(CancellationToken externalToken)
        {
            CancellationTokenSource next = externalToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
                : new CancellationTokenSource();

            CancellationTokenSource previous;
            lock (_debounceLock)
            {
                previous = _debounceCts;
                _debounceCts = next;
            }

            if (previous != null)
            {
                try { previous.Cancel(); }
                catch (ObjectDisposedException) { }
                previous.Dispose();
            }

            return next;
        }

        private void RebuildFilteredGroupsLocked()
        {
            _groups.Clear();
            if (_selectedSources.Count == 0)
            {
                _groups.AddRange(_allGroups);
                return;
            }

            foreach (GlobalSearchGroup group in _allGroups)
            {
                if (_selectedSources.Contains(group.Kind))
                    _groups.Add(group);
            }
        }

        private void RaiseSearchStateChanged()
        {
            SearchStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private async Task<List<GlobalSearchGroup>> ExecuteAllSourcesAsync(string query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            NoteRepositoryModel repository = null;
            try
            {
                _repositoryService?.LoadRepositoryOrDefault(out repository);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                repository = null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Snapshot RSS feed ids on this thread before launching concurrent I/O tasks.
            List<Guid> rssFeedIds = repository?.RssFeeds != null && repository.RssFeeds.Count > 0
                ? repository.RssFeeds.Select(feed => feed.Id).ToList()
                : null;

            // Launch independent I/O and async provider searches concurrently.
            Task<List<GlobalSearchHit>> clipsTask = Task.Run(() => SearchClips(query, cancellationToken), cancellationToken);
            Task<List<GlobalSearchHit>> calendarTask = SearchCalendarAsync(query, cancellationToken);
            Task<List<GlobalSearchHit>> smsTask = SearchSmsAsync(query, cancellationToken);
            Task<List<GlobalSearchHit>> callsTask = SearchCallHistoryAsync(query, cancellationToken);
            Task<List<GlobalSearchHit>> mailTask = Task.Run(() => SearchMail(query, cancellationToken), cancellationToken);
            Task<List<GlobalSearchHit>> passwordsTask = Task.Run(() => SearchPasswords(query, cancellationToken), cancellationToken);
            Task<List<GlobalSearchHit>> telegramTask = Task.Run(() => SearchTelegram(query, cancellationToken), cancellationToken);
            Task<List<GlobalSearchHit>> rssTask = Task.Run(() => SearchRss(rssFeedIds, query, cancellationToken), cancellationToken);
            Task<List<GlobalSearchHit>> aiTask = Task.Run(() => SearchAiHistory(query, cancellationToken), cancellationToken);

            // Fast in-memory repository searches run sequentially on this background thread to avoid
            // concurrent access to NoteRepositoryModel collections.
            List<GlobalSearchHit> notesHits = repository != null ? SearchNotes(repository, query, cancellationToken) : new List<GlobalSearchHit>();
            List<GlobalSearchHit> bookmarksHits = repository != null ? SearchBookmarks(repository, query, cancellationToken) : new List<GlobalSearchHit>();
            List<GlobalSearchHit> contactsHits = repository != null ? SearchContacts(repository, query, cancellationToken) : new List<GlobalSearchHit>();

            await Task.WhenAll(
                clipsTask,
                calendarTask,
                smsTask,
                callsTask,
                mailTask,
                passwordsTask,
                telegramTask,
                rssTask,
                aiTask).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            var groups = new List<GlobalSearchGroup>();
            AddGroupIfAny(groups, GlobalSearchKind.Note, "global_search_group_notes", 0, notesHits);
            AddGroupIfAny(groups, GlobalSearchKind.Clip, "global_search_group_clip", 1, clipsTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.Bookmark, "global_search_group_bookmarks", 2, bookmarksHits);
            AddGroupIfAny(groups, GlobalSearchKind.Contact, "global_search_group_contacts", 3, contactsHits);
            AddGroupIfAny(groups, GlobalSearchKind.Calendar, "global_search_group_calendar", 5, calendarTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.Sms, "global_search_group_sms", 7, smsTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.CallHistory, "global_search_group_calls", 11, callsTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.Mail, "global_search_group_mail", 13, mailTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.Password, "global_search_group_password", 16, passwordsTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.Telegram, "global_search_group_tg", 17, telegramTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.Rss, "global_search_group_rss", 18, rssTask.Result);
            AddGroupIfAny(groups, GlobalSearchKind.AiHistory, "global_search_group_ai", 19, aiTask.Result);
            return groups;
        }

        private List<CommandPaletteAction> BuildQuickActions()
        {
            bool lanRunning = _lanBridgeService?.IsRunning == true;
            return new List<CommandPaletteAction>
            {
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.NewNote,
                    Emoji = "📝",
                    Title = L("note_create_new", "New note"),
                    Detail = L("command_palette_new_note_desc", "Create a new text note"),
                    Keywords = "new note create write text",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.NewChecklist,
                    Emoji = "☑️",
                    Title = L("checklist_create_new", "New checklist"),
                    Detail = L("command_palette_new_checklist_desc", "Create a new checklist note"),
                    Keywords = "new checklist todo task list",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.DailyJournal,
                    Emoji = "📓",
                    Title = L("command_palette_daily_journal", "Daily journal"),
                    Detail = L("command_palette_daily_journal_desc", "Open or create today's journal note"),
                    Keywords = "daily journal diary today log",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.OpenAgenda,
                    Emoji = "📅",
                    Title = L("command_palette_agenda", "Agenda"),
                    Detail = L("command_palette_agenda_desc", "Today's events, due notes, and follow-ups"),
                    Keywords = "agenda today due follow calendar events overdue reminder",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.ScanQr,
                    Emoji = "🔳",
                    Title = L("command_palette_scan_qr", "Scan QR"),
                    Detail = L("command_palette_scan_qr_desc", "Open QR tab and scan a code"),
                    Keywords = "scan qr barcode camera code",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.ToggleLanBridge,
                    Emoji = "🌐",
                    Title = lanRunning
                        ? L("command_palette_stop_lan_bridge", "Stop LAN bridge")
                        : L("command_palette_start_lan_bridge", "Start LAN bridge"),
                    Detail = lanRunning
                        ? L("lan_bridge_running", "Server is running")
                        : L("gui_lan_bridge_desc", "Serve notes and clipboard over Wi-Fi"),
                    Keywords = "lan bridge wifi server web drop clipboard sync start stop",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.BackupNow,
                    Emoji = "💾",
                    Title = L("command_palette_backup_now", "Backup now"),
                    Detail = L("gui_backup_manual_desc", "Create a full local backup"),
                    Keywords = "backup export save archive snapshot now",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.TabVisibility,
                    Emoji = "👁️",
                    Title = L("gui_main_tab_order", "Main tab order & visibility"),
                    Detail = L("gui_main_tab_order_desc", "Reorder or show/hide tabs"),
                    Keywords = "tabs hide show visibility order customize",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.TextTools,
                    Emoji = "🔧",
                    Title = L("text_tools_title", "Text tools"),
                    Detail = L("command_palette_text_tools_desc", "Case, encode, hash and text transforms"),
                    Keywords = "text transform tools encode decode hash json base64",
                },
                new CommandPaletteAction
                {
                    Id = CommandPaletteActionId.Settings,
                    Emoji = "⚙️",
                    Title = L("show_settings", "Settings"),
                    Detail = L("command_palette_settings_desc", "Open app settings"),
                    Keywords = "settings preferences config options",
                },
            };
        }

        private string L(string key, string fallback)
        {
            if (_languageService == null)
                return fallback;
            string value = _languageService[key];
            return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
                ? fallback
                : value;
        }

        private static void AddGroupIfAny(List<GlobalSearchGroup> groups, GlobalSearchKind kind, string titleKey, int tabIndex, List<GlobalSearchHit> hits)
        {
            if (hits == null || hits.Count == 0)
                return;
            groups.Add(new GlobalSearchGroup(kind, titleKey, tabIndex, hits));
        }

        private List<GlobalSearchHit> SearchNotes(NoteRepositoryModel repository, string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            foreach (NoteModel note in repository.Notes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (note.InRecyclingBin)
                    continue;

                // Content of a note in a closed safe cannot be read, only its tags.
                bool locked = note.SafeId.HasValue && note.SafeId.Value != Guid.Empty
                    && !_safeKeyService.IsSafeOpen(note.SafeId.Value);
                string plain = locked ? string.Empty : NoteHtmlUtils.GetPlainText(note.HtmlContent);
                bool tagMatch = (note.Tags ?? new List<string>()).Any(tag => Contains(tag, query));
                if (locked && !tagMatch)
                    continue;

                if (!tagMatch && !Contains(plain, query))
                    continue;

                string title = locked ? "Encrypted note" : NoteHtmlUtils.GetTitle(note.HtmlContent);
                if (string.IsNullOrWhiteSpace(title))
                    title = FirstLine(plain);
                if (string.IsNullOrWhiteSpace(title))
                    title = "Untitled note";

                string detail = locked
                    ? string.Join(", ", note.Tags ?? new List<string>())
                    : Snippet(plain, query, 140);

                result.Add(new GlobalSearchHit
                {
                    Kind = GlobalSearchKind.Note,
                    Title = title,
                    Detail = detail,
                    Route = RouteNames.Combine(note.NoteType.GetRouteName(), note.Id),
                    TabIndex = 0,
                });

                if (result.Count >= MaxNotes)
                    break;
            }
            return result;
        }

        private List<GlobalSearchHit> SearchClips(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ClipboardHistoryModel history = _clipboardHistoryService?.LoadHistoryOrDefault();
                if (history?.Items == null)
                    return result;

                foreach (ClipboardItemModel item in history.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(item.Text) || !Contains(item.Text, query))
                        continue;
                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Clip,
                        Title = Snippet(item.Text, query, 80),
                        Detail = Snippet(item.Text, query, 160),
                        TabIndex = 1,
                        Filter = query,
                    });
                    if (result.Count >= MaxClips)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private List<GlobalSearchHit> SearchBookmarks(NoteRepositoryModel repository, string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            foreach (BookmarkModel bookmark in repository.Bookmarks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Contains(bookmark.Title, query) && !Contains(bookmark.Url, query) && !Contains(bookmark.Quote, query))
                    continue;
                result.Add(new GlobalSearchHit
                {
                    Kind = GlobalSearchKind.Bookmark,
                    Title = bookmark.Title ?? bookmark.Url,
                    Detail = bookmark.Url,
                    TabIndex = 2,
                    Filter = query,
                });
                if (result.Count >= MaxBookmarks)
                    break;
            }
            return result;
        }

        private List<GlobalSearchHit> SearchContacts(NoteRepositoryModel repository, string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                if (repository.Contacts == null || repository.Contacts.Count == 0)
                    return result;

                foreach (ContactModel contact in repository.Contacts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool nameMatch = Contains(contact.Name, query);
                    bool phoneMatch = contact.Phones != null && contact.Phones.Any(phone => Contains(phone, query));
                    bool notesMatch = Contains(contact.Notes, query);
                    ContactInteractionEntryModel matchedInteraction = contact.InteractionLog?
                        .FirstOrDefault(entry => Contains(entry.Summary, query));

                    if (!nameMatch && !phoneMatch && !notesMatch && matchedInteraction == null)
                        continue;

                    string phones = contact.Phones != null && contact.Phones.Count > 0
                        ? string.Join(", ", contact.Phones)
                        : string.Empty;
                    string title = !string.IsNullOrWhiteSpace(contact.Name) ? contact.Name : phones;
                    if (string.IsNullOrWhiteSpace(title))
                        title = "Contact";

                    string detail;
                    if (notesMatch && !string.IsNullOrWhiteSpace(contact.Notes))
                    {
                        string noteSnippet = Snippet(contact.Notes, query, 120);
                        detail = string.IsNullOrEmpty(phones) ? noteSnippet : phones + " · " + noteSnippet;
                    }
                    else if (matchedInteraction != null && !string.IsNullOrWhiteSpace(matchedInteraction.Summary))
                    {
                        string interactionSnippet = Snippet(matchedInteraction.Summary, query, 120);
                        detail = string.IsNullOrEmpty(phones) ? interactionSnippet : phones + " · " + interactionSnippet;
                    }
                    else
                    {
                        detail = phones;
                    }

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Contact,
                        Title = title,
                        Detail = detail,
                        TabIndex = 3,
                        Filter = query,
                    });

                    if (result.Count >= MaxContacts)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private async Task<List<GlobalSearchHit>> SearchCalendarAsync(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_deviceCalendarService == null || !_deviceCalendarService.IsSupported || !_deviceCalendarService.HasPermission)
                    return result;

                DateTime today = DateTime.Today;
                DateTime fromLocal = today.AddDays(-CalendarSearchRangeDays);
                DateTime toLocalExclusive = today.AddDays(CalendarSearchRangeDays + 1);

                IReadOnlyList<DeviceEventModel> events = await _deviceCalendarService
                    .GetEventsAsync(fromLocal, toLocalExclusive)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (events == null || events.Count == 0)
                    return result;

                DateTime nowUtc = DateTime.UtcNow;
                foreach (DeviceEventModel ev in events.OrderBy(item => Math.Abs((item.StartUtc - nowUtc).TotalSeconds)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool titleMatch = Contains(ev.Title, query);
                    bool descMatch = Contains(ev.Description, query);
                    bool locationMatch = Contains(ev.Location, query);
                    if (!titleMatch && !descMatch && !locationMatch)
                        continue;

                    DateTime startLocal = ev.StartUtc.ToLocalTime();
                    string when = ev.AllDay ? startLocal.ToString("d") : startLocal.ToString("g");
                    string extra = !string.IsNullOrWhiteSpace(ev.Location)
                        ? ev.Location
                        : (descMatch ? Snippet(ev.Description, query, 100) : string.Empty);

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Calendar,
                        Title = string.IsNullOrWhiteSpace(ev.Title) ? "(No title)" : ev.Title,
                        Detail = string.IsNullOrEmpty(extra) ? when : when + " · " + extra,
                        TabIndex = 5,
                        Filter = query,
                    });

                    if (result.Count >= MaxCalendar)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private async Task<List<GlobalSearchHit>> SearchSmsAsync(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_deviceSmsService == null || !_deviceSmsService.IsSupported || !_deviceSmsService.HasReadPermission)
                    return result;

                IReadOnlyList<SmsThreadModel> threads = await _deviceSmsService.GetThreadsAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (threads == null || threads.Count == 0)
                    return result;

                foreach (SmsThreadModel thread in threads)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Contains(thread.DisplayName, query)
                        && !Contains(thread.Address, query)
                        && !Contains(thread.Snippet, query))
                    {
                        continue;
                    }

                    string title = !string.IsNullOrWhiteSpace(thread.Title) ? thread.Title : (thread.Address ?? string.Empty);
                    string snippet = Snippet(thread.Snippet, query, 120);
                    string dateStr = thread.DateUtc != default ? thread.DateUtc.ToLocalTime().ToString("g") : string.Empty;
                    string detail = !string.IsNullOrEmpty(snippet) && !string.IsNullOrEmpty(dateStr)
                        ? snippet + " · " + dateStr
                        : (!string.IsNullOrEmpty(snippet) ? snippet : dateStr);

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Sms,
                        Title = title,
                        Detail = detail,
                        TabIndex = 7,
                        Filter = query,
                    });

                    if (result.Count >= MaxSms)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private async Task<List<GlobalSearchHit>> SearchCallHistoryAsync(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_devicePhoneService == null || !_devicePhoneService.IsSupported || !_devicePhoneService.HasPermissions)
                    return result;

                IReadOnlyList<CallLogEntryModel> entries = await _devicePhoneService.GetCallLogAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (entries == null || entries.Count == 0)
                    return result;

                foreach (CallLogEntryModel entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string direction = entry.Direction.ToString();
                    if (!Contains(entry.DisplayName, query)
                        && !Contains(entry.Number, query)
                        && !Contains(direction, query))
                    {
                        continue;
                    }

                    string title = !string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.DisplayName : (entry.Number ?? string.Empty);
                    var detailParts = new List<string>(3);
                    if (!string.IsNullOrWhiteSpace(entry.DisplayName) && !string.IsNullOrWhiteSpace(entry.Number))
                        detailParts.Add(entry.Number);
                    detailParts.Add(direction);
                    if (entry.DateUtc != default)
                        detailParts.Add(entry.DateUtc.ToLocalTime().ToString("g"));

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.CallHistory,
                        Title = title,
                        Detail = string.Join(" · ", detailParts),
                        TabIndex = 11,
                        Filter = query,
                    });

                    if (result.Count >= MaxCalls)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private List<GlobalSearchHit> SearchMail(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                MailStoreModel store = _mailService?.LoadStore();
                if (store?.Messages == null)
                    return result;

                foreach (MailMessageModel message in store.Messages.OrderByDescending(item => item.DateUtc))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Contains(message.Subject, query)
                        && !Contains(message.From, query)
                        && !Contains(message.To, query)
                        && !Contains(message.BodyText, query))
                    {
                        continue;
                    }

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Mail,
                        Title = string.IsNullOrWhiteSpace(message.Subject) ? message.From : message.Subject,
                        Detail = (message.From ?? string.Empty) + " · " + message.DateUtc.ToLocalTime().ToString("g"),
                        TabIndex = 13,
                        Filter = query,
                    });
                    if (result.Count >= MaxMail)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private List<GlobalSearchHit> SearchTelegram(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<TelegramChatModel> chats = _telegramService?.GetChats();
                if (chats == null)
                    return result;

                foreach (TelegramChatModel chat in chats)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Contains(chat.Title, query) && !Contains(chat.LastMessagePreview, query))
                        continue;
                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Telegram,
                        Title = chat.Title,
                        Detail = chat.LastMessagePreview ?? string.Empty,
                        TabIndex = 17,
                        Filter = query,
                    });
                    if (result.Count >= MaxTelegram)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private List<GlobalSearchHit> SearchRss(IReadOnlyList<Guid> feedIds, string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (feedIds == null || feedIds.Count == 0)
                    return result;

                IReadOnlyList<RssCachedArticleModel> articles = _rssArticleCacheService?.LoadArticles(feedIds);
                if (articles == null)
                    return result;

                foreach (RssCachedArticleModel article in articles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Contains(article.Title, query) && !Contains(article.Summary, query))
                        continue;
                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Rss,
                        Title = article.Title,
                        Detail = Snippet(article.Summary, query, 140),
                        TabIndex = 18,
                        Filter = query,
                    });
                    if (result.Count >= MaxRss)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private List<GlobalSearchHit> SearchPasswords(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_passwordVaultService?.IsUnlocked != true)
                    return result;

                foreach (PasswordEntryModel entry in _passwordVaultService.Vault?.Entries ?? new List<PasswordEntryModel>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool match = Contains(entry.Name, query)
                        || Contains(entry.Username, query)
                        || Contains(entry.Notes, query)
                        || (entry.Uris != null && entry.Uris.Any(uri => Contains(uri, query)));
                    if (!match)
                        continue;

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.Password,
                        Title = entry.Name,
                        Detail = entry.Username ?? string.Empty,
                        TabIndex = 16,
                        Filter = query,
                    });
                    if (result.Count >= MaxPasswords)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private List<GlobalSearchHit> SearchAiHistory(string query, CancellationToken cancellationToken)
        {
            var result = new List<GlobalSearchHit>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                AbroAiStoreModel store = _abroAiStoreService?.LoadOrDefault();
                if (store?.Conversations == null || store.Conversations.Count == 0)
                    return result;

                foreach (AbroAiConversationModel conversation in store.Conversations.OrderByDescending(c => c.ModifiedAt))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool titleMatch = Contains(conversation.Title, query);
                    AbroAiMessageModel matchedMessage = conversation.Messages?
                        .FirstOrDefault(msg => Contains(msg.Content, query));

                    if (!titleMatch && matchedMessage == null)
                        continue;

                    string title = !string.IsNullOrWhiteSpace(conversation.Title)
                        ? conversation.Title
                        : FirstLine(matchedMessage?.Content ?? conversation.Messages?.FirstOrDefault()?.Content);
                    if (string.IsNullOrWhiteSpace(title))
                        title = "AI chat";

                    string snippetSource = matchedMessage?.Content ?? conversation.Messages?.LastOrDefault()?.Content;
                    string snippet = Snippet(snippetSource, query, 120);
                    string dateStr = conversation.ModifiedAt != default
                        ? conversation.ModifiedAt.ToLocalTime().ToString("g")
                        : string.Empty;
                    string detail = !string.IsNullOrEmpty(snippet) && !string.IsNullOrEmpty(dateStr)
                        ? snippet + " · " + dateStr
                        : (!string.IsNullOrEmpty(snippet) ? snippet : dateStr);

                    result.Add(new GlobalSearchHit
                    {
                        Kind = GlobalSearchKind.AiHistory,
                        Title = title,
                        Detail = detail,
                        TabIndex = 19,
                        Filter = query,
                    });

                    if (result.Count >= MaxAiHistory)
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            return result;
        }

        private static bool Contains(string text, string query)
        {
            return !string.IsNullOrEmpty(text)
                && text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            string line = text.Split('\n')[0].Trim();
            return line.Length > 90 ? line.Substring(0, 90).TrimEnd() : line;
        }

        private static string Snippet(string text, string query, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            string flat = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
            int index = flat.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index > 40)
                flat = "…" + flat.Substring(index - 20);

            return flat.Length > maxLength ? flat.Substring(0, maxLength).TrimEnd() + "…" : flat;
        }

        private readonly struct SourceDescriptor
        {
            public SourceDescriptor(GlobalSearchKind kind, string titleKey, string emoji, int tabIndex)
            {
                Kind = kind;
                TitleKey = titleKey;
                Emoji = emoji;
                TabIndex = tabIndex;
            }

            public GlobalSearchKind Kind { get; }
            public string TitleKey { get; }
            public string Emoji { get; }
            public int TabIndex { get; }
        }
    }

    /// <summary>Source of a global search hit.</summary>
    public enum GlobalSearchKind
    {
        /// <summary>A note.</summary>
        Note,

        /// <summary>A clipboard item.</summary>
        Clip,

        /// <summary>A bookmark.</summary>
        Bookmark,

        /// <summary>A contact.</summary>
        Contact,

        /// <summary>A calendar event.</summary>
        Calendar,

        /// <summary>An SMS conversation.</summary>
        Sms,

        /// <summary>A call log entry.</summary>
        CallHistory,

        /// <summary>A mail message.</summary>
        Mail,

        /// <summary>A Telegram chat.</summary>
        Telegram,

        /// <summary>An RSS article.</summary>
        Rss,

        /// <summary>A password vault entry.</summary>
        Password,

        /// <summary>An Abro AI conversation.</summary>
        AiHistory,
    }

    /// <summary>Represents a source filter chip shown in Global Search.</summary>
    public sealed class GlobalSearchSourceChip
    {
        /// <summary>Gets or sets the source kind.</summary>
        public GlobalSearchKind Kind { get; set; }

        /// <summary>Gets or sets the localization key for the source label.</summary>
        public string TitleKey { get; set; }

        /// <summary>Gets or sets the emoji icon for the source.</summary>
        public string Emoji { get; set; }

        /// <summary>Gets or sets the associated tab index.</summary>
        public int TabIndex { get; set; }

        /// <summary>Gets or sets the number of hits from this source in the last search.</summary>
        public int HitCount { get; set; }

        /// <summary>Gets or sets a value indicating whether this filter chip is selected.</summary>
        public bool IsSelected { get; set; }
    }

    /// <summary>A single global search result.</summary>
    public class GlobalSearchHit
    {
        /// <summary>Gets or sets the source of the hit.</summary>
        public GlobalSearchKind Kind { get; set; }

        /// <summary>Gets or sets the title shown in the list.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets the detail line shown under the title.</summary>
        public string Detail { get; set; }

        /// <summary>Gets or sets the direct route for notes, or null.</summary>
        public string Route { get; set; }

        /// <summary>Gets or sets the tab which shows the hit.</summary>
        public int TabIndex { get; set; }

        /// <summary>Gets or sets the filter text applied when the tab is opened.</summary>
        public string Filter { get; set; }
    }

    /// <summary>A group of hits belonging to the same source.</summary>
    public class GlobalSearchGroup
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="GlobalSearchGroup"/> class.
        /// </summary>
        public GlobalSearchGroup(GlobalSearchKind kind, string titleKey, int tabIndex, List<GlobalSearchHit> hits)
        {
            Kind = kind;
            TitleKey = titleKey;
            TabIndex = tabIndex;
            Hits = hits;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GlobalSearchGroup"/> class.
        /// </summary>
        public GlobalSearchGroup(string titleKey, int tabIndex, List<GlobalSearchHit> hits)
            : this(hits != null && hits.Count > 0 ? hits[0].Kind : GlobalSearchKind.Note, titleKey, tabIndex, hits)
        {
        }

        /// <summary>Gets the source kind of the group.</summary>
        public GlobalSearchKind Kind { get; }

        /// <summary>Gets the localization key of the group title.</summary>
        public string TitleKey { get; }

        /// <summary>Gets the tab which shows all hits of the group.</summary>
        public int TabIndex { get; }

        /// <summary>Gets the hits of the group.</summary>
        public List<GlobalSearchHit> Hits { get; }
    }

    /// <summary>Quick action identifier in the Command Palette.</summary>
    public enum CommandPaletteActionId
    {
        NewNote,
        NewChecklist,
        DailyJournal,
        OpenAgenda,
        ScanQr,
        ToggleLanBridge,
        BackupNow,
        TabVisibility,
        TextTools,
        Settings,
    }

    /// <summary>A quick action entry in the Command Palette.</summary>
    public sealed class CommandPaletteAction
    {
        /// <summary>Gets or sets the action identifier.</summary>
        public CommandPaletteActionId Id { get; set; }

        /// <summary>Gets or sets the emoji icon.</summary>
        public string Emoji { get; set; }

        /// <summary>Gets or sets the display title.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets the short description.</summary>
        public string Detail { get; set; }

        /// <summary>Gets or sets extra search keywords.</summary>
        public string Keywords { get; set; }
    }

    /// <summary>A main-view tab jump target in the Command Palette.</summary>
    public sealed class CommandPaletteTab
    {
        /// <summary>Gets or sets the stable tab index.</summary>
        public int TabIndex { get; set; }

        /// <summary>Gets or sets the tab emoji.</summary>
        public string Emoji { get; set; }

        /// <summary>Gets or sets the localized tab title.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets a value indicating whether the tab is hidden from the top bar.</summary>
        public bool IsHidden { get; set; }
    }
}
