// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Models;
using SilentNotes.Services;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// View model of the backup page. It creates a local backup, optionally sealed with a password,
    /// restores or merges one back, and stores the schedule that keeps the last N backups.
    /// </summary>
    public class BackupViewModel : ViewModelBase
    {
        private readonly IManualBackupService _backupService;
        private readonly ISettingsService _settingsService;
        private readonly IFeedbackService _feedbackService;
        private readonly ILanguageService _languageService;
        private readonly IFilePickerService _filePickerService;
        private readonly IManualBackupScheduleService _scheduleService;
        private string _folder;
        private bool _encrypt;
        private string _password = string.Empty;
        private bool _scheduleEnabled;
        private int _intervalHours = 24;
        private int _retentionCount;
        private string _restoreSource = string.Empty;
        private string _restorePassword = string.Empty;
        private string _restoreMode = "merge";
        private bool _isBusy;
        private string _statusText = string.Empty;
        private string _lastRunText = string.Empty;
        private byte[] _pickedArchiveContent;
        private string _pickedArchiveName;

        /// <summary>
        /// Initializes a new instance of the <see cref="BackupViewModel"/> class.
        /// </summary>
        public BackupViewModel(
            IManualBackupService backupService,
            ISettingsService settingsService,
            IFeedbackService feedbackService,
            ILanguageService languageService,
            IFilePickerService filePickerService = null,
            IManualBackupScheduleService scheduleService = null)
        {
            _backupService = backupService;
            _settingsService = settingsService;
            _feedbackService = feedbackService;
            _languageService = languageService;
            _filePickerService = filePickerService;
            _scheduleService = scheduleService;

            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            _folder = string.IsNullOrWhiteSpace(settings.ManualBackupFolder)
                ? _backupService.DefaultFolder
                : settings.ManualBackupFolder;
            _encrypt = settings.ManualBackupEncrypt;
            _password = settings.ManualBackupPassword ?? string.Empty;
            _scheduleEnabled = settings.ManualBackupScheduleEnabled;
            _intervalHours = settings.ManualBackupIntervalHours < 1 ? 24 : settings.ManualBackupIntervalHours;
            _retentionCount = settings.ManualBackupRetentionCount < 0 ? 0 : settings.ManualBackupRetentionCount;

            CreateBackupCommand = new AsyncRelayCommand(CreateBackupAsync);
            ResetFolderCommand = new RelayCommand(ResetFolder);
            SaveScheduleCommand = new RelayCommand(SaveSchedule);
            RestoreCommand = new AsyncRelayCommand(RestoreAsync);
            PickArchiveCommand = new AsyncRelayCommand(PickArchiveAsync);

            RefreshBackups();
        }

        /// <summary>Gets or sets the folder which receives the backup.</summary>
        public string Folder
        {
            get { return _folder; }
            set { SetProperty(ref _folder, value); }
        }

        /// <summary>Gets or sets a value indicating whether the backup is written as an encrypted archive.</summary>
        public bool Encrypt
        {
            get { return _encrypt; }
            set { SetProperty(ref _encrypt, value); }
        }

        /// <summary>Gets or sets the password used to seal an encrypted backup.</summary>
        public string Password
        {
            get { return _password; }
            set { SetProperty(ref _password, value); }
        }

        /// <summary>Gets or sets a value indicating whether backups are created on a schedule.</summary>
        public bool ScheduleEnabled
        {
            get { return _scheduleEnabled; }
            set { SetProperty(ref _scheduleEnabled, value); }
        }

        /// <summary>Gets or sets the hours between scheduled backups.</summary>
        public int IntervalHours
        {
            get { return _intervalHours; }
            set { SetProperty(ref _intervalHours, value); }
        }

        /// <summary>Gets or sets how many timestamped backups to keep. Zero keeps all of them.</summary>
        public int RetentionCount
        {
            get { return _retentionCount; }
            set { SetProperty(ref _retentionCount, value); }
        }

        /// <summary>Gets or sets the backup folder, archive path, or picked file name to restore.</summary>
        public string RestoreSource
        {
            get { return _restoreSource; }
            set { SetProperty(ref _restoreSource, value); }
        }

        /// <summary>Gets or sets the password for an encrypted archive.</summary>
        public string RestorePassword
        {
            get { return _restorePassword; }
            set { SetProperty(ref _restorePassword, value); }
        }

        /// <summary>Gets or sets the restore mode, <c>merge</c> or <c>replace</c>.</summary>
        public string RestoreMode
        {
            get { return _restoreMode; }
            set { SetProperty(ref _restoreMode, value); }
        }

        /// <summary>Gets a value indicating whether a backup or restore is currently running.</summary>
        public bool IsBusy
        {
            get { return _isBusy; }
            private set { SetProperty(ref _isBusy, value); }
        }

        /// <summary>Gets the status text of the last backup or restore.</summary>
        public string StatusText
        {
            get { return _statusText; }
            private set { SetProperty(ref _statusText, value); }
        }

        /// <summary>Gets a description of the last scheduled run, or an empty string.</summary>
        public string LastRunText
        {
            get { return _lastRunText; }
            private set { SetProperty(ref _lastRunText, value); }
        }

        /// <summary>Gets a value indicating whether a file picker is available.</summary>
        public bool CanPickArchive
        {
            get { return _filePickerService != null; }
        }

        /// <summary>Gets the files written by the last backup.</summary>
        public ObservableCollection<string> LastFiles { get; } = new ObservableCollection<string>();

        /// <summary>Gets the newest backups in the target folder.</summary>
        public ObservableCollection<ManualBackupEntry> RecentBackups { get; } = new ObservableCollection<ManualBackupEntry>();

        /// <summary>Gets the command which creates the backup.</summary>
        public IAsyncRelayCommand CreateBackupCommand { get; }

        /// <summary>Gets the command which resets the folder to the default.</summary>
        public IRelayCommand ResetFolderCommand { get; }

        /// <summary>Gets the command which stores the schedule without creating a backup.</summary>
        public IRelayCommand SaveScheduleCommand { get; }

        /// <summary>Gets the command which restores the selected backup.</summary>
        public IAsyncRelayCommand RestoreCommand { get; }

        /// <summary>Gets the command which lets the user pick an <c>.anotebak</c> archive.</summary>
        public IAsyncRelayCommand PickArchiveCommand { get; }

        /// <summary>Points the restore form at a backup from the recent list.</summary>
        public void SelectBackup(string path)
        {
            _pickedArchiveContent = null;
            _pickedArchiveName = null;
            RestoreSource = path ?? string.Empty;
        }

        /// <summary>Reloads the recent backup list and the last scheduled run.</summary>
        public void RefreshBackups()
        {
            RecentBackups.Clear();
            foreach (ManualBackupEntry entry in _backupService.ListBackups(CurrentFolder()))
            {
                RecentBackups.Add(entry);
                if (RecentBackups.Count >= 12)
                    break;
            }

            DateTime? lastRun = _backupService.GetLastScheduledRunUtc(CurrentFolder());
            LastRunText = lastRun.HasValue
                ? _languageService.LoadTextFmt("backup_last_run_fmt", lastRun.Value.ToLocalTime().ToString("g"))
                : string.Empty;
        }

        /// <summary>
        /// Starts a backup with the currently configured folder.
        /// </summary>
        public async Task CreateBackupAsync()
        {
            if (IsBusy)
                return;
            if (!ValidatePassword(Encrypt))
                return;

            IsBusy = true;
            try
            {
                PersistSettings();
                ManualBackupResult result = await _backupService.CreateBackupAsync(new ManualBackupRequest
                {
                    Folder = CurrentFolder(),
                    Encrypt = Encrypt,
                    Password = Password,
                    RetentionCount = RetentionCount,
                });
                LastFiles.Clear();
                if (result.Success)
                {
                    foreach (string file in result.Files)
                        LastFiles.Add(file);
                    string location = string.IsNullOrEmpty(result.ArchivePath) ? result.Folder : result.ArchivePath;
                    StatusText = _languageService.LoadTextFmt("backup_done_fmt", location, result.Files.Count);
                    _feedbackService.ShowToast(StatusText, FeedbackSeverity.Success);
                    RefreshBackups();
                }
                else
                {
                    StatusText = _languageService.LoadTextFmt("backup_failed_fmt", result.Error);
                    _feedbackService.ShowToast(StatusText, FeedbackSeverity.Error);
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>Stores the schedule, encryption and retention without creating a backup.</summary>
        public void SaveSchedule()
        {
            if (ScheduleEnabled && !ValidatePassword(Encrypt))
                return;

            PersistSettings();
            StatusText = _languageService["backup_schedule_saved"];
            _feedbackService.ShowToast(StatusText, FeedbackSeverity.Success);
            RefreshBackups();
        }

        /// <summary>Restores or merges the selected backup.</summary>
        public async Task RestoreAsync()
        {
            if (IsBusy)
                return;
            if (string.IsNullOrWhiteSpace(RestoreSource) && _pickedArchiveContent == null)
            {
                Fail(_languageService["backup_restore_missing"]);
                return;
            }

            bool replace = string.Equals(RestoreMode, "replace", StringComparison.OrdinalIgnoreCase);
            if (replace)
            {
                MessageBoxResult answer = await _feedbackService.ShowMessageAsync(
                    _languageService["backup_restore_confirmation"],
                    _languageService["backup_restore"],
                    MessageBoxButtons.ContinueCancel,
                    true);
                if (answer != MessageBoxResult.Continue)
                    return;
            }

            IsBusy = true;
            try
            {
                bool usePicked = _pickedArchiveContent != null
                    && string.Equals(RestoreSource, _pickedArchiveName, StringComparison.Ordinal);
                ManualBackupRestoreResult result = await _backupService.RestoreAsync(new ManualBackupRestoreRequest
                {
                    SourcePath = usePicked ? null : RestoreSource,
                    ArchiveContent = usePicked ? _pickedArchiveContent : null,
                    Password = RestorePassword,
                    Mode = replace ? ManualBackupRestoreMode.Replace : ManualBackupRestoreMode.Merge,
                });
                if (result.Success)
                {
                    StatusText = string.IsNullOrWhiteSpace(result.Summary)
                        ? _languageService["backup_restore_done"]
                        : result.Summary;
                    _feedbackService.ShowToast(_languageService["backup_restore_done"], FeedbackSeverity.Success);
                    if (result.SettingsRestored)
                    {
                        ReloadSettings();
                        _scheduleService?.Reschedule();
                    }
                    RefreshBackups();
                }
                else
                {
                    Fail(_languageService.LoadTextFmt("backup_restore_failed_fmt", result.Error));
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task PickArchiveAsync()
        {
            if (_filePickerService == null || IsBusy)
                return;

            if (!await _filePickerService.PickFile(new[] { ManualBackupService.ArchiveExtension }, "application/octet-stream"))
                return;

            _pickedArchiveContent = await _filePickerService.ReadPickedFile();
            _pickedArchiveName = _filePickerService.GetPickedFileName();
            RestoreSource = _pickedArchiveName ?? string.Empty;
        }

        private void ResetFolder()
        {
            Folder = _backupService.DefaultFolder;
            RefreshBackups();
        }

        private bool ValidatePassword(bool required)
        {
            if (!required)
                return true;
            if (!string.IsNullOrEmpty(Password) && Password.Length >= ManualBackupService.MinPasswordLength)
                return true;
            Fail(_languageService["backup_password_short"]);
            return false;
        }

        private void Fail(string message)
        {
            StatusText = message;
            _feedbackService.ShowToast(message, FeedbackSeverity.Error);
        }

        private void PersistSettings()
        {
            if (IntervalHours < 1)
                IntervalHours = 24;
            if (IntervalHours > 8760)
                IntervalHours = 8760;
            if (RetentionCount < 0)
                RetentionCount = 0;
            if (RetentionCount > 1000)
                RetentionCount = 1000;

            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            settings.ManualBackupFolder = string.IsNullOrWhiteSpace(Folder) ? string.Empty : Folder.Trim();
            settings.ManualBackupEncrypt = Encrypt;
            settings.ManualBackupPassword = Encrypt ? (Password ?? string.Empty) : string.Empty;
            settings.ManualBackupScheduleEnabled = ScheduleEnabled;
            settings.ManualBackupIntervalHours = IntervalHours;
            settings.ManualBackupRetentionCount = RetentionCount;
            _settingsService.TrySaveSettingsToLocalDevice(settings);
            _scheduleService?.Reschedule();
        }

        private void ReloadSettings()
        {
            _settingsService.ClearCache();
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            Folder = string.IsNullOrWhiteSpace(settings.ManualBackupFolder)
                ? _backupService.DefaultFolder
                : settings.ManualBackupFolder;
            Encrypt = settings.ManualBackupEncrypt;
            Password = settings.ManualBackupPassword ?? string.Empty;
            ScheduleEnabled = settings.ManualBackupScheduleEnabled;
            IntervalHours = settings.ManualBackupIntervalHours < 1 ? 24 : settings.ManualBackupIntervalHours;
            RetentionCount = settings.ManualBackupRetentionCount < 0 ? 0 : settings.ManualBackupRetentionCount;
        }

        private string CurrentFolder()
        {
            return string.IsNullOrWhiteSpace(Folder) ? _backupService.DefaultFolder : Folder.Trim();
        }
    }
}
