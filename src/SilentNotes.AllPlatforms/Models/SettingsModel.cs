// Copyright © 2018 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Collections.Generic;
using System.Xml.Serialization;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace SilentNotes.Models
{
    /// <summary>
    /// Serializeable model of the applications settings.
    /// </summary>
    [XmlRoot(ElementName = "silentnotes_settings")]
    public class SettingsModel : IProxySettings
    {
        /// <summary>The highest revision of the settings which can be handled by this application.</summary>
        public const int NewestSupportedRevision = 3;
#if (RELEASE)
        public const string UserSettingsFileName = "silentnotes_user_settings.config";
#else
        public const string UserSettingsFileName = "silentnotes_user_settings_dev.config";
#endif

        /// <summary>The default color for notes, when the application is started the first time.</summary>
        public const string StartDefaultNoteColorHex = "#000000";

        private string _selectedEncryptionAlgorithm;
        private string _selectedKdfAlgorithm;
        private string _transferCode;
        private List<string> _noteColorsHex;
        private List<string> _transferCodeHistory;
        private List<NotificationTriggerModel> _notificationTriggers;
        private List<AutomationRuleModel> _automationRules;
        private List<AutomationRuleRunModel> _automationRunLog;
        private List<string> _automationFireKeys;
        private List<CustomNoteTemplateModel> _customNoteTemplates;
        private List<string> _filterTags;
        private List<int> _mainTabOrder;
        private List<int> _hiddenMainTabs;

        /// <summary>
        /// Initializes a new instance of the <see cref="SettingsModel"/> class.
        /// </summary>
        public SettingsModel()
        {
            Revision = NewestSupportedRevision;
            AutoSyncMode = AutoSynchronizationMode.CostFreeInternetOnly;
            BackgroundSyncSecondaryStores = true;
            TelegramBackgroundCheckIntervalMinutes = 15;
            FontScale = 1.0;
            // aNote starts with a plain black background instead of the wallpaper of SilentNotes.
            UseSolidColorTheme = true;
            ColorForSolidTheme = "#000000";
            BackgroundColorHex = "#000000";
            DefaultNoteColorHex = StartDefaultNoteColorHex;
            NoteMaxHeightScale = 1.0;
            DefaultNoteInsertion = NoteInsertionMode.AtTop;
            UseColorForAllNotesInDarkMode = false;
            ColorForAllNotesInDarkModeHex = "#323232";
            KeepScreenUpDuration = 15;
            UseWallpaper = false;
            RememberLastTagFilter = false;
            AlwaysEnglish = false;
            ShowFloatingButton = false;
            ClipboardMonitoringEnabled = false;
            ClipboardHistorySize = 500;
            ClipboardPollIntervalMs = 2500;
            ClipboardWebdavSyncEnabled = false;
            BookyUrlCaptureEnabled = false;
            BookySyncEnabled = false;
            BookySyncUrl = string.Empty;
            BookySyncRemotePath = "booky/bookmarks.json";
            PasswordVaultSyncRemotePath = "anote_password_vault.anote";
            AbroAiSyncEnabled = false;
            AbroAiSyncRemotePath = "ai.json";
            AbroBookmarksSyncEnabled = false;
            AbroBookmarksSyncRemotePath = "abro/bookmarks.json";
            AbroHistorySyncEnabled = false;
            AbroHistorySyncRemotePath = "abro/history.json";
            AbroTabsSyncEnabled = false;
            AbroTabsSyncRemotePath = "abro/tabs.json";
            BookySyncUsername = string.Empty;
            BookySyncPassword = string.Empty;
            ScreenshotFormat = "jpg";
            ScreenshotQuality = 70;
            ScreenshotEditorPackageName = string.Empty;
            FileWebdavUrl = string.Empty;
            FileWebdavFolder = string.Empty;
            FileWebdavUsername = string.Empty;
            FileWebdavPassword = string.Empty;
            QrVibrateOnScan = true;
            QrAutoCopyToClipboard = false;
            QrKeepHistory = true;
            PhoneBlocklistEnabled = true;
            PhoneAutoBlockSpam = false;
            PhoneSkipContactsWhenBlocking = true;
            PhoneCustomSpamUrl = string.Empty;
            VirusTotalApiKey = string.Empty;
            VirusTotalAutoScan = false;
            CameraPhotoFormat = "jpg";
            CameraPhotoQuality = 25;
            CalculatorHistory = new List<CalculatorHistoryEntryModel>();
            CalculatorVariables = new List<CalculatorVariableEntryModel>();
            CustomCurrencyRates = new List<CurrencyRateEntryModel>();
            CustomRateProfiles = new List<CustomRateProfileEntryModel>();
            CameraUseFrontLens = false;
            CameraFlashMode = "auto";
            CameraAutoSaveToGallery = true;
            CameraVideoResolution = "720";
            CameraVideoBitrateMbps = 2;
            CameraVideoRecordAudio = false;
            FloatingGestureSwipeUp = string.Empty;
            FloatingGestureSwipeDown = string.Empty;
            FloatingGestureSwipeLeft = string.Empty;
            FloatingGestureSwipeRight = string.Empty;
            FloatingGestureLongPress = ":capture_text";
            FloatingGestureDoubleClick = string.Empty;
            FilePathTabs = new List<PathTabSessionModel>();
            PlayerPathTabs = new List<PathTabSessionModel>();
            ReaderPathTabs = new List<PathTabSessionModel>();
            FilePathTabIndex = 0;
            PlayerPathTabIndex = 0;
            ReaderPathTabIndex = 0;
            FileSortMode = nameof(FileBrowserSortMode.DateDesc);
            PlayerSortMode = nameof(FileBrowserSortMode.DateDesc);
            ReaderSortMode = nameof(FileBrowserSortMode.DateDesc);
            ReaderEditorWordWrap = true;
            ReaderEditorFontFileName = string.Empty;
            ReaderEditorFontDisplayName = string.Empty;
            CloudFileLocations = new List<CloudFileLocationModel>();
            Socks5Enabled = false;
            ErrorReportEmail = string.Empty;
            Socks5Host = string.Empty;
            Socks5Port = 1080;
            Socks5Username = string.Empty;
            Socks5Password = string.Empty;
            AiUseProxy = false;
            LanBridgeEnabled = false;
            LanBridgePort = 8787;
            LanBridgeAccessToken = string.Empty;
            LanBridgeAllowWrites = true;
            ManualBackupFolder = string.Empty;
            ManualBackupEncrypt = false;
            ManualBackupScheduleEnabled = false;
            ManualBackupIntervalHours = 24;
            ManualBackupRetentionCount = 0;
            AutomationRules = new List<AutomationRuleModel>();
            AutomationRunLog = new List<AutomationRuleRunModel>();
            AutomationFireKeys = new List<string>();
            AgendaNotificationHour = 8;
            CustomNoteTemplates = new List<CustomNoteTemplateModel>();
        }

        /// <summary>
        /// Gets or sets the revision, which was used to create the settings.
        /// </summary>
        [XmlAttribute(AttributeName = "revision")]
        public int Revision { get; set; }

        /// <summary>
        /// Gets or sets the credentials for the online storage if available, otherwise this
        /// property is null.
        /// </summary>
        [XmlElement("cloud_storage_credentials")]
        public SerializeableCloudStorageCredentials Credentials { get; set; }

        /// <summary>
        /// Gets or sets the name of the font family for the notes.
        /// </summary>
        [XmlElement("font-family")]
        public string FontFamily { get; set; }

        /// <summary>
        /// Gets or sets a factor to enlarge or reduce the font size of the notes.
        /// </summary>
        [XmlElement("font-scale")]
        public double FontScale { get; set; }

        /// <summary>
        /// Gets or sets the id of the wallpaper selected by the user.
        /// </summary>
        [XmlElement("selected_wallpaper")]
        public string SelectedWallpaper { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the wallpaper should be used as background image.
        /// </summary>
        [XmlElement("use_wallpaper")]
        public bool UseWallpaper { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the a solid color should be used instead of a
        /// background image.
        /// </summary>
        [XmlElement("use_solid_color_theme")]
        public bool UseSolidColorTheme { get; set; }

        /// <summary>
        /// Gets or sets the solid background color for the theme background. It depends on
        /// <see cref="UseSolidColorTheme"/> whether this value is respected.
        /// </summary>
        [XmlElement("color_for_solid_theme")]
        public string ColorForSolidTheme { get; set; }

        /// <summary>
        /// Gets or sets the background color of the application itself, this is the color behind
        /// the pages, e.g. the settings page.
        /// </summary>
        [XmlElement("background_color")]
        public string BackgroundColorHex { get; set; }

        /// <summary>
        /// Gets or sets a value describing whether the dark mode should be used.
        /// </summary>
        [XmlElement("theme_mode")]
        public ThemeMode ThemeMode { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the note color should be the same for all notes
        /// in dark mode.
        /// </summary>
        [XmlElement("use_color_for_all_notes_dark")]
        public bool UseColorForAllNotesInDarkMode { get; set; }

        /// <summary>
        /// Gets or sets the background color for new notes. It depends on <see cref="UseColorForAllNotesInDarkMode"/>
        /// whether this value is respected.
        /// </summary>
        [XmlElement("color_for_all_notes_dark")]
        public string ColorForAllNotesInDarkModeHex { get; set; }

        /// <summary>
        /// Gets a list of available background colors for the notes.
        /// </summary>
        [XmlIgnore]
        public List<string> NoteColorsHex
        {
            get
            {
                return
                    _noteColorsHex ??
                    (_noteColorsHex = new List<string>
                    {
                        "#ffffff", "#fbf4c1", "#fdd8bb", "#facbc6", "#fcd5ef", "#d9d9fc", "#cee7fb", "#d0f8f9", "#d9f8c8",
                        "#ae7f0a", "#871908", "#800080", "#0d5696", "#007a7a", "#33750f", "#333333", "#000000",
                    });
            }
        }

        /// <summary>
        /// Gets or sets the background color for new notes.
        /// </summary>
        [XmlElement("default_note_color")]
        public string DefaultNoteColorHex { get; set; }

        /// <summary>
        /// Gets or sets a factor to enlarge or reduce the standard max height of the notes.
        /// </summary>
        [XmlElement("note_max_height_scale")]
        public double NoteMaxHeightScale { get; set; }

        /// <summary>
        /// Gets or sets the duration [min] of the function "KeepScreenOn".
        /// </summary>
        [XmlElement("keep_screen_up_duration")]
        public int KeepScreenUpDuration { get; set; }

        /// <summary>
        /// Gets or sets the place where a new note will be inserted by default.
        /// </summary>
        [XmlElement("default_note_insertion")]
        public NoteInsertionMode DefaultNoteInsertion { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the drawer with the tag list should be kept open
        /// on wide screens.
        /// </summary>
        [XmlElement("start_with_tags_open")]
        public bool StartWithTagsOpen { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the last selected tag to filter the notes
        /// should be remembered across startups.
        /// </summary>
        [XmlElement("remember_last_tag_filter")]
        public bool RememberLastTagFilter { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether notes should be hidden in the overview, if they
        /// are part of a closed safe.
        /// </summary>
        [XmlElement("hide_closed_safe_notes")]
        public bool HideClosedSafeNotes { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the device should vibrate after a QR code was
        /// scanned or decoded.
        /// </summary>
        [XmlElement("qr_vibrate_on_scan")]
        public bool QrVibrateOnScan { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the result of a QR scan should be copied
        /// automatically to the clipboard.
        /// </summary>
        [XmlElement("qr_auto_copy")]
        public bool QrAutoCopyToClipboard { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether scanned QR codes should be stored in the
        /// history of the QR tab.
        /// </summary>
        [XmlElement("qr_keep_history")]
        public bool QrKeepHistory { get; set; }

        /// <summary>
        /// Gets or sets the selected encryption algorithm, used to encrypt the repository
        /// before sending it to the cloud.
        /// </summary>
        [XmlElement("selected_encryption_algorithm")]
        public string SelectedEncryptionAlgorithm
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_selectedEncryptionAlgorithm))
                    _selectedEncryptionAlgorithm = GetDefaultEncryptionAlgorithmName();
                return _selectedEncryptionAlgorithm;
            }

            set { _selectedEncryptionAlgorithm = value; }
        }

        /// <summary>
        /// Gets or sets the selected kdf algorithm, used to generate the key for the safe.
        /// </summary>
        public string SelectedKdfAlgorithm
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_selectedKdfAlgorithm))
                    _selectedKdfAlgorithm = GetDefaultKdfAlgorithmName();
                return _selectedKdfAlgorithm;
            }

            set { _selectedKdfAlgorithm = value; }
        }

        /// <summary>
        /// Gets or sets a value describing whether auto synchronization with the online storage
        /// shoudl be done or not.
        /// </summary>
        [XmlElement("auto_sync_mode")]
        public AutoSynchronizationMode AutoSyncMode { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether Wi-Fi background sync also refreshes Booky,
        /// the password vault, Abro tabs, and RSS (including keyword notifications).
        /// Notes keep using <see cref="AutoSyncMode"/>.
        /// </summary>
        [XmlElement("background_sync_secondary_stores")]
        public bool BackgroundSyncSecondaryStores { get; set; }

        /// <summary>
        /// Gets or sets the interval in minutes for periodic background Telegram checks on Android
        /// (0 = disabled, default 15, minimum 15 enforced by Android WorkManager).
        /// </summary>
        [XmlElement("telegram_background_check_interval_minutes")]
        public int TelegramBackgroundCheckIntervalMinutes { get; set; }

        /// <summary>
        /// Gets or sets the transfer code corresponding with the current repository.
        /// Manages the transfercode history, when adding a new transfer code.
        /// </summary>
        [XmlElement("transfer_code")]
        public string TransferCode
        {
            get { return _transferCode; }

            set
            {
                if (string.IsNullOrWhiteSpace(value) || string.Equals(_transferCode, value))
                    return;

                // Remove the new transfer code from the archive, if existing
                TransferCodeHistory.Remove(value);

                // Archive the current transfer code if existing
                if (!string.IsNullOrWhiteSpace(_transferCode))
                {
                    TransferCodeHistory.Remove(_transferCode);
                    TransferCodeHistory.Insert(0, _transferCode); // bring to top
                }

                // Replace current transfer code
                _transferCode = value;
            }
        }

        /// <summary>
        /// Gets or sets a history of old transfercodes.
        /// </summary>
        [XmlArray("transfer_code_history")]
        [XmlArrayItem("transfer_code")]
        public List<string> TransferCodeHistory
        {
            get { return _transferCodeHistory ?? (_transferCodeHistory = new List<string>()); }
            set { _transferCodeHistory = value; }
        }

        /// <summary>
        /// Gets the name of the algorithm to use, if the selected algorithm is not yet stored.
        /// </summary>
        /// <returns>The name of the default encryption algorithm.</returns>
        public static string GetDefaultEncryptionAlgorithmName()
        {
            return BouncyCastleXChaCha20.CryptoAlgorithmName;
        }

        /// <summary>
        /// Gets the name of the algorithm to use, if the selected algorithm is not yet stored.
        /// </summary>
        /// <returns>The name of the default kdf algorithm.</returns>
        public static string GetDefaultKdfAlgorithmName()
        {
            return BouncyCastleArgon2.CryptoKdfName;
        }

        /// <summary>
        /// Gets or sets a value indicating whether taking screenshots should be forbidden or allowed.
        /// </summary>
        [XmlElement("prevent_screenshots")]
        public bool PreventScreenshots { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the OS language should be ignored and the
        /// english preferred if the GUI.
        /// </summary>
        [XmlElement("always_english")]
        public bool AlwaysEnglish {  get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether a floating button should be shown, which opens
        /// the application. This is only supported on Android by an accessibility service.
        /// </summary>
        [XmlElement("show_floating_button")]
        public bool ShowFloatingButton { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the system clipboard should be monitored in the
        /// background, to build a clipboard history. This is only supported on Android by an
        /// accessibility service.
        /// </summary>
        [XmlElement("clipboard_monitoring")]
        public bool ClipboardMonitoringEnabled { get; set; }

        /// <summary>
        /// Gets or sets the maximum number of non-favorite clipboard items to keep. Favorite items
        /// are never removed by this limit.
        /// </summary>
        [XmlElement("clipboard_history_size")]
        public int ClipboardHistorySize { get; set; }

        /// <summary>
        /// Gets or sets the interval in milliseconds, in which the background monitor checks the
        /// clipboard for changes.
        /// </summary>
        [XmlElement("clipboard_poll_interval_ms")]
        public int ClipboardPollIntervalMs { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether text clipboard history should be uploaded to
        /// WebDAV as <c>anote/clipboard_sync.json</c> for read-only desktop consumers (clipmon).
        /// Uses the same WebDAV credentials as File / Booky / cloud sync.
        /// </summary>
        [XmlElement("clipboard_webdav_sync")]
        public bool ClipboardWebdavSyncEnabled { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the url of the page currently open in a browser
        /// should be captured, so it can be used as the default url when creating a bookmark. This
        /// is only supported on Android by an accessibility service.
        /// </summary>
        [XmlElement("booky_url_capture")]
        public bool BookyUrlCaptureEnabled { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the bookmarks of the Booky tab should be
        /// synchronized with the shared bookmarks file of the Booky browser extension.
        /// </summary>
        [XmlElement("booky_sync_enabled")]
        public bool BookySyncEnabled { get; set; }

        /// <summary>
        /// Gets or sets the base url of the WebDAV server which hosts the shared Booky bookmarks
        /// file. The remote path is appended to this url.
        /// </summary>
        [XmlElement("booky_sync_url")]
        public string BookySyncUrl { get; set; }

        /// <summary>
        /// Gets or sets the path of the shared Booky bookmarks file, relative to
        /// <see cref="BookySyncUrl"/>, e.g. "booky/bookmarks.json".
        /// </summary>
        [XmlElement("booky_sync_remote_path")]
        public string BookySyncRemotePath { get; set; }

        /// <summary>
        /// Gets or sets the path of the encrypted password vault file on the same WebDAV
        /// server as the Booky sync, relative to <see cref="BookySyncUrl"/>. Defaults to the
        /// vault file name in the WebDAV root, e.g. "anote_password_vault.anote".
        /// </summary>
        [XmlElement("password_vault_sync_remote_path")]
        public string PasswordVaultSyncRemotePath { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the Abro AI store (providers + conversations)
        /// should be synchronized over the Booky WebDAV credentials.
        /// </summary>
        [XmlElement("abro_ai_sync_enabled")]
        public bool AbroAiSyncEnabled { get; set; }

        /// <summary>
        /// Gets or sets the path of the Abro AI store file on the Booky WebDAV server, relative
        /// to the WebDAV root (File / Booky / notes credentials). Defaults to "ai.json".
        /// </summary>
        [XmlElement("abro_ai_sync_remote_path")]
        public string AbroAiSyncRemotePath { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether Abro browser bookmarks should be synchronized
        /// over the Booky WebDAV credentials.
        /// </summary>
        [XmlElement("abro_bookmarks_sync_enabled")]
        public bool AbroBookmarksSyncEnabled { get; set; }

        /// <summary>
        /// Gets or sets the path of the Abro bookmarks file on the Booky WebDAV server, relative
        /// to <see cref="BookySyncUrl"/>. Defaults to "abro/bookmarks.json".
        /// </summary>
        [XmlElement("abro_bookmarks_sync_remote_path")]
        public string AbroBookmarksSyncRemotePath { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether Abro browsing history should be synchronized
        /// over the Booky WebDAV credentials.
        /// </summary>
        [XmlElement("abro_history_sync_enabled")]
        public bool AbroHistorySyncEnabled { get; set; }

        /// <summary>
        /// Gets or sets the path of the Abro history file on the Booky WebDAV server, relative
        /// to <see cref="BookySyncUrl"/>. Defaults to "abro/history.json".
        /// </summary>
        [XmlElement("abro_history_sync_remote_path")]
        public string AbroHistorySyncRemotePath { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the open Abro tabs should be synchronized
        /// over the Booky WebDAV credentials, to hand tabs over between devices.
        /// </summary>
        [XmlElement("abro_tabs_sync_enabled")]
        public bool AbroTabsSyncEnabled { get; set; }

        /// <summary>
        /// Gets or sets the path of the Abro tabs file on the Booky WebDAV server, relative
        /// to <see cref="BookySyncUrl"/>. Defaults to "abro/tabs.json".
        /// </summary>
        [XmlElement("abro_tabs_sync_remote_path")]
        public string AbroTabsSyncRemotePath { get; set; }

        /// <summary>
        /// Gets or sets the user name for the WebDAV server of the Booky sync.
        /// </summary>
        [XmlElement("booky_sync_username")]
        public string BookySyncUsername { get; set; }

        /// <summary>
        /// Gets or sets the password for the WebDAV server of the Booky sync, in plain text. Use
        /// <see cref="SerializeableBookySyncPassword"/> for the value stored on the device.
        /// </summary>
        [XmlIgnore]
        public string BookySyncPassword { get; set; }

        /// <summary>
        /// Gets or sets the encrypted password of the Booky sync, as it is stored on the local
        /// device. Keeping this in a separate property (like the cloud storage credentials do)
        /// makes repeated saving idempotent.
        /// </summary>
        [XmlElement("booky_sync_password")]
        public string SerializeableBookySyncPassword { get; set; }

        /// <summary>
        /// Gets a value indicating whether the encrypted Booky password should be serialized.
        /// </summary>
        public bool SerializeableBookySyncPasswordSpecified
        {
            get { return !string.IsNullOrEmpty(SerializeableBookySyncPassword); }
        }

        /// <summary>
        /// Gets or sets the base url of the WebDAV server for the File tab.
        /// </summary>
        [XmlElement("file_webdav_url")]
        public string FileWebdavUrl { get; set; }

        /// <summary>
        /// Gets or sets the remote folder path on the WebDAV server for the File tab.
        /// </summary>
        [XmlElement("file_webdav_folder")]
        public string FileWebdavFolder { get; set; }

        /// <summary>
        /// Gets or sets the user name for the WebDAV server of the File tab.
        /// </summary>
        [XmlElement("file_webdav_username")]
        public string FileWebdavUsername { get; set; }

        /// <summary>
        /// Gets or sets the password for the WebDAV server of the File tab, in plain text.
        /// </summary>
        [XmlIgnore]
        public string FileWebdavPassword { get; set; }

        /// <summary>
        /// Gets or sets the encrypted password of the File tab WebDAV server, as stored on device.
        /// </summary>
        [XmlElement("file_webdav_password")]
        public string SerializeableFileWebdavPassword { get; set; }

        /// <summary>
        /// Gets a value indicating whether the encrypted File WebDAV password should be serialized.
        /// </summary>
        public bool SerializeableFileWebdavPasswordSpecified
        {
            get { return !string.IsNullOrEmpty(SerializeableFileWebdavPassword); }
        }

        /// <summary>
        /// Gets or sets the Base64 Cryptor blob that wraps the password-vault master password
        /// with the user PIN (package AnoteVaultPin). Null when no PIN is configured.
        /// </summary>
        [XmlElement("password_vault_pin_wrap")]
        public string SerializeablePasswordVaultPinWrap { get; set; }

        /// <summary>
        /// Gets a value indicating whether the PIN wrap should be serialized.
        /// </summary>
        public bool SerializeablePasswordVaultPinWrapSpecified
        {
            get { return !string.IsNullOrEmpty(SerializeablePasswordVaultPinWrap); }
        }

        /// <summary>
        /// Gets or sets a value indicating whether incoming calls matching the Phone blocklist
        /// (including wildcard masks like +7903*) are automatically rejected.
        /// </summary>
        [XmlElement("phone_blocklist_enabled")]
        public bool PhoneBlocklistEnabled { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether incoming calls flagged as negative/spam in the
        /// spam database are automatically rejected.
        /// </summary>
        [XmlElement("phone_auto_block_spam")]
        public bool PhoneAutoBlockSpam { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether numbers present in the repository contacts are
        /// exempt from automatic blocking.
        /// </summary>
        [XmlElement("phone_skip_contacts_when_blocking")]
        public bool PhoneSkipContactsWhenBlocking { get; set; }

        /// <summary>
        /// Gets or sets an optional custom URL (TXT/CSV/XML) to include when updating the spam database.
        /// </summary>
        [XmlElement("phone_custom_spam_url")]
        public string PhoneCustomSpamUrl { get; set; }

        /// <summary>
        /// Gets or sets the VirusTotal API key used by URLCheck scans (v3).
        /// </summary>
        [XmlElement("virustotal_api_key")]
        public string VirusTotalApiKey { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether URLCheck should scan URLs with VirusTotal automatically.
        /// </summary>
        [XmlElement("virustotal_auto_scan")]
        public bool VirusTotalAutoScan { get; set; }

        /// <summary>
        /// Gets or sets the calculator history entries (newest first).
        /// </summary>
        [XmlArray("calc_history")]
        [XmlArrayItem("item")]
        public List<CalculatorHistoryEntryModel> CalculatorHistory { get; set; }

        /// <summary>
        /// Gets or sets the persistent named variables of the programmer calculator.
        /// </summary>
        [XmlArray("calc_variables")]
        [XmlArrayItem("variable")]
        public List<CalculatorVariableEntryModel> CalculatorVariables { get; set; }

        /// <summary>
        /// Gets or sets user-defined currency codes and their USD conversion rates for the calculator.
        /// </summary>
        [XmlArray("calc_custom_currency_rates")]
        [XmlArrayItem("currency")]
        public List<CurrencyRateEntryModel> CustomCurrencyRates { get; set; }

        /// <summary>
        /// Gets or sets named custom conversion rates (e.g. electricity kWh, fuel per liter).
        /// </summary>
        [XmlArray("calc_custom_rate_profiles")]
        [XmlArrayItem("profile")]
        public List<CustomRateProfileEntryModel> CustomRateProfiles { get; set; }

        /// <summary>
        /// Gets or sets the photo file format for the Camera tab ("jpg", "png", or "webp").
        /// </summary>
        [XmlElement("camera_photo_format")]
        public string CameraPhotoFormat { get; set; }

        /// <summary>
        /// Gets or sets the photo compression quality percentage (1..100) for the Camera tab.
        /// </summary>
        [XmlElement("camera_photo_quality")]
        public int CameraPhotoQuality { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the front camera lens is selected by default.
        /// </summary>
        [XmlElement("camera_use_front_lens")]
        public bool CameraUseFrontLens { get; set; }

        /// <summary>
        /// Gets or sets the camera flash mode ("auto", "on", "off", "torch").
        /// </summary>
        [XmlElement("camera_flash_mode")]
        public string CameraFlashMode { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether captured photos are automatically saved to the
        /// the anote pic folder on external storage.
        /// </summary>
        [XmlElement("camera_auto_save_gallery")]
        public bool CameraAutoSaveToGallery { get; set; }

        /// <summary>
        /// Gets or sets the preferred video recording resolution ("720" or "1080").
        /// </summary>
        [XmlElement("camera_video_resolution")]
        public string CameraVideoResolution { get; set; }

        /// <summary>
        /// Gets or sets the video encoding bitrate in Mbps for camera recordings.
        /// </summary>
        [XmlElement("camera_video_bitrate_mbps")]
        public int CameraVideoBitrateMbps { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether camera video recordings include microphone audio.
        /// </summary>
        [XmlElement("camera_video_record_audio")]
        public bool CameraVideoRecordAudio { get; set; }

        /// <summary>
        /// Gets or sets the package name or action to execute when swiping the floating button up.
        /// </summary>
        [XmlElement("floating_gesture_swipe_up")]
        public string FloatingGestureSwipeUp { get; set; }

        /// <summary>
        /// Gets or sets the package name or action to execute when swiping the floating button down.
        /// </summary>
        [XmlElement("floating_gesture_swipe_down")]
        public string FloatingGestureSwipeDown { get; set; }

        /// <summary>
        /// Gets or sets the package name or action to execute when swiping the floating button left.
        /// </summary>
        [XmlElement("floating_gesture_swipe_left")]
        public string FloatingGestureSwipeLeft { get; set; }

        /// <summary>
        /// Gets or sets the package name or action to execute when swiping the floating button right.
        /// </summary>
        [XmlElement("floating_gesture_swipe_right")]
        public string FloatingGestureSwipeRight { get; set; }

        /// <summary>
        /// Gets or sets the package name or action to execute when long-pressing the floating button.
        /// </summary>
        [XmlElement("floating_gesture_long_press")]
        public string FloatingGestureLongPress { get; set; }

        /// <summary>
        /// Gets or sets the package name or action to execute when double-clicking the floating button.
        /// </summary>
        [XmlElement("floating_gesture_double_click")]
        public string FloatingGestureDoubleClick { get; set; }

        /// <summary>
        /// Gets or sets the screenshot file format ("jpg", "png", or "webp").
        /// </summary>
        [XmlElement("screenshot_format")]
        public string ScreenshotFormat { get; set; }

        /// <summary>
        /// Gets or sets the screenshot compression quality percentage (1..100).
        /// </summary>
        [XmlElement("screenshot_quality")]
        public int ScreenshotQuality { get; set; }

        /// <summary>
        /// Gets or sets the package name of the preferred screenshot editor app.
        /// Empty means show the system chooser after capture.
        /// </summary>
        [XmlElement("screenshot_editor_package")]
        public string ScreenshotEditorPackageName { get; set; }

        /// <summary>
        /// Gets or sets WebDAV sub-path sessions for the File tab.
        /// </summary>
        [XmlArray("file_path_tabs")]
        [XmlArrayItem("tab")]
        public List<PathTabSessionModel> FilePathTabs { get; set; }

        /// <summary>
        /// Gets or sets the active File path session index.
        /// </summary>
        [XmlElement("file_path_tab_index")]
        public int FilePathTabIndex { get; set; }

        /// <summary>
        /// Gets or sets local folder sessions for the Player tab.
        /// </summary>
        [XmlArray("player_path_tabs")]
        [XmlArrayItem("tab")]
        public List<PathTabSessionModel> PlayerPathTabs { get; set; }

        /// <summary>
        /// Gets or sets the active Player path session index.
        /// </summary>
        [XmlElement("player_path_tab_index")]
        public int PlayerPathTabIndex { get; set; }

        /// <summary>
        /// Gets or sets local folder sessions for the Reader tab.
        /// </summary>
        [XmlArray("reader_path_tabs")]
        [XmlArrayItem("tab")]
        public List<PathTabSessionModel> ReaderPathTabs { get; set; }

        /// <summary>
        /// Gets or sets the active Reader path session index.
        /// </summary>
        [XmlElement("reader_path_tab_index")]
        public int ReaderPathTabIndex { get; set; }

        /// <summary>
        /// Gets or sets the File tab list sort mode (<see cref="FileBrowserSortMode"/> name).
        /// </summary>
        [XmlElement("file_sort_mode")]
        public string FileSortMode { get; set; }

        /// <summary>
        /// Gets or sets the Player tab list sort mode (<see cref="FileBrowserSortMode"/> name).
        /// </summary>
        [XmlElement("player_sort_mode")]
        public string PlayerSortMode { get; set; }

        /// <summary>
        /// Gets or sets the Reader tab list sort mode (<see cref="FileBrowserSortMode"/> name).
        /// </summary>
        [XmlElement("reader_sort_mode")]
        public string ReaderSortMode { get; set; }

        /// <summary>
        /// Gets or sets whether the Reader text editor wraps long lines. Default true.
        /// </summary>
        [XmlElement("reader_editor_word_wrap")]
        public bool ReaderEditorWordWrap { get; set; }

        /// <summary>
        /// Gets or sets the installed custom font file name for the Reader text editor
        /// (empty = system monospace).
        /// </summary>
        [XmlElement("reader_editor_font_file")]
        public string ReaderEditorFontFileName { get; set; }

        /// <summary>
        /// Gets or sets the display name of the Reader text editor font (e.g. family name).
        /// </summary>
        [XmlElement("reader_editor_font_name")]
        public string ReaderEditorFontDisplayName { get; set; }

        /// <summary>Gets or sets additional File tab cloud/WebDAV locations.</summary>
        [XmlArray("cloud_file_locations")]
        [XmlArrayItem("location")]
        public List<CloudFileLocationModel> CloudFileLocations { get; set; }

        /// <summary>
        /// Gets or sets the email address that receives automatic Crash/Error report emails.
        /// Empty disables automatic error emails.
        /// </summary>
        [XmlElement("error_report_email")]
        public string ErrorReportEmail { get; set; }

        /// <summary>Gets or sets a value indicating whether SOCKS5 proxy is enabled.</summary>
        [XmlElement("socks5_enabled")]
        public bool Socks5Enabled { get; set; }

        /// <summary>Gets or sets the SOCKS5 proxy host.</summary>
        [XmlElement("socks5_host")]
        public string Socks5Host { get; set; }

        /// <summary>Gets or sets the SOCKS5 proxy port.</summary>
        [XmlElement("socks5_port")]
        public int Socks5Port { get; set; }

        /// <summary>Gets or sets the optional SOCKS5 username.</summary>
        [XmlElement("socks5_username")]
        public string Socks5Username { get; set; }

        /// <summary>Gets or sets the SOCKS5 password in plain text (not serialized directly).</summary>
        [XmlIgnore]
        public string Socks5Password { get; set; }

        /// <summary>Gets or sets the encrypted SOCKS5 password on device.</summary>
        [XmlElement("socks5_password")]
        public string SerializeableSocks5Password { get; set; }

        /// <summary>Gets a value indicating whether the encrypted SOCKS5 password should be serialized.</summary>
        public bool SerializeableSocks5PasswordSpecified
        {
            get { return !string.IsNullOrEmpty(SerializeableSocks5Password); }
        }

        /// <summary>Gets or sets a value indicating whether Abro AI should use the SOCKS5 proxy.</summary>
        [XmlElement("ai_use_proxy")]
        public bool AiUseProxy { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the local LAN bridge (HTTP/WebSocket server)
        /// should be started automatically when the app starts.
        /// </summary>
        [XmlElement("lan_bridge_enabled")]
        public bool LanBridgeEnabled { get; set; }

        /// <summary>
        /// Gets or sets the TCP port of the LAN bridge. A value of 0 selects a free port.
        /// </summary>
        [XmlElement("lan_bridge_port")]
        public int LanBridgePort { get; set; }

        /// <summary>
        /// Gets or sets the access token which desktop browsers and LAN sync clients must present
        /// to the LAN bridge. If empty, a random token is generated when the bridge starts.
        /// </summary>
        [XmlElement("lan_bridge_access_token")]
        public string LanBridgeAccessToken { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the LAN bridge accepts text from the desktop
        /// and adds it to the clipboard history.
        /// </summary>
        [XmlElement("lan_bridge_allow_writes")]
        public bool LanBridgeAllowWrites { get; set; }

        /// <summary>
        /// Gets or sets the folder used by the manual backup, or an empty string for the default
        /// folder <c>/sdcard/anote/bak</c>.
        /// </summary>
        [XmlElement("manual_backup_folder")]
        public string ManualBackupFolder { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether manual and scheduled backups are written as a
        /// password-encrypted <c>.anotebak</c> archive instead of a readable folder.
        /// </summary>
        [XmlElement("manual_backup_encrypt")]
        public bool ManualBackupEncrypt { get; set; }

        /// <summary>
        /// Gets or sets the backup password in plain text (not serialized directly). It is kept so
        /// a scheduled backup can seal the archive without asking again.
        /// </summary>
        [XmlIgnore]
        public string ManualBackupPassword { get; set; }

        /// <summary>Gets or sets the device-protected backup password.</summary>
        [XmlElement("manual_backup_password")]
        public string SerializeableManualBackupPassword { get; set; }

        /// <summary>Gets a value indicating whether the protected backup password should be serialized.</summary>
        public bool SerializeableManualBackupPasswordSpecified
        {
            get { return !string.IsNullOrEmpty(SerializeableManualBackupPassword); }
        }

        /// <summary>
        /// Gets or sets a value indicating whether local backups are created automatically.
        /// </summary>
        [XmlElement("manual_backup_schedule")]
        public bool ManualBackupScheduleEnabled { get; set; }

        /// <summary>
        /// Gets or sets how many hours to wait between scheduled backups. Values below 1 are
        /// treated as 24 hours.
        /// </summary>
        [XmlElement("manual_backup_interval_hours")]
        public int ManualBackupIntervalHours { get; set; }

        /// <summary>
        /// Gets or sets how many timestamped backups to keep in the backup folder.
        /// Zero keeps every backup.
        /// </summary>
        [XmlElement("manual_backup_retention")]
        public int ManualBackupRetentionCount { get; set; }

        /// <inheritdoc/>
        [XmlIgnore]
        public bool HasSocks5Config =>
            !string.IsNullOrWhiteSpace(Socks5Host)
            && Socks5Port > 0
            && Socks5Port <= 65535;

        /// <summary>
        /// Gets a value indicating whether a cloud storage is set.
        /// </summary>
        public bool HasCloudStorageClient
        {
            get { return Credentials?.CloudStorageId != null; }
        }

        /// <summary>
        /// Gets a value indicating whether at least one transfercode is set.
        /// </summary>
        public bool HasTransferCode
        {
            get { return !string.IsNullOrWhiteSpace(TransferCode); }
        }

        /// <summary>
        /// Gets or sets a temporary list of selected tags which are used for filtering.
        /// </summary>
        [XmlElement("filter_tags")]
        public List<string> FilterTags
        {
            get { return _filterTags ?? (_filterTags = new List<string>()); }
            set { _filterTags = value; }
        }

        /// <summary>
        /// Gets or sets a list of stored startup notification triggers.
        /// </summary>
        [XmlArray("notification_triggers")]
        [XmlArrayItem("notification_trigger")]
        public List<NotificationTriggerModel> NotificationTriggers
        {
            get { return _notificationTriggers ?? (_notificationTriggers = new List<NotificationTriggerModel>()); }
            set { _notificationTriggers = value; }
        }

        /// <summary>
        /// Gets or sets local module-to-module automation rules (device settings only).
        /// </summary>
        [XmlArray("automation_rules")]
        [XmlArrayItem("rule")]
        public List<AutomationRuleModel> AutomationRules
        {
            get { return _automationRules ?? (_automationRules = new List<AutomationRuleModel>()); }
            set { _automationRules = value; }
        }

        /// <summary>
        /// Gets or sets the newest automation runs (the engine keeps 20).
        /// </summary>
        [XmlArray("automation_run_log")]
        [XmlArrayItem("run")]
        public List<AutomationRuleRunModel> AutomationRunLog
        {
            get { return _automationRunLog ?? (_automationRunLog = new List<AutomationRuleRunModel>()); }
            set { _automationRunLog = value; }
        }

        /// <summary>
        /// Gets or sets keys of agenda triggers that already fired, so a repeating check does not run them again.
        /// </summary>
        [XmlArray("automation_fire_keys")]
        [XmlArrayItem("key")]
        public List<string> AutomationFireKeys
        {
            get { return _automationFireKeys ?? (_automationFireKeys = new List<string>()); }
            set { _automationFireKeys = value; }
        }

        /// <summary>
        /// Gets or sets a value indicating whether a daily local notification lists today's agenda.
        /// </summary>
        [XmlElement("agenda_daily_notification")]
        public bool AgendaDailyNotificationEnabled { get; set; }

        /// <summary>
        /// Gets or sets the local hour (0-23) of the daily agenda notification.
        /// </summary>
        [XmlElement("agenda_notification_hour")]
        public int AgendaNotificationHour { get; set; }

        /// <summary>
        /// Gets or sets user-defined note templates. Built-in templates are not stored here.
        /// </summary>
        [XmlArray("custom_note_templates")]
        [XmlArrayItem("template")]
        public List<CustomNoteTemplateModel> CustomNoteTemplates
        {
            get { return _customNoteTemplates ?? (_customNoteTemplates = new List<CustomNoteTemplateModel>()); }
            set { _customNoteTemplates = value; }
        }

        /// <summary>
        /// Gets or sets the currently active note filter.
        /// </summary>
        [XmlIgnore]
        public string Filter { get; set; }

        /// <summary>
        /// Gets or sets the layout mode for the notes tab.
        /// </summary>
        [XmlElement("notes_view_mode")]
        public NotesRepositoryViewMode NotesViewMode { get; set; }

        /// <summary>
        /// Gets or sets an optional status filter for the notes tab (empty = all).
        /// </summary>
        [XmlElement("notes_filter_status")]
        public string NotesFilterStatus { get; set; }

        /// <summary>
        /// Gets or sets an optional priority filter for the notes tab (<see cref="NoteMetadata.FilterPriorityAny"/> = all).
        /// </summary>
        [XmlElement("notes_filter_priority")]
        public int NotesFilterPriority { get; set; } = NoteMetadata.FilterPriorityAny;

        public bool NotesFilterPrioritySpecified { get { return NotesFilterPriority != NoteMetadata.FilterPriorityAny; } }

        /// <summary>
        /// Gets or sets a value indicating whether only overdue notes are shown.
        /// </summary>
        [XmlElement("notes_filter_overdue")]
        public bool NotesFilterOverdueOnly { get; set; }

        /// <summary>
        /// Gets or sets the visual order of main view tab buttons as stable tab indices.
        /// Empty or null means use <see cref="GetDefaultMainTabOrder"/>.
        /// </summary>
        [XmlArray("main_tab_order")]
        [XmlArrayItem("tab_index")]
        public List<int> MainTabOrder
        {
            get { return _mainTabOrder; }
            set { _mainTabOrder = value; }
        }

        /// <summary>
        /// Gets or sets stable tab indices that are hidden from the main view tab bar.
        /// The Notes tab (0) is always kept visible.
        /// </summary>
        [XmlArray("hidden_main_tabs")]
        [XmlArrayItem("tab_index")]
        public List<int> HiddenMainTabs
        {
            get { return _hiddenMainTabs ?? (_hiddenMainTabs = new List<int>()); }
            set { _hiddenMainTabs = value; }
        }

        /// <summary>
        /// Gets a value indicating whether the given tab index may be hidden by the user.
        /// Notes (0) is always kept visible so the user cannot hide all tabs.
        /// </summary>
        public static bool CanHideMainTab(int tabIndex)
        {
            return tabIndex != 0 && MainViewTabCatalog.TryGetTab(tabIndex, out _);
        }

        /// <summary>
        /// Gets a value indicating whether the given tab index is currently hidden.
        /// </summary>
        public bool IsMainTabHidden(int tabIndex)
        {
            return CanHideMainTab(tabIndex)
                && _hiddenMainTabs != null
                && _hiddenMainTabs.Contains(tabIndex);
        }

        /// <summary>
        /// Gets the visible main view tabs in effective display order.
        /// </summary>
        public List<int> GetVisibleMainTabOrder()
        {
            List<int> order = GetEffectiveMainTabOrder();
            var visible = new List<int>(order.Count);
            foreach (int tabIndex in order)
            {
                if (!IsMainTabHidden(tabIndex))
                    visible.Add(tabIndex);
            }
            return visible;
        }

        /// <summary>
        /// Gets the hardcoded default visual order of main view tab buttons.
        /// </summary>
        /// <returns>Stable tab indices in default order.</returns>
        public static List<int> GetDefaultMainTabOrder()
        {
            var result = new List<int>(MainViewTabCatalog.TabCount);
            foreach (MainViewTabCatalog.TabDescriptor tab in MainViewTabCatalog.AllTabs)
                result.Add(tab.Index);
            return result;
        }

        /// <summary>
        /// Gets the configured main tab order if valid, otherwise the default order.
        /// </summary>
        /// <returns>Stable tab indices in effective display order.</returns>
        public List<int> GetEffectiveMainTabOrder()
        {
            List<int> order = IsValidMainTabOrder(MainTabOrder)
                ? new List<int>(MainTabOrder)
                : GetDefaultMainTabOrder();
            return PinVoiceTabFirst(order);
        }

        /// <summary>
        /// Keeps the Voice tab pinned as the first main-view tab.
        /// </summary>
        internal static List<int> PinVoiceTabFirst(List<int> order)
        {
            const int voiceTab = 20;
            if (order == null)
                return order;

            order.Remove(voiceTab);
            if (MainViewTabCatalog.TryGetTab(voiceTab, out _))
                order.Insert(0, voiceTab);
            return order;
        }

        /// <summary>
        /// Gets a value indicating whether <paramref name="order"/> is a complete permutation of all main tabs.
        /// </summary>
        internal static bool IsValidMainTabOrder(IList<int> order)
        {
            if (order == null || order.Count != MainViewTabCatalog.TabCount)
                return false;

            var seen = new HashSet<int>();
            foreach (int tabIndex in order)
            {
                if (!MainViewTabCatalog.TryGetTab(tabIndex, out _))
                    return false;
                if (!seen.Add(tabIndex))
                    return false;
            }

            return seen.Count == MainViewTabCatalog.TabCount;
        }
    }

    /// <summary>
    /// A single persisted calculator history entry.
    /// </summary>
    public class CalculatorHistoryEntryModel
    {
        /// <summary>Gets or sets the evaluated expression.</summary>
        [XmlElement("expression")]
        public string Expression { get; set; }

        /// <summary>Gets or sets the formatted result.</summary>
        [XmlElement("result")]
        public string Result { get; set; }
    }

    /// <summary>
    /// A persistent named variable of the programmer calculator.
    /// </summary>
    public class CalculatorVariableEntryModel
    {
        /// <summary>Gets or sets the lower case variable name.</summary>
        [XmlAttribute("name")]
        public string Name { get; set; }

        /// <summary>Gets or sets the numeric value.</summary>
        [XmlAttribute("value")]
        public double Value { get; set; }
    }

    /// <summary>
    /// A user-defined currency and its approximate USD rate for offline calculator conversion.
    /// </summary>
    public class CurrencyRateEntryModel
    {
        /// <summary>Gets or sets the three-letter or custom currency code.</summary>
        [XmlAttribute("code")]
        public string Code { get; set; }

        /// <summary>Gets or sets how many USD one unit of this currency is worth.</summary>
        [XmlAttribute("usd_rate")]
        public double UsdRate { get; set; }
    }

    /// <summary>
    /// A named custom unit conversion (base label, quote label, multiply factor).
    /// </summary>
    public class CustomRateProfileEntryModel
    {
        /// <summary>Gets or sets the stable profile id.</summary>
        [XmlAttribute("id")]
        public string Id { get; set; }

        /// <summary>Gets or sets the display name.</summary>
        [XmlAttribute("name")]
        public string Name { get; set; }

        /// <summary>Gets or sets the label for the input unit (e.g. kWh).</summary>
        [XmlElement("base_label")]
        public string BaseLabel { get; set; }

        /// <summary>Gets or sets the label for the output unit (e.g. USD).</summary>
        [XmlElement("quote_label")]
        public string QuoteLabel { get; set; }

        /// <summary>Gets or sets multiply factor from base to quote.</summary>
        [XmlAttribute("rate")]
        public double Rate { get; set; }
    }
}
