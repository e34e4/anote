// Copyright © 2018 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Crypto;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Stories;
using SilentNotes.Stories.SynchronizationStory;
using SilentNotes.Workers;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// View model to present the main page with the overview of the notes.
    /// </summary>
    public class NoteRepositoryViewModel : ViewModelBase
    {
        private readonly INavigationService _navigationService;
        private readonly ISynchronizationService _synchronizationService;
        private readonly IRepositoryStorageService _repositoryService;
        private readonly IFeedbackService _feedbackService;
        private readonly IThemeService _themeService;
        private readonly ISettingsService _settingsService;
        private readonly IEnvironmentService _environmentService;
        private readonly ISafeKeyService _keyService;
        private readonly IMessengerService _messengerService;
        private readonly IFolderPickerService _folderPickerService;
        private readonly IFilePickerService _filePickerService;
        private readonly SearchableHtmlConverter _searchableTextConverter;
        private readonly ICryptor _noteCryptor;
        private readonly List<string> _filterTags;
        private NoteRepositoryModel _model;
        private NoteViewModelReadOnly _selectedOrderNote;
        private ITreeItemViewModel _selectedTagNode;
        private bool _isApplyingFilter;

        /// <summary>
        /// Initializes a new instance of the <see cref="NoteRepositoryViewModel"/> class.
        /// </summary>
        public NoteRepositoryViewModel(
            NoteRepositoryModel model,
            ILanguageService languageService,
            INavigationService navigationService,
            IFeedbackService feedbackService,
            IThemeService themeService,
            ISettingsService settingsService,
            IEnvironmentService environmentService,
            IFolderPickerService folderPickerService,
            IFilePickerService filePickerService,
            ISynchronizationService synchronizationService,
            ICryptoRandomSource randomSource,
            IRepositoryStorageService repositoryService,
            ISafeKeyService safeKeyService,
            IMessengerService messengerService)
        {
            Language = languageService;
            _navigationService = navigationService;
            _feedbackService = feedbackService;
            _themeService = themeService;
            _settingsService = settingsService;
            _environmentService = environmentService;
            _folderPickerService = folderPickerService;
            _filePickerService = filePickerService;
            _repositoryService = repositoryService;
            _synchronizationService = synchronizationService;
            _keyService = safeKeyService;
            _messengerService = messengerService;
            _noteCryptor = new Cryptor(NoteModel.CryptorPackageName, randomSource);
            _searchableTextConverter = new SearchableHtmlConverter();
            _filterTags = new List<string>();
            AllNotes = new List<NoteViewModelReadOnly>();
            FilteredNotes = new ObservableCollection<NoteViewModelReadOnly>();
            TagsRootNode = new TagTreeItemViewModel(null, null, AllNotes);

            Model = model;
            Modifications = new ModificationDetector(() => Model?.GetModificationFingerprint());

            // Initialize commands and events
            NewNoteCommand = new RelayCommand(NewNote);
            NewChecklistCommand = new RelayCommand(NewChecklist);
            NewNoteFromTemplateCommand = new RelayCommand<string>(NewNoteFromTemplate);
            DeleteNoteCommand = new RelayCommand<object>(DeleteNote);
            ClearFilterCommand = new RelayCommand(ClearFilter);
            SynchronizeCommand = new RelayCommand(Synchronize);
            CloseSafeCommand = new RelayCommand(CloseSafe);
            SelectTagNodeCommand = new AsyncRelayCommand<ITreeItemViewModel>(SelectTagNode);
            ClearTagFilterCommand = new RelayCommand(ClearTagFilter);
            CreateBackupCommand = new AsyncRelayCommand(CreateBackup);
            RestoreBackupCommand = new AsyncRelayCommand(RestoreBackup);

            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            IsDrawerOpen = settings.StartWithTagsOpen;
            SettingsModifications = new ModificationDetector(GetSettingsModificationFingerprint);
        }

        /// <summary>
        /// Gets a modification detector for the note repository.
        /// </summary>
        internal ModificationDetector Modifications { get; }

        /// <summary>
        /// Gets a modification detector for the settings.
        /// </summary>
        private ModificationDetector SettingsModifications { get; }

        private long? GetSettingsModificationFingerprint()
        {
            long result = IsDrawerOpen.GetHashCode();
            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            foreach (string filterTag in settings.FilterTags)
                result = ModificationDetector.CombineWithStringHash(filterTag, result);
            result = ModificationDetector.CombineHashCodes(new long[]
            {
                result,
                (int)settings.NotesViewMode,
                settings.NotesFilterPriority,
                settings.NotesFilterOverdueOnly.GetHashCode(),
            });
            result = ModificationDetector.CombineWithStringHash(settings.NotesFilterStatus, result);
            return result;
        }

        /// <summary>
        /// Adds all root nodes to the tag tree.
        /// </summary>
        /// <returns>Task for async call.</returns>
        public async Task InitializeTagTree()
        {
            TagsRootNode.ResetChildren();
            await TagsRootNode.LazyLoadChildren();

            // Add special tags
            TagsRootNode.Children.Add(new NoTagTreeItemViewModel("‹" + Language["filter_only_without_tags"] + "›"));

            // Reapply remembered tags, but never restore internal __anote_*__ filters that hide notes.
            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            SanitizeNoteListFilters(settings);
            ITreeItemViewModel parent = TagsRootNode;
            ITreeItemViewModel child = null;
            List<string> rememberTags = NoteSystemTags.WithoutSystemTags(settings.FilterTags);
            foreach (string filterTag in rememberTags)
            {
                child = parent.Children.FirstOrDefault(item => item.Title == filterTag);
                if (child == null)
                    break;

                await child.Expand();
                parent = child;
            }
            if (child != null)
                SelectedTagNode = child;
            else
                SelectedTagNode = null;

            ApplyFilter();
        }

        /// <summary>
        /// Clears accidental filters that hide ordinary notes (system tags, invalid metadata).
        /// </summary>
        private void SanitizeNoteListFilters(SettingsModel settings)
        {
            if (settings == null)
                return;

            bool changed = false;
            if (settings.FilterTags != null && settings.FilterTags.Any(NoteSystemTags.IsSystemTag))
            {
                settings.FilterTags = NoteSystemTags.WithoutSystemTags(settings.FilterTags);
                changed = true;
            }

            if (!NoteMetadata.IsValidPriority(settings.NotesFilterPriority)
                && settings.NotesFilterPriority != NoteMetadata.FilterPriorityAny)
            {
                settings.NotesFilterPriority = NoteMetadata.FilterPriorityAny;
                changed = true;
            }

            string status = NoteMetadata.NormalizeStatus(settings.NotesFilterStatus);
            // MudSelect sentinel "__any__" must never be persisted or used as a real status filter.
            if (string.Equals(status, NoteMetadata.FilterStatusAny, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(status) && !NoteMetadata.IsValidStatus(status)))
            {
                if (!string.IsNullOrEmpty(settings.NotesFilterStatus))
                {
                    settings.NotesFilterStatus = string.Empty;
                    changed = true;
                }
            }
            else if (!string.Equals(settings.NotesFilterStatus ?? string.Empty, status, StringComparison.Ordinal))
            {
                settings.NotesFilterStatus = status;
                changed = true;
            }

            if (changed)
                _settingsService?.TrySaveSettingsToLocalDevice(settings);
        }

        private ILanguageService Language { get; }

        /// <inheritdoc/>
        public void OnStoringUnsavedData()
        {
            // If there was an error reading the existing repository, we do not overwrite it, to
            // prevent further damage.
            if (Model == null)
                return;

            if (Modifications.IsModified())
            {
                _repositoryService.TrySaveRepository(Model);
                Modifications.MemorizeCurrentState();
            }

            if (SettingsModifications.IsModified())
            {
                SettingsModel settings = _settingsService.LoadSettingsOrDefault();
                settings.StartWithTagsOpen = IsDrawerOpen;
                settings.NotesViewMode = ViewMode;
                settings.NotesFilterStatus = MetadataFilterStatus ?? string.Empty;
                settings.NotesFilterPriority = MetadataFilterPriority;
                settings.NotesFilterOverdueOnly = MetadataFilterOverdueOnly;
                _settingsService.TrySaveSettingsToLocalDevice(settings);
                SettingsModifications.MemorizeCurrentState();
            }
        }

        public int NoteMinHeight
        {
            get
            {
                // The minimum must not be bigger than the maximum.
                return Math.Min(SettingsViewModel.ReferenceNoteMinSize, NoteMaxHeight);
            }
        }

        public int NoteMaxHeight
        {
            get
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                SliderStepConverter noteMaxHeightConverter = new SliderStepConverter(SettingsViewModel.ReferenceNoteMaxSize, 20.0);
                return noteMaxHeightConverter.ModelFactorToValueAsInt(settings.NoteMaxHeightScale);
            }
        }

        /// <summary>
        /// Gets or sets a list of viewmodels for all notes of the repository.
        /// </summary>
        private List<NoteViewModelReadOnly> AllNotes { get; set; }

        /// <summary>
        /// Gets a bindable list of the visible notes, which are not filtered out.
        /// </summary>
        public ObservableCollection<NoteViewModelReadOnly> FilteredNotes { get; private set; }

        /// <summary>
        /// Gets the root node of the tag tree, its <see cref="ITreeItemViewModel.Children"/>
        /// list can be used for data binding.
        /// </summary>
        public TagTreeItemViewModel TagsRootNode { get; }

        /// <summary>
        /// This command can be used when the user clicks a node in the tag filter tree.
        /// </summary>
        public ICommand SelectTagNodeCommand { get; }

        private async Task SelectTagNode(ITreeItemViewModel treeItem)
        {
            if (treeItem == SelectedTagNode)
                SelectedTagNode = null; // Unselect node
            else
                SelectedTagNode = treeItem; // Select node

            if (SelectedTagNode != null)
                await SelectedTagNode.Expand();

            ApplyFilter();
        }

        /// <summary>
        /// Gets the command to create and save a backup.
        /// </summary>
        public ICommand CreateBackupCommand { get; }

        private async Task CreateBackup()
        {
            await BackupUtils.CreateBackup(_folderPickerService, _repositoryService);
        }

        /// <summary>
        /// Gets a command to restore a saved backup.
        /// </summary>
        public ICommand RestoreBackupCommand { get; }

        private async Task RestoreBackup()
        {
            MessageBoxResult result = await _feedbackService.ShowMessageAsync(Language["backup_restore_confirmation"], "⚠️ " + Language["backup_restore"], MessageBoxButtons.ContinueCancel, true);
            if (result == MessageBoxResult.Continue)
            {
                bool success = await BackupUtils.TryRestoreBackup(_filePickerService, _repositoryService);
                if (success)
                    _navigationService.NavigateReload();
                else
                    await _feedbackService.ShowMessageAsync(Language["backup_restore_error"], Language["backup_restore"], MessageBoxButtons.Ok, false);
            }
        }

        /// <summary>
        /// Gets the command which handles the moving of a note to the recyclebin.
        /// </summary>
        public ICommand ClearTagFilterCommand { get; }

        private void ClearTagFilter()
        {
            SelectedTagNode = null;
            ClearMetadataFilters();
            ApplyFilter();
        }

        /// <summary>
        /// Gets or sets the currently selected tag node and marks its anchestors as IsSelected.
        /// </summary>
        public ITreeItemViewModel SelectedTagNode
        {
            get { return _selectedTagNode; }

            set
            {
                // Mark all child items as deselected
                _selectedTagNode = value;
                foreach (var node in TagsRootNode.EnumerateSiblingsRecursive(true))
                    node.IsSelected = false;

                // Mark all parent items as selected
                if (_selectedTagNode != null)
                {
                    foreach (var node in _selectedTagNode.EnumerateAnchestorsRecursive(true))
                        node.IsSelected = true;
                }

                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                settings.FilterTags = GetFilterTags();
            }
        }

        /// <summary>
        /// Gets a list of selected tags, starting from the root node and ending at the selected node.
        /// </summary>
        /// <returns>List of tags.</returns>
        public List<string> GetFilterTags()
        {
            _filterTags.Clear();
            if (SelectedTagNode != null)
            {
                _filterTags.AddRange(SelectedTagNode.EnumerateAnchestorsRecursive(true)
                    .Select(node => node.Title)
                    .Where(tag => !string.IsNullOrEmpty(tag))
                    .Reverse());
            }
            return _filterTags;
        }

        /// <summary>
        /// Gets or sets the search filter.
        /// A two-way-binding can end up in an endless loop, when typing very fast.
        /// </summary>
        public string Filter
        {
            get { return _settingsService?.LoadSettingsOrDefault().Filter; }

            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (SetProperty(settings.Filter, value, (string v) => settings.Filter = v))
                {
                    OnPropertyChanged(nameof(Filter));
                    OnPropertyChanged(nameof(IsFiltered));
                    ApplyFilter();
                    OnPropertyChanged("Notes");
                }
            }
        }

        public bool IsFiltered
        {
            get { return !string.IsNullOrEmpty(Filter); }
        }

        /// <summary>
        /// Gets or sets the notes tab layout mode.
        /// </summary>
        public NotesRepositoryViewMode ViewMode
        {
            get
            {
                return _settingsService != null
                    ? _settingsService.LoadSettingsOrDefault().NotesViewMode
                    : NotesRepositoryViewMode.List;
            }

            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings == null)
                    return;
                if (SetProperty(settings.NotesViewMode, value, v => settings.NotesViewMode = v))
                {
                    OnPropertyChanged(nameof(ViewMode));
                }
            }
        }

        /// <summary>
        /// Gets or sets the metadata status filter (empty = all).
        /// </summary>
        public string MetadataFilterStatus
        {
            get { return _settingsService?.LoadSettingsOrDefault().NotesFilterStatus ?? string.Empty; }

            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings == null)
                    return;
                string normalized = NoteMetadata.NormalizeStatus(value);
                if (string.Equals(normalized, NoteMetadata.FilterStatusAny, StringComparison.OrdinalIgnoreCase))
                    normalized = string.Empty;
                if (SetProperty(settings.NotesFilterStatus ?? string.Empty, normalized, v => settings.NotesFilterStatus = v))
                {
                    OnPropertyChanged(nameof(MetadataFilterStatus));
                    OnPropertyChanged(nameof(MetadataFilterStatusSelect));
                    OnPropertyChanged(nameof(IsFilteredByMetadata));
                    ApplyFilter();
                }
            }
        }

        /// <summary>
        /// MudSelect-friendly status filter (never empty — uses <see cref="NoteMetadata.FilterStatusAny"/>).
        /// </summary>
        public string MetadataFilterStatusSelect
        {
            get
            {
                string status = MetadataFilterStatus;
                return string.IsNullOrEmpty(status) ? NoteMetadata.FilterStatusAny : status;
            }

            set
            {
                MetadataFilterStatus = string.Equals(value, NoteMetadata.FilterStatusAny, StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : value;
            }
        }

        /// <summary>
        /// Gets or sets the metadata priority filter (<see cref="NoteMetadata.FilterPriorityAny"/> = all).
        /// </summary>
        public int MetadataFilterPriority
        {
            get
            {
                return _settingsService != null
                    ? _settingsService.LoadSettingsOrDefault().NotesFilterPriority
                    : NoteMetadata.FilterPriorityAny;
            }

            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings == null)
                    return;
                if (SetProperty(settings.NotesFilterPriority, value, v => settings.NotesFilterPriority = v))
                {
                    OnPropertyChanged(nameof(MetadataFilterPriority));
                    OnPropertyChanged(nameof(IsFilteredByMetadata));
                    ApplyFilter();
                }
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether only overdue notes are shown.
        /// </summary>
        public bool MetadataFilterOverdueOnly
        {
            get
            {
                return _settingsService != null
                    && _settingsService.LoadSettingsOrDefault().NotesFilterOverdueOnly;
            }

            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings == null)
                    return;
                if (SetProperty(settings.NotesFilterOverdueOnly, value, v => settings.NotesFilterOverdueOnly = v))
                {
                    OnPropertyChanged(nameof(MetadataFilterOverdueOnly));
                    OnPropertyChanged(nameof(IsFilteredByMetadata));
                    ApplyFilter();
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether metadata filters are active.
        /// </summary>
        public bool IsFilteredByMetadata
        {
            get
            {
                return !string.IsNullOrEmpty(MetadataFilterStatus)
                    || MetadataFilterPriority != NoteMetadata.FilterPriorityAny
                    || MetadataFilterOverdueOnly;
            }
        }

        /// <summary>
        /// Clears status, priority, and overdue metadata filters.
        /// </summary>
        public void ClearMetadataFilters()
        {
            MetadataFilterStatus = string.Empty;
            MetadataFilterPriority = NoteMetadata.FilterPriorityAny;
            MetadataFilterOverdueOnly = false;
            OnPropertyChanged(nameof(MetadataFilterStatusSelect));
        }

        /// <summary>
        /// Sets a note's status from the board view and persists the repository.
        /// </summary>
        public void SetNoteStatus(Guid noteId, string status)
        {
            NoteViewModelReadOnly note = AllNotes.Find(item => item.Id == noteId);
            if (note == null)
                return;
            string normalized = NoteMetadata.NormalizeStatus(status);
            if (!NoteMetadata.IsValidStatus(normalized))
                normalized = string.Empty;
            note.Model.Status = normalized;
            note.Model.RefreshMetaModifiedAt();
            ApplyFilter();
            _repositoryService.TrySaveRepository(Model);
        }

        private void ApplyFilter()
        {
            if (_isApplyingFilter)
                return;

            _isApplyingFilter = true;
            try
            {
                ApplyFilterCore();

                // Safety net: if ordinary notes exist but the current filter only leaves system-hub
                // notes (e.g. the home-screen "widget" note), drop the filter so the overview is usable.
                if (ShouldResetFilterToRevealOrdinaryNotes())
                {
                    ResetAllNoteListFiltersQuietly();
                    ApplyFilterCore();
                }
            }
            finally
            {
                _isApplyingFilter = false;
            }
        }

        private void ApplyFilterCore()
        {
            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            string normalizedFilter = SearchableHtmlConverter.NormalizeWhitespaces(settings.Filter);
            var options = (SelectedTagNode is NoTagTreeItemViewModel)
                ? NoteFilter.FilterOptions.NotesWithoutTags
                : NoteFilter.FilterOptions.FilterByTagList;
            NoteFilter noteFilter = new NoteFilter(
                normalizedFilter,
                NoteSystemTags.WithoutSystemTags(GetFilterTags()),
                options,
                MetadataFilterStatus,
                MetadataFilterPriority,
                MetadataFilterOverdueOnly);

            FilteredNotes.Clear();
            foreach (NoteViewModelReadOnly noteViewModel in AllNotes)
            {
                bool hideNote =
                    noteViewModel.InRecyclingBin ||
                    (settings.HideClosedSafeNotes && noteViewModel.IsLocked) ||
                    !noteFilter.MatchTags(noteViewModel.Tags) ||
                    !noteFilter.MatchMetadata(noteViewModel.Model) ||
                    !noteFilter.ContainsPattern(noteViewModel.SearchableContent);

                if (!hideNote)
                    FilteredNotes.Add(noteViewModel);
            }
        }

        private bool ShouldResetFilterToRevealOrdinaryNotes()
        {
            bool hasOrdinary = AllNotes.Any(note =>
                !note.InRecyclingBin && NoteSystemTags.IsOrdinaryNote(note.Tags));
            if (!hasOrdinary)
                return false;

            bool filteredHasOrdinary = FilteredNotes.Any(note =>
                NoteSystemTags.IsOrdinaryNote(note.Tags));
            return !filteredHasOrdinary;
        }

        /// <summary>
        /// Clears tag / search / metadata filters without re-entering <see cref="ApplyFilter"/>.
        /// </summary>
        private void ResetAllNoteListFiltersQuietly()
        {
            SelectedTagNode = null;

            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            if (settings == null)
                return;

            settings.Filter = null;
            settings.FilterTags = new List<string>();
            settings.NotesFilterStatus = string.Empty;
            settings.NotesFilterPriority = NoteMetadata.FilterPriorityAny;
            settings.NotesFilterOverdueOnly = false;
            _settingsService.TrySaveSettingsToLocalDevice(settings);

            OnPropertyChanged(nameof(Filter));
            OnPropertyChanged(nameof(IsFiltered));
            OnPropertyChanged(nameof(MetadataFilterStatus));
            OnPropertyChanged(nameof(MetadataFilterStatusSelect));
            OnPropertyChanged(nameof(MetadataFilterPriority));
            OnPropertyChanged(nameof(MetadataFilterOverdueOnly));
            OnPropertyChanged(nameof(IsFilteredByTag));
            OnPropertyChanged(nameof(IsFilteredByMetadata));
            OnPropertyChanged("ClearFilter");
        }

        /// <summary>
        /// Gets the command which clears the search filter.
        /// </summary>
        public ICommand ClearFilterCommand { get; private set; }

        private void ClearFilter()
        {
            Filter = null;
            OnPropertyChanged("ClearFilter");
        }

        /// <summary>
        /// Gets the command which handles the creation of a new note.
        /// </summary>
        public ICommand NewNoteCommand { get; private set; }

        private void NewNote()
        {
            NewNote(NoteType.Text);
        }

        private void NewNote(NoteType noteType)
        {
            ClearFilter();

            // Create new note and update model list
            NoteModel noteModel = new NoteModel();
            noteModel.NoteType = noteType;
            noteModel.BackgroundColorHex = _settingsService.LoadSettingsOrDefault().DefaultNoteColorHex;

            // Update view model list
            var noteViewModel = new NoteViewModelReadOnly(
                noteModel,
                _searchableTextConverter,
                _themeService,
                _settingsService,
                _keyService,
                _noteCryptor,
                _model.Safes);
            NoteInsertionMode insertionMode = _settingsService.LoadSettingsOrDefault().DefaultNoteInsertion;
            int insertionIndex = _model.Notes.IndexToInsertNewNote(insertionMode);
            _model.Notes.Insert(insertionIndex, noteModel);
            AllNotes.Insert(insertionIndex, noteViewModel);
            _navigationService.NavigateTo(noteViewModel.Route);
        }

        /// <summary>
        /// Gets the command which handles the creation of a new checklist note.
        /// </summary>
        public ICommand NewChecklistCommand { get; private set; }

        private void NewChecklist()
        {
            NewNote(NoteType.Checklist);
        }

        /// <summary>
        /// Gets the command which creates a new note pre-populated from a template id.
        /// </summary>
        public ICommand NewNoteFromTemplateCommand { get; private set; }

        /// <summary>Returns the built-in templates followed by the user's custom templates.</summary>
        public IReadOnlyList<NoteTemplateDefinition> GetNoteTemplates()
        {
            return NoteTemplateCatalog.GetAll(_settingsService.LoadSettingsOrDefault()?.CustomNoteTemplates);
        }

        private void NewNoteFromTemplate(string templateId)
        {
            ClearFilter();

            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            NoteModel noteModel = new NoteModel();
            noteModel.BackgroundColorHex = settings.DefaultNoteColorHex;
            if (!NoteTemplateCatalog.ApplyToNewNote(noteModel, templateId, DateTime.Now, settings.CustomNoteTemplates))
                noteModel.NoteType = NoteType.Text;

            var noteViewModel = new NoteViewModelReadOnly(
                noteModel,
                _searchableTextConverter,
                _themeService,
                _settingsService,
                _keyService,
                _noteCryptor,
                _model.Safes);
            NoteInsertionMode insertionMode = _settingsService.LoadSettingsOrDefault().DefaultNoteInsertion;
            int insertionIndex = _model.Notes.IndexToInsertNewNote(insertionMode);
            _model.Notes.Insert(insertionIndex, noteModel);
            AllNotes.Insert(insertionIndex, noteViewModel);
            _navigationService.NavigateTo(noteViewModel.Route);
        }

        /// <summary>
        /// Gets the command which handles the moving of a note to the recyclebin.
        /// </summary>
        public ICommand DeleteNoteCommand { get; private set; }

        private async void DeleteNote(object value)
        {
            Guid noteId = (value is Guid) ? (Guid)value : new Guid(value.ToString());
            NoteViewModelReadOnly selectedNote = AllNotes.Find(item => item.Id == noteId);
            if (selectedNote == null)
                return;

            // Mark note as deleted
            selectedNote.InRecyclingBin = true;

            // Remove note from filtered list
            int selectedIndex = FilteredNotes.IndexOf(selectedNote);
            FilteredNotes.RemoveAt(selectedIndex);
            await InitializeTagTree();

            _feedbackService.ShowToast(Language.LoadText("feedback_note_to_recycle"), FeedbackSeverity.Info);
        }

        /// <summary>
        /// Gets a value indicating whether the notes are filtered by a tag or not.
        /// </summary>
        public bool IsFilteredByTag
        {
            get { return (SelectedTagNode != null); }
        }

        /// <summary>
        /// Gets or sets a value indicating whether the side drawer displaying the tags is open or not.
        /// </summary>
        public bool IsDrawerOpen { get; set; }

        /// <summary>
        /// Gets the command which handles the synchronization with the web server.
        /// </summary>
        public ICommand SynchronizeCommand { get; private set; }

        private async void Synchronize()
        {
            OnStoringUnsavedData();
            await _synchronizationService.SynchronizeManually(Ioc.Instance);
        }

        /// <summary>
        /// Gets the command which closes encrypted notes.
        /// </summary>
        public ICommand CloseSafeCommand { get; private set; }

        private void CloseSafe()
        {
            _keyService.CloseAllSafes();

            // A NavigationReload() won't call for storing of unsaved data, but it is the only way
            // to refresh the page without recreating the scoped services, see NavigationService.ForceLoadNever
            OnStoringUnsavedData();
            _navigationService.NavigateReload();
        }

        /// <summary>
        /// Gets a value indicating whether as leat one safe exists.
        /// </summary>
        public bool SafeExists
        {
            get { return Model.Safes.Count > 0; }
        }

        /// <summary>
        /// Gets a value indicating whether at least one safe is open.
        /// </summary>
        public bool IsAnySafeOpen
        {
            get { return Model.Safes.Any(safe => _keyService.IsSafeOpen(safe.Id)); }
        }

        public void AddNoteToSafe(Guid noteId)
        {
            NoteViewModelReadOnly note = AllNotes.Find(item => item.Id == noteId);
            SafeModel oldestOpenSafe = Model.Safes.FindOldestOpenSafe(_keyService);
            if ((note != null) && (oldestOpenSafe != null))
            {
                note.Model.SafeId = oldestOpenSafe.Id;
                // Snapshots keep unlocked HTML. Delete them as soon as the note enters a safe,
                // before locking, so a failure while encrypting the note cannot leave them behind.
                TryClearSnapshots(note.Id);
                note.Model.HtmlContent = note.Lock(note.UnlockedHtmlContent);
                note.Model.RefreshModifiedAt();
            }
        }

        public void RemoveNoteFromSafe(Guid noteId)
        {
            NoteViewModelReadOnly note = AllNotes.Find(item => item.Id == noteId);
            if (note != null)
            {
                note.Model.SafeId = null;
                note.Model.HtmlContent = note.UnlockedHtmlContent;
                note.Model.RefreshModifiedAt();
            }
        }

        /// <summary>
        /// Gets or sets the wrapped model.
        /// </summary>
        internal NoteRepositoryModel Model
        {
            get { return _model; }

            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                FilteredNotes.Clear();
                AllNotes.Clear();
                _model = value;

                // Wrap models in view models
                List<string> allTags = _model.CollectActiveTags();
                foreach (NoteModel note in _model.Notes)
                {
                    // Covers notes already in a safe, including ones that became protected through sync.
                    if (note.SafeId != null)
                        TryClearSnapshots(note.Id);

                    var noteViewModel = new NoteViewModelReadOnly(
                        note,
                        _searchableTextConverter,
                        _themeService,
                        _settingsService,
                        _keyService,
                        _noteCryptor,
                        _model.Safes);
                    AllNotes.Add(noteViewModel);

                    bool hideNote =
                        noteViewModel.InRecyclingBin ||
                        (settings.HideClosedSafeNotes && noteViewModel.IsLocked);

                    if (!hideNote)
                        FilteredNotes.Add(noteViewModel);
                }
            }
        }

        /// <summary>
        /// Handles the user selection of the ordering note.
        /// </summary>
        /// <param name="note">The note which was selected ba the user.</param>
        public void SelectOrderNote(NoteViewModelReadOnly note)
        {
            if (note == SelectedOrderNote)
                SelectedOrderNote = null; // clicking twice removes selection
            else
                SelectedOrderNote = note;
        }

        /// <summary>
        /// Gets the user selected note for ordering, or null when no note is selected.
        /// </summary>
        public NoteViewModelReadOnly SelectedOrderNote 
        {
            get { return _selectedOrderNote; }
            
            private set
            {
                if (SetProperty(ref _selectedOrderNote, value))
                    OnPropertyChanging(nameof(OrderToolbarVisible));
            }
        }

        /// <summary>
        /// Gets a value indicating whether the ordering toolbar shoulc be visible or not.
        /// </summary>
        public bool OrderToolbarVisible
        {
            get { return SelectedOrderNote != null; }
        }

        public void MoveSelectedOrderNote(bool upwards, bool singleStep)
        {
            if (SelectedOrderNote == null)
                return;

            var notePositions = NoteMover.GetNotePositions(AllNotes, FilteredNotes, SelectedOrderNote, upwards, singleStep);
            if (notePositions == null)
                return;

            // Move the notes in all lists of model and viewmodel
            NoteMover.ListMove(_model.Notes, notePositions.OldAllNotesPos, notePositions.NewAllNotesPos);
            NoteMover.ListMove(AllNotes, notePositions.OldAllNotesPos, notePositions.NewAllNotesPos);
            FilteredNotes.Move(notePositions.OldFilteredNotesPos, notePositions.NewFilteredNotesPos);

            NoteMover.AdjustPinStatusAfterMoving(AllNotes, notePositions.NewAllNotesPos);
            _model.RefreshOrderModifiedAt();
            _messengerService.Send(new BringNoteIntoViewMessage(SelectedOrderNote.Id, true));
        }

        private static void TryClearSnapshots(Guid noteId)
        {
            try
            {
                Ioc.Instance.GetService<INoteSnapshotService>()?.ClearSnapshots(noteId);
            }
            catch (Exception)
            {
            }
        }
    }
}