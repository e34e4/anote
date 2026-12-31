using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Stories;
using SilentNotes.Stories.SynchronizationStory;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

using Color = System.Drawing.Color;

namespace SilentNotes.ViewModels
{
    internal partial class SettingsViewModel
    {
        /// <summary>
        /// Gets or sets a value indicating whether the url of the page currently open in a browser
        /// should be captured, so it can be used as the default url when creating a bookmark. This
        /// is only supported on Android.
        /// </summary>
        public bool BookyUrlCaptureEnabled
        {
            get { return Model.BookyUrlCaptureEnabled; }
            set
            {
                if (SetProperty(Model.BookyUrlCaptureEnabled, value, (bool v) => Model.BookyUrlCaptureEnabled = v))
                {
                    _environmentService.BrowserUrl?.SetCaptureEnabled(value);
                }
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether the bookmarks of the Booky tab should be
        /// synchronized with the shared Booky bookmarks file.
        /// </summary>
        public bool BookySyncEnabled
        {
            get { return Model.BookySyncEnabled; }
            set { SetProperty(Model.BookySyncEnabled, value, (bool v) => Model.BookySyncEnabled = v); }
        }

        /// <summary>
        /// Gets or sets the base url of the WebDAV server which hosts the shared Booky bookmarks file.
        /// </summary>
        public string BookySyncUrl
        {
            get { return Model.BookySyncUrl; }
            set { SetProperty(Model.BookySyncUrl, value, (string v) => Model.BookySyncUrl = v); }
        }

        /// <summary>
        /// Gets or sets the path of the shared Booky bookmarks file, relative to the base url.
        /// </summary>
        public string BookySyncRemotePath
        {
            get { return Model.BookySyncRemotePath; }
            set { SetProperty(Model.BookySyncRemotePath, value, (string v) => Model.BookySyncRemotePath = v); }
        }

        /// <summary>
        /// Gets or sets the WebDAV path of the encrypted password vault, relative to the Booky base url.
        /// </summary>
        public string PasswordVaultSyncRemotePath
        {
            get
            {
                return string.IsNullOrWhiteSpace(Model.PasswordVaultSyncRemotePath)
                    ? PasswordVaultService.VaultFileName
                    : Model.PasswordVaultSyncRemotePath;
            }
            set
            {
                string normalized = string.IsNullOrWhiteSpace(value)
                    ? PasswordVaultService.VaultFileName
                    : value.Trim();
                SetProperty(
                    string.IsNullOrWhiteSpace(Model.PasswordVaultSyncRemotePath)
                        ? PasswordVaultService.VaultFileName
                        : Model.PasswordVaultSyncRemotePath,
                    normalized,
                    (string v) => Model.PasswordVaultSyncRemotePath = v);
            }
        }


        /// <summary>
        /// Gets or sets the user name for the Booky sync WebDAV server.
        /// </summary>
        public string BookySyncUsername
        {
            get { return Model.BookySyncUsername; }
            set { SetProperty(Model.BookySyncUsername, value, (string v) => Model.BookySyncUsername = v); }
        }

        /// <summary>
        /// Gets or sets the password for the Booky sync WebDAV server.
        /// </summary>
        public string BookySyncPassword
        {
            get { return Model.BookySyncPassword; }
            set { SetProperty(Model.BookySyncPassword, value, (string v) => Model.BookySyncPassword = v); }
        }

        /// <summary>
        /// Gets or sets the VirusTotal API key for URLCheck scans.
        /// </summary>
        public string VirusTotalApiKey
        {
            get { return Model.VirusTotalApiKey; }
            set { SetProperty(Model.VirusTotalApiKey, value, (string v) => Model.VirusTotalApiKey = v); }
        }

        /// <summary>
        /// Gets or sets a value indicating whether URLCheck auto-scans with VirusTotal.
        /// </summary>
        public bool VirusTotalAutoScan
        {
            get { return Model.VirusTotalAutoScan; }
            set { SetProperty(Model.VirusTotalAutoScan, value, (bool v) => Model.VirusTotalAutoScan = v); }
        }

        /// <summary>
        /// Gets selectable Crash/Error report destination addresses (empty = disabled),
        /// filled from configured Mail accounts plus the currently saved value.
        /// </summary>
        public List<string> ErrorReportEmailOptions { get; private set; }

        /// <summary>
        /// Gets or sets the destination email for automatic Crash/Error reports.
        /// Empty disables automatic error emails.
        /// </summary>
        public string ErrorReportEmail
        {
            get { return Model.ErrorReportEmail ?? string.Empty; }
            set { SetProperty(Model.ErrorReportEmail ?? string.Empty, value ?? string.Empty, (string v) => Model.ErrorReportEmail = v ?? string.Empty); }
        }

        private List<string> BuildErrorReportEmailOptions()
        {
            var options = new List<string> { string.Empty };
            try
            {
                MailStoreModel store = _mailService?.LoadStore();
                if (store?.Accounts != null)
                {
                    foreach (MailAccountModel account in store.Accounts)
                    {
                        string email = account?.EmailAddress?.Trim();
                        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
                            continue;
                        if (!options.Exists(e => string.Equals(e, email, StringComparison.OrdinalIgnoreCase)))
                            options.Add(email);
                    }
                }
            }
            catch (Exception)
            {
            }

            string current = Model?.ErrorReportEmail?.Trim();
            if (!string.IsNullOrWhiteSpace(current)
                && current.Contains('@')
                && !options.Exists(e => string.Equals(e, current, StringComparison.OrdinalIgnoreCase)))
            {
                options.Add(current);
            }

            return options;
        }

        /// <summary>Gets or sets a value indicating whether the SOCKS5 proxy is enabled.</summary>
        public bool Socks5Enabled
        {
            get { return Model.Socks5Enabled; }
            set { SetProperty(Model.Socks5Enabled, value, (bool v) => Model.Socks5Enabled = v); }
        }

        /// <summary>Gets or sets the SOCKS5 proxy host.</summary>
        public string Socks5Host
        {
            get { return Model.Socks5Host; }
            set { SetProperty(Model.Socks5Host, value, (string v) => Model.Socks5Host = v); }
        }

        /// <summary>Gets or sets the SOCKS5 proxy port.</summary>
        public int Socks5Port
        {
            get { return Model.Socks5Port; }
            set { SetProperty(Model.Socks5Port, value, (int v) => Model.Socks5Port = v); }
        }

        /// <summary>Gets or sets the optional SOCKS5 username.</summary>
        public string Socks5Username
        {
            get { return Model.Socks5Username; }
            set { SetProperty(Model.Socks5Username, value, (string v) => Model.Socks5Username = v); }
        }

        /// <summary>Gets or sets the optional SOCKS5 password.</summary>
        public string Socks5Password
        {
            get { return Model.Socks5Password; }
            set { SetProperty(Model.Socks5Password, value, (string v) => Model.Socks5Password = v); }
        }

        /// <summary>Clears the Player-tab URL history list.</summary>
        public ICommand ClearPlayerUrlHistoryCommand { get; private set; }

        private void ClearPlayerUrlHistory()
        {
            try
            {
                Workers.PlayerUrlHistoryStore.Clear();
                _feedbackService?.ShowToast(Language["player_url_history_cleared"]);
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(Language["player_url_history_cleared"]);
            }
        }

        /// <summary>Gets or sets a value indicating whether Abro AI HTTP calls use the SOCKS5 proxy.</summary>
        public bool AiUseProxy
        {
            get { return Model.AiUseProxy; }
            set { SetProperty(Model.AiUseProxy, value, (bool v) => Model.AiUseProxy = v); }
        }

        /// <summary>Gets or sets a value indicating whether Abro AI store sync is enabled.</summary>
        public bool AbroAiSyncEnabled
        {
            get { return Model.AbroAiSyncEnabled; }
            set { SetProperty(Model.AbroAiSyncEnabled, value, (bool v) => Model.AbroAiSyncEnabled = v); }
        }

        /// <summary>Gets or sets the remote WebDAV path for the Abro AI store JSON file.</summary>
        public string AbroAiSyncRemotePath
        {
            get
            {
                return string.IsNullOrWhiteSpace(Model.AbroAiSyncRemotePath)
                    ? "ai.json"
                    : Model.AbroAiSyncRemotePath;
            }
            set
            {
                string normalized = string.IsNullOrWhiteSpace(value) ? "ai.json" : value.Trim().TrimStart('/');
                SetProperty(
                    string.IsNullOrWhiteSpace(Model.AbroAiSyncRemotePath) ? "ai.json" : Model.AbroAiSyncRemotePath,
                    normalized,
                    (string v) => Model.AbroAiSyncRemotePath = v);
            }
        }

        /// <summary>Gets the current status rows for all sync targets.</summary>
        public List<SyncTargetStatus> SyncStatuses { get; private set; } = new List<SyncTargetStatus>();

        /// <summary>Gets a value indicating whether a Sync All operation is currently running.</summary>
        public bool SyncAllBusy { get; private set; }

        /// <summary>Refreshes <see cref="SyncStatuses"/> from all registered sync services.</summary>
        public void RefreshSyncStatuses()
        {
            SyncStatuses = SyncStatusAggregator.Collect(
                Model,
                _synchronizationState,
                _bookySyncService,
                _clipboardWebdavSyncService,
                _passwordVaultSyncService,
                _abroTabsSyncService,
                _lanBridgeService);
            OnPropertyChanged(nameof(SyncStatuses));
        }

        /// <summary>Runs synchronization for every configured sync target and refreshes status.</summary>
        public async Task SyncAllAsync()
        {
            if (SyncAllBusy)
                return;

            SyncAllBusy = true;
            OnPropertyChanged(nameof(SyncAllBusy));
            try
            {
                OnStoringUnsavedData();
                SyncAllResult result = await SyncStatusAggregator.SyncAllAsync(
                    Model,
                    _synchronizationService != null
                        ? () => _synchronizationService.SynchronizeManually(Ioc.Instance)
                        : (Func<Task>)null,
                    _synchronizationState,
                    _bookySyncService,
                    _clipboardWebdavSyncService,
                    _passwordVaultSyncService,
                    _abroTabsSyncService);

                RefreshSyncStatuses();

                if (result.Failed > 0)
                {
                    _feedbackService?.ShowToast(
                        Language.LoadTextFmt("sync_all_partial_fmt", result.Succeeded, result.Failed),
                        FeedbackSeverity.Warning);
                }
                else if (result.Succeeded > 0)
                {
                    _feedbackService?.ShowToast(
                        Language.LoadTextFmt("sync_all_success_fmt", result.Succeeded));
                }
                else
                {
                    _feedbackService?.ShowToast(Language["sync_all_none_configured"]);
                }
            }
            finally
            {
                SyncAllBusy = false;
                OnPropertyChanged(nameof(SyncAllBusy));
            }
        }

        /// <summary>
        /// Gets a value indicating whether the Booky sync can be run with the current settings.
        /// </summary>
        public bool CanSyncBooky
        {
            get { return Model.BookySyncEnabled && !string.IsNullOrWhiteSpace(Model.BookySyncUrl); }
        }

        /// <summary>
        /// Gets the command to run the Booky bookmarks synchronization immediately.
        /// </summary>
        public ICommand SyncBookyCommand { get; }

        private async Task SyncBooky()
        {
            BookySyncResult result = await _bookySyncService.SyncAsync();
            switch (result)
            {
                case BookySyncResult.Success:
                    _feedbackService.ShowToast(Language["booky_sync_success"]);
                    break;
                case BookySyncResult.NotConfigured:
                    _feedbackService.ShowToast(Language["booky_sync_not_configured"]);
                    break;
                case BookySyncResult.Failed:
                    _feedbackService.ShowToast(BuildSyncErrorMessage(Language["booky_sync_failed"], _bookySyncService?.LastError), FeedbackSeverity.Warning);
                    break;
            }

            if (_passwordVaultSyncService == null || !_passwordVaultSyncService.IsConfigured)
                return;

            PasswordVaultSyncResult vaultResult = await _passwordVaultSyncService.SyncAsync();
            switch (vaultResult)
            {
                case PasswordVaultSyncResult.Success:
                case PasswordVaultSyncResult.NothingToSync:
                    _feedbackService.ShowToast(Language["password_sync_success"]);
                    break;
                case PasswordVaultSyncResult.Failed:
                    _feedbackService.ShowToast(
                        BuildSyncErrorMessage(Language["password_sync_failed"], _passwordVaultSyncService.LastError),
                        FeedbackSeverity.Warning);
                    break;
            }
        }

        /// <summary>
        /// Appends the message of the last synchronization error, to help diagnosing the problem.
        /// </summary>
        private static string BuildSyncErrorMessage(string baseMessage, string detail)
        {
            return string.IsNullOrWhiteSpace(detail) ? baseMessage : baseMessage + " — " + detail;
        }

        /// <summary>
        /// Gets a value indicating whether the operating system supports capturing the browser url.
        /// </summary>
        public bool CanCaptureBrowserUrl
        {
            get { return _environmentService.BrowserUrl != null; }
        }

        /// <summary>
        /// Gets a value indicating whether the accessibility service is running and url capture is
        /// currently active.
        /// </summary>
        public bool IsBrowserUrlCaptureActive
        {
            get { return _environmentService.BrowserUrl?.IsCaptureActive ?? false; }
        }

        /// <summary>
        /// Gets or sets the auto sync mode selected by the user.
        /// </summary>
        public string SelectedAutoSyncMode
        {
            get { return Model.AutoSyncMode.ToString(); }
            set { SetProperty(Model.AutoSyncMode.ToString(), value, (string v) => Model.AutoSyncMode = (AutoSynchronizationMode)Enum.Parse(typeof(AutoSynchronizationMode), value)); }
        }

        /// <summary>
        /// Gets or sets whether Booky, the password vault, Abro tabs, and RSS refresh on unmetered
        /// networks in the background.
        /// </summary>
        public bool BackgroundSyncSecondaryStores
        {
            get { return Model.BackgroundSyncSecondaryStores; }
            set { SetProperty(Model.BackgroundSyncSecondaryStores, value, (bool v) => Model.BackgroundSyncSecondaryStores = v); }
        }

        /// <summary>
        /// Gets or sets the background Telegram check interval in minutes (0 = disabled, default 15).
        /// </summary>
        public int TelegramBackgroundCheckIntervalMinutes
        {
            get { return Model.TelegramBackgroundCheckIntervalMinutes; }
            set { SetProperty(Model.TelegramBackgroundCheckIntervalMinutes, value, (int v) => Model.TelegramBackgroundCheckIntervalMinutes = v); }
        }

        /// <summary>
        /// Gets the command to reset the cloud settings.
        /// </summary>
        public ICommand ClearCloudSettingsCommand { get; private set; }

        private async void ClearCloudSettings()
        {
            string title = Language.LoadText("cloud_clear_settings_desc");
            string explanation = Language.LoadText("cloud_clear_settings_expl");
            MessageBoxResult dialogResult = await _feedbackService.ShowMessageAsync(explanation, title, MessageBoxButtons.YesNoCancel, false);

            // Remove repository from online storage
            if (dialogResult == MessageBoxResult.No)
            {
                await TryDeleteCloudNoteRepository();
            }

            // Remove account from settings
            if ((dialogResult == MessageBoxResult.Yes) || (dialogResult == MessageBoxResult.No))
            {
                SetProperty(Model.Credentials, null, (v) => Model.Credentials = v, nameof(AccountSummary));
                OnPropertyChanged(nameof(ClearCloudSettingsDisabled));
                _messengerService.Send(new RedrawCurrentPageMessage());
            }
        }

        public bool ClearCloudSettingsDisabled
        {
            get { return Model.Credentials == null; }
        }

        private async Task<bool> TryDeleteCloudNoteRepository()
        {
            var credentials = Model.Credentials;
            ICloudStorageClient cloudStorageClient = _cloudStorageClientFactory.GetByKey(credentials.CloudStorageId);
            try
            {
                await cloudStorageClient.DeleteFileAsync(NoteRepositoryModel.RepositoryFileName, credentials);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Gets the command to replace the cloud settings with new ones.
        /// </summary>
        public ICommand ChangeCloudSettingsCommand { get; private set; }

        private async void ChangeCloudSettings()
        {
            await _synchronizationService.SynchronizeManuallyChangeCloudStorage(Ioc.Instance);
        }

        public string AccountIcon
        {
            get
            {
                if (Model.Credentials != null)
                {
                    var cloudMetadata = _cloudStorageClientFactory.GetCloudStorageMetadata(Model.Credentials.CloudStorageId);
                    return cloudMetadata.AssetImageName;
                }
                return null;
            }
        }

        /// <summary>
        /// Gets a summary of the cloud storage account.
        /// </summary>
        public MarkupString AccountSummary
        {
            get
            {
                if (Model.Credentials == null)
                {
                    return (MarkupString)Language["cloud_service_undefined"];
                }
                else
                {
                    var cloudMetadata = _cloudStorageClientFactory.GetCloudStorageMetadata(Model.Credentials.CloudStorageId);
                    List<string> lines = new List<string>();
                    lines.Add(cloudMetadata.Title);
                    lines.Add(WebUtility.HtmlEncode(Model.Credentials.Url));
                    return (MarkupString)string.Join("<br>", lines);
                }
            }
        }

    }
}
