// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Crypto;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// View model for the Password vault tab.
    /// </summary>
    public class PasswordViewModel : ViewModelBase
    {
        private readonly IPasswordVaultService _vaultService;
        private readonly IPasswordVaultSyncService _vaultSyncService;
        private readonly ILanguageService _languageService;
        private readonly IClipboardService _clipboardService;
        private readonly IFilePickerService _filePickerService;
        private readonly IFeedbackService _feedbackService;
        private readonly INativeBrowserService _browserService;
        private readonly IBiometricUnlockService _biometric;
        private readonly IQrService _qrService;
        private readonly IFolderPickerService _folderPickerService;

        private string _filter;
        private List<PasswordEntryItemViewModel> _entries = new List<PasswordEntryItemViewModel>();
        private Guid? _editingEntryId;
        private SecureString _masterPassword;
        private SecureString _masterPasswordConfirmation;
        private SecureString _pin;
        private SecureString _pinConfirmation;
        private string _errorText;
        private bool _showPinSetup;
        private bool _showPassword;
        private string _draftName;
        private string _draftUsername;
        private string _draftPassword;
        private string _draftUris;
        private string _draftNotes;
        private string _draftTotpSecret;
        private DateTime _totpTick = DateTime.UtcNow;
        private bool _rememberWithBiometric;
        private bool _biometricAutoPrompted;

        /// <summary>
        /// Initializes a new instance of the <see cref="PasswordViewModel"/> class.
        /// </summary>
        public PasswordViewModel(
            IPasswordVaultService vaultService,
            ILanguageService languageService,
            IClipboardService clipboardService,
            IFilePickerService filePickerService,
            IFeedbackService feedbackService,
            INativeBrowserService browserService,
            IPasswordVaultSyncService vaultSyncService = null,
            IBiometricUnlockService biometricUnlock = null,
            IQrService qrService = null,
            IFolderPickerService folderPickerService = null)
        {
            _vaultService = vaultService;
            _vaultSyncService = vaultSyncService;
            _languageService = languageService;
            _clipboardService = clipboardService;
            _filePickerService = filePickerService;
            _feedbackService = feedbackService;
            _browserService = browserService;
            _biometric = biometricUnlock;
            _qrService = qrService;
            _folderPickerService = folderPickerService;

            CreateVaultCommand = new AsyncRelayCommand(CreateVaultAsync);
            UnlockMasterCommand = new AsyncRelayCommand(UnlockMasterAsync);
            UnlockPinCommand = new AsyncRelayCommand(UnlockPinAsync);
            UnlockBiometricCommand = new AsyncRelayCommand(() => UnlockWithBiometricAsync(false));
            ToggleVaultBiometricCommand = new AsyncRelayCommand(ToggleVaultBiometricAsync);
            LockCommand = new RelayCommand(LockVault);
            SetPinCommand = new RelayCommand(SetPin);
            ClearPinCommand = new RelayCommand(ClearPin);
            ShowPinSetupCommand = new RelayCommand(() => { ShowPinSetup = true; ErrorText = null; });
            CancelPinSetupCommand = new RelayCommand(() => { ShowPinSetup = false; Pin = null; PinConfirmation = null; });
            AddCommand = new RelayCommand(Add);
            DeleteCommand = new RelayCommand<PasswordEntryItemViewModel>(Delete);
            StartEditCommand = new RelayCommand<PasswordEntryItemViewModel>(StartEdit);
            SaveEntryCommand = new RelayCommand(SaveEntry);
            CancelEditCommand = new RelayCommand(CancelEdit);
            CopyUsernameCommand = new AsyncRelayCommand<PasswordEntryItemViewModel>(CopyUsername);
            CopyPasswordCommand = new AsyncRelayCommand<PasswordEntryItemViewModel>(CopyPassword);
            CopyTotpCommand = new AsyncRelayCommand<PasswordEntryItemViewModel>(CopyTotp);
            ImportCommand = new AsyncRelayCommand(ImportAsync);
            ScanTotpCommand = new AsyncRelayCommand(ScanTotpAsync);
            ExportBitwardenJsonCommand = new AsyncRelayCommand(ExportBitwardenJsonAsync);
            ExportEncryptedVaultCommand = new AsyncRelayCommand(ExportEncryptedVaultAsync);
            OpenAutofillSettingsCommand = new RelayCommand(OpenAutofillSettings);
            TickTotpCommand = new RelayCommand(TickTotp);

            // Vault service is a singleton; after page reload the vault may already be unlocked
            // while this view-model's list cache is still empty.
            if (_vaultService.IsUnlocked)
                Reload();
        }

        public ICommand CreateVaultCommand { get; }
        public ICommand UnlockMasterCommand { get; }
        public ICommand UnlockPinCommand { get; }
        public ICommand UnlockBiometricCommand { get; }
        public ICommand ToggleVaultBiometricCommand { get; }
        public ICommand LockCommand { get; }
        public ICommand SetPinCommand { get; }
        public ICommand ClearPinCommand { get; }
        public ICommand ShowPinSetupCommand { get; }
        public ICommand CancelPinSetupCommand { get; }
        public ICommand AddCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand StartEditCommand { get; }
        public ICommand SaveEntryCommand { get; }
        public ICommand CancelEditCommand { get; }
        public ICommand CopyUsernameCommand { get; }
        public ICommand CopyPasswordCommand { get; }
        public ICommand CopyTotpCommand { get; }
        public ICommand ImportCommand { get; }
        public ICommand ScanTotpCommand { get; }
        public ICommand ExportBitwardenJsonCommand { get; }
        public ICommand ExportEncryptedVaultCommand { get; }
        public ICommand OpenAutofillSettingsCommand { get; }
        public ICommand TickTotpCommand { get; }

        public bool VaultExists => _vaultService.VaultExists;
        public bool IsUnlocked => _vaultService.IsUnlocked;
        public bool HasPin => _vaultService.HasPin;
        public bool NeedsSetup => !VaultExists;
        public bool NeedsUnlock => VaultExists && !IsUnlocked;

        /// <summary>Gets a value indicating whether the camera can scan a TOTP QR code into the editor.</summary>
        public bool CanScanTotp => _qrService != null && _qrService.IsScanSupported;

        /// <summary>Gets a value indicating whether a biometric wrap can be created right now.</summary>
        public bool BiometricCanEnroll => _biometric != null && _biometric.CanEnroll;

        /// <summary>Gets a value indicating whether the device has biometric hardware but nothing enrolled.</summary>
        public bool BiometricNeedsEnrollment => _biometric != null && _biometric.Availability == BiometricAvailability.NoneEnrolled;

        /// <summary>Gets a value indicating whether the vault master password is wrapped for biometrics.</summary>
        public bool HasVaultBiometric => _biometric != null && _biometric.HasVaultSecret;

        /// <summary>Gets a value indicating whether the unlocked toolbar should offer biometric setup.</summary>
        public bool ShowBiometricToggle => HasVaultBiometric || BiometricCanEnroll;

        /// <summary>Gets or sets whether the next successful password unlock should enroll biometrics.</summary>
        public bool RememberWithBiometric
        {
            get => _rememberWithBiometric;
            set => SetProperty(ref _rememberWithBiometric, value);
        }

        public SecureString MasterPassword
        {
            get => _masterPassword;
            set
            {
                _masterPassword?.Clear();
                _masterPassword = value;
            }
        }

        public SecureString MasterPasswordConfirmation
        {
            get => _masterPasswordConfirmation;
            set
            {
                _masterPasswordConfirmation?.Clear();
                _masterPasswordConfirmation = value;
            }
        }

        public SecureString Pin
        {
            get => _pin;
            set
            {
                _pin?.Clear();
                _pin = value;
            }
        }

        public SecureString PinConfirmation
        {
            get => _pinConfirmation;
            set
            {
                _pinConfirmation?.Clear();
                _pinConfirmation = value;
            }
        }

        public string ErrorText
        {
            get => _errorText;
            set => SetProperty(ref _errorText, value);
        }

        public bool ShowPinSetup
        {
            get => _showPinSetup;
            set => SetProperty(ref _showPinSetup, value);
        }

        public bool ShowPassword
        {
            get => _showPassword;
            set => SetProperty(ref _showPassword, value);
        }

        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value))
                    NotifyList();
            }
        }

        /// <summary>
        /// Gets the filtered entry list. Always materializes a <see cref="List{T}"/> so Blazor
        /// <c>Virtualize</c> (which requires <see cref="ICollection{T}"/>) can bind to it.
        /// </summary>
        public List<PasswordEntryItemViewModel> FilteredEntries
        {
            get
            {
                string query = _filter?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(query))
                    return _entries;
                return _entries.Where(e => e.Matches(query)).ToList();
            }
        }

        public bool IsEmpty => IsUnlocked && _entries.Count == 0;
        public bool HasNoMatches => IsUnlocked && !IsEmpty && FilteredEntries.Count == 0;

        public string CountText
        {
            get
            {
                if (!IsUnlocked)
                    return string.Empty;
                if (!string.IsNullOrWhiteSpace(_filter))
                    return _languageService.LoadTextFmt("password_count_filtered", FilteredEntries.Count, _entries.Count);
                return _languageService.LoadTextFmt("password_count", _entries.Count);
            }
        }

        public Guid? EditingEntryId
        {
            get => _editingEntryId;
            private set
            {
                if (SetProperty(ref _editingEntryId, value))
                    OnPropertyChanged(nameof(IsEditing));
            }
        }

        public bool IsEditing => _editingEntryId != null;

        public string DraftName
        {
            get => _draftName;
            set => SetProperty(ref _draftName, value);
        }

        public string DraftUsername
        {
            get => _draftUsername;
            set => SetProperty(ref _draftUsername, value);
        }

        public string DraftPassword
        {
            get => _draftPassword;
            set => SetProperty(ref _draftPassword, value);
        }

        public string DraftUris
        {
            get => _draftUris;
            set => SetProperty(ref _draftUris, value);
        }

        public string DraftNotes
        {
            get => _draftNotes;
            set => SetProperty(ref _draftNotes, value);
        }

        public string DraftTotpSecret
        {
            get => _draftTotpSecret;
            set => SetProperty(ref _draftTotpSecret, value);
        }

        public bool IsEditingOf(PasswordEntryItemViewModel entry)
        {
            return entry != null && _editingEntryId == entry.Id;
        }

        public void RefreshState()
        {
            OnPropertyChanged(
                nameof(VaultExists),
                nameof(IsUnlocked),
                nameof(HasPin),
                nameof(NeedsSetup),
                nameof(NeedsUnlock),
                nameof(BiometricCanEnroll),
                nameof(BiometricNeedsEnrollment),
                nameof(HasVaultBiometric),
                nameof(ShowBiometricToggle),
                nameof(IsEmpty),
                nameof(HasNoMatches),
                nameof(CountText),
                nameof(FilteredEntries));
        }

        public void Reload()
        {
            if (!_vaultService.IsUnlocked || _vaultService.Vault == null)
            {
                _entries = new List<PasswordEntryItemViewModel>();
            }
            else
            {
                _entries = _vaultService.Vault.Entries
                    .OrderBy(e => e.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .Select(e => new PasswordEntryItemViewModel(e, () => _totpTick))
                    .ToList();
            }
            NotifyList();
            RefreshState();
        }

        /// <summary>
        /// Reloads the list when the singleton vault already has entries that are missing from the
        /// view-model cache (e.g. after Blazor page recreation during a file-picker resume).
        /// </summary>
        public void EnsureLoaded()
        {
            if (!_vaultService.IsUnlocked || _vaultService.Vault == null)
            {
                if (_entries.Count > 0)
                    Reload();
                return;
            }

            int serviceCount = _vaultService.Vault.Entries.Count;
            if (_entries.Count != serviceCount)
                Reload();
        }

        private void NotifyList()
        {
            OnPropertyChanged(nameof(FilteredEntries), nameof(IsEmpty), nameof(HasNoMatches), nameof(CountText));
        }

        private async Task CreateVaultAsync()
        {
            ErrorText = null;
            if (MasterPassword == null || MasterPassword.Length < 5)
            {
                ErrorText = _languageService["password_short_error"];
                return;
            }
            if (!MasterPassword.AreEqual(MasterPasswordConfirmation))
            {
                ErrorText = _languageService["password_confirmation_error"];
                return;
            }
            if (!_vaultService.CreateVault(MasterPassword))
            {
                ErrorText = _languageService["password_vault_create_failed"];
                return;
            }
            await MaybeEnrollVaultAsync(MasterPassword);
            QueueVaultSync();
            ClearUnlockFields();
            Reload();
            _feedbackService.ShowToast(_languageService["password_vault_created"]);
        }

        private async Task UnlockMasterAsync()
        {
            ErrorText = null;
            if (MasterPassword == null || MasterPassword.Length < 1)
            {
                ErrorText = _languageService["password_required"];
                return;
            }
            if (!_vaultService.UnlockWithMaster(MasterPassword))
            {
                ErrorText = _languageService["password_wrong_error"];
                return;
            }
            await MaybeEnrollVaultAsync(MasterPassword);
            ClearUnlockFields();
            Reload();
        }

        private async Task UnlockPinAsync()
        {
            ErrorText = null;
            if (Pin == null || Pin.Length < 5)
            {
                ErrorText = _languageService["password_pin_short"];
                return;
            }
            if (!_vaultService.UnlockWithPin(Pin))
            {
                ErrorText = _languageService["password_pin_wrong"];
                return;
            }
            if (RememberWithBiometric && _vaultService.TryCopyMasterPassword(out SecureString masterPassword))
            {
                try
                {
                    await MaybeEnrollVaultAsync(masterPassword);
                }
                finally
                {
                    masterPassword.Dispose();
                }
            }
            ClearUnlockFields();
            Reload();
        }

        /// <summary>
        /// Prompts for a biometric when the unlock screen is shown and a wrap already exists.
        /// Staying on the tab after locking does not prompt again until the tab is opened anew.
        /// </summary>
        public async Task TryAutoUnlockAsync()
        {
            if (_biometricAutoPrompted || !NeedsUnlock || !HasVaultBiometric || !BiometricCanEnroll)
                return;
            _biometricAutoPrompted = true;
            await UnlockWithBiometricAsync(true);
        }

        /// <summary>Prompts for a biometric and unlocks the vault when the wrap is still valid.</summary>
        public async Task UnlockWithBiometricAsync(bool quietCancel)
        {
            if (_biometric == null || !NeedsUnlock || !HasVaultBiometric)
                return;

            BiometricAuthStatus status = await _biometric.TryUnlockVaultAsync(BiometricPrompts.Unlock(_languageService));
            if (_vaultService.IsUnlocked)
            {
                ClearUnlockFields();
                Reload();
                return;
            }

            NotifyBiometricState();
            if (quietCancel && (status == BiometricAuthStatus.Cancelled || status == BiometricAuthStatus.Unavailable))
                return;
            if (status == BiometricAuthStatus.Cancelled)
                return;
            ErrorText = BiometricStatusText(status);
        }

        /// <summary>Turns biometric vault unlock on or off. Enabling uses the in-memory master password.</summary>
        public async Task ToggleVaultBiometricAsync()
        {
            if (_biometric == null)
                return;
            if (HasVaultBiometric)
            {
                _biometric.DisableVault();
                _feedbackService.ShowToast(_languageService["biometric_disabled"]);
                NotifyBiometricState();
                return;
            }
            if (!BiometricCanEnroll || !_vaultService.TryCopyMasterPassword(out SecureString masterPassword))
                return;
            try
            {
                BiometricAuthStatus status = await _biometric.EnableVaultAsync(masterPassword, BiometricPrompts.Enroll(_languageService));
                ShowEnrollResult(status);
            }
            finally
            {
                masterPassword.Dispose();
                NotifyBiometricState();
            }
        }

        private async Task MaybeEnrollVaultAsync(SecureString masterPassword)
        {
            if (!RememberWithBiometric || !BiometricCanEnroll || HasVaultBiometric || masterPassword == null)
                return;
            BiometricAuthStatus status = await _biometric.EnableVaultAsync(masterPassword, BiometricPrompts.Enroll(_languageService));
            ShowEnrollResult(status);
            NotifyBiometricState();
        }

        private void ShowEnrollResult(BiometricAuthStatus status)
        {
            if (status == BiometricAuthStatus.Success)
                _feedbackService.ShowToast(_languageService["biometric_enabled"]);
            else if (status != BiometricAuthStatus.Cancelled && status != BiometricAuthStatus.Unavailable)
                _feedbackService.ShowToast(_languageService["biometric_enable_failed"]);
        }

        private string BiometricStatusText(BiometricAuthStatus status)
        {
            switch (status)
            {
                case BiometricAuthStatus.Lockout:
                    return _languageService["biometric_lockout"];
                case BiometricAuthStatus.KeyInvalidated:
                    return _languageService["biometric_changed"];
                case BiometricAuthStatus.SecretRejected:
                    return _languageService["biometric_stale"];
                case BiometricAuthStatus.Unavailable:
                    return _languageService["biometric_unavailable"];
                default:
                    return _languageService["biometric_failed"];
            }
        }

        private void NotifyBiometricState()
        {
            OnPropertyChanged(
                nameof(BiometricCanEnroll),
                nameof(BiometricNeedsEnrollment),
                nameof(HasVaultBiometric),
                nameof(ShowBiometricToggle));
        }

        private void LockVault()
        {
            CancelEdit();
            _vaultService.Lock();
            ShowPinSetup = false;
            _biometricAutoPrompted = false;
            Reload();
        }

        private void SetPin()
        {
            ErrorText = null;
            if (!_vaultService.IsUnlocked)
                return;
            if (Pin == null || Pin.Length < 5)
            {
                ErrorText = _languageService["password_pin_short"];
                return;
            }
            if (!Pin.AreEqual(PinConfirmation))
            {
                ErrorText = _languageService["password_pin_confirm_error"];
                return;
            }
            if (!_vaultService.SetPin(Pin))
            {
                ErrorText = _languageService["password_pin_set_failed"];
                return;
            }
            Pin = null;
            PinConfirmation = null;
            ShowPinSetup = false;
            RefreshState();
            _feedbackService.ShowToast(_languageService["password_pin_set"]);
        }

        private void ClearPin()
        {
            _vaultService.ClearPin();
            ShowPinSetup = false;
            RefreshState();
            _feedbackService.ShowToast(_languageService["password_pin_cleared"]);
        }

        private void Add()
        {
            if (!_vaultService.IsUnlocked)
                return;
            var entry = new PasswordEntryModel { Name = string.Empty };
            _vaultService.Vault.Entries.Add(entry);
            if (_vaultService.Save())
                QueueVaultSync();
            Reload();
            StartEdit(_entries.FirstOrDefault(e => e.Id == entry.Id));
        }

        private void Delete(PasswordEntryItemViewModel item)
        {
            if (!_vaultService.IsUnlocked || item == null)
                return;
            var model = _vaultService.Vault.FindById(item.Id);
            if (model == null)
                return;
            _vaultService.Vault.Entries.Remove(model);
            if (_vaultService.Save())
                QueueVaultSync();
            if (_editingEntryId == item.Id)
                CancelEdit();
            Reload();
        }

        private void StartEdit(PasswordEntryItemViewModel item)
        {
            if (item == null)
                return;
            EditingEntryId = item.Id;
            DraftName = item.Name;
            DraftUsername = item.Username;
            DraftPassword = item.Password;
            DraftUris = string.Join("\n", item.Uris);
            DraftNotes = item.Notes;
            DraftTotpSecret = item.TotpSecret;
            ShowPassword = false;
        }

        private void SaveEntry()
        {
            if (!_vaultService.IsUnlocked || _editingEntryId == null)
                return;
            var model = _vaultService.Vault.FindById(_editingEntryId.Value);
            if (model == null)
                return;
            model.Name = DraftName?.Trim();
            model.Username = DraftUsername?.Trim();
            model.Password = DraftPassword;
            model.Notes = DraftNotes;
            model.TotpSecret = string.IsNullOrWhiteSpace(DraftTotpSecret) ? null : DraftTotpSecret.Trim();
            model.Uris.Clear();
            if (!string.IsNullOrWhiteSpace(DraftUris))
            {
                foreach (string line in DraftUris.Replace("\r\n", "\n").Split('\n'))
                {
                    string uri = line.Trim();
                    if (!string.IsNullOrEmpty(uri))
                        model.Uris.Add(uri);
                }
            }
            if (!string.IsNullOrEmpty(model.TotpSecret) &&
                TotpService.TryParseSecret(model.TotpSecret, out _, out int period, out int digits))
            {
                model.TotpPeriod = period;
                model.TotpDigits = digits;
            }
            model.RefreshModifiedAt();
            if (_vaultService.Save())
                QueueVaultSync();
            CancelEdit();
            Reload();
        }

        private void CancelEdit()
        {
            EditingEntryId = null;
            DraftName = DraftUsername = DraftPassword = DraftUris = DraftNotes = DraftTotpSecret = null;
        }

        private async Task CopyUsername(PasswordEntryItemViewModel item)
        {
            if (item == null || string.IsNullOrEmpty(item.Username))
                return;
            await _clipboardService.SetTextAsync(item.Username);
            _feedbackService.ShowToast(_languageService["password_copied_username"]);
        }

        private async Task CopyPassword(PasswordEntryItemViewModel item)
        {
            if (item == null || string.IsNullOrEmpty(item.Password))
                return;
            await _clipboardService.SetTextAsync(item.Password);
            _feedbackService.ShowToast(_languageService["password_copied_password"]);
        }

        private async Task CopyTotp(PasswordEntryItemViewModel item)
        {
            if (item == null)
                return;
            string code = item.TotpCode;
            if (string.IsNullOrEmpty(code))
                return;
            await _clipboardService.SetTextAsync(code);
            _feedbackService.ShowToast(_languageService["password_copied_totp"]);
        }

        private async Task ImportAsync()
        {
            if (!_vaultService.IsUnlocked)
                return;
            try
            {
                // Prefer JSON so Android's document picker surfaces Bitwarden exports reliably.
                bool picked = await _filePickerService.PickFile(new[] { ".json", ".csv", ".txt" }, "application/json");
                if (!picked)
                    picked = await _filePickerService.PickFile(new[] { ".json", ".csv", ".txt" }, "*/*");
                if (!picked)
                    return;
                byte[] content = await _filePickerService.ReadPickedFile();
                string text = (content == null) ? string.Empty : System.Text.Encoding.UTF8.GetString(content);
                // Strip UTF-8 BOM if present (common in desktop exports).
                if (!string.IsNullOrEmpty(text) && text[0] == '\uFEFF')
                    text = text.Substring(1);
                List<PasswordEntryModel> imported = BitwardenImporter.Import(text);
                if (imported == null)
                {
                    if (content != null &&
                        CryptoHeaderPacker.HasMatchingHeader(content, PasswordVaultService.CryptorPackageName, out _))
                    {
                        await RestoreEncryptedVaultAsync(content);
                        return;
                    }
                    _feedbackService.ShowToast(_languageService["password_import_failed"]);
                    return;
                }

                int added = 0;
                foreach (PasswordEntryModel candidate in imported)
                {
                    SanitizeImportedEntry(candidate);
                    ApplyImportedTotp(candidate);
                    bool duplicate = _vaultService.Vault.Entries.Any(e => BitwardenImporter.IsDuplicate(e, candidate));
                    if (duplicate)
                        continue;
                    _vaultService.Vault.Entries.Add(candidate);
                    added++;
                }

                // Refresh the list before the (slow) Argon2 re-encrypt so the UI is not empty
                // while Save runs — and so a page recreation during Save still sees entries via EnsureLoaded.
                Reload();
                _feedbackService.ShowToast(_languageService.LoadTextFmt("password_imported", added));

                AnoteFileLog.Info("Password", "Bitwarden import added " + added + " entries");

                bool saved = await Task.Run(() => _vaultService.Save());
                if (!saved)
                    _feedbackService.ShowToast(_languageService["password_import_save_failed"]);
                else
                {
                    EnsureLoaded();
                    QueueVaultSync();
                }
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Password", "Bitwarden import failed", ex);
                _feedbackService.ShowToast(_languageService["password_import_failed"]);
            }
        }

        /// <summary>
        /// Opens the camera and fills the login being edited from an otpauth:// QR code.
        /// </summary>
        public async Task ScanTotpAsync()
        {
            if (!_vaultService.IsUnlocked || _editingEntryId == null || _qrService == null || !_qrService.IsScanSupported)
                return;
            if (!await EnsureCameraAsync())
                return;

            string text;
            try
            {
                text = await _qrService.ScanQrAsync();
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Password", "TOTP QR scan failed", ex);
                _feedbackService.ShowToast(_languageService["password_scan_totp_failed"], FeedbackSeverity.Error);
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
                return;

            text = text.Trim();
            if (text.StartsWith("otpauth://hotp", StringComparison.OrdinalIgnoreCase) ||
                !TotpService.TryParseOtpAuth(text, out OtpAuthParseResult parsed))
            {
                _feedbackService.ShowToast(_languageService["password_scan_totp_failed"], FeedbackSeverity.Warning);
                return;
            }

            DraftTotpSecret = TotpService.ToStoredSecret(parsed);
            if (string.IsNullOrWhiteSpace(DraftName) && !string.IsNullOrWhiteSpace(parsed.Issuer))
                DraftName = parsed.Issuer;
            if (string.IsNullOrWhiteSpace(DraftUsername) && !string.IsNullOrWhiteSpace(parsed.Account))
                DraftUsername = parsed.Account;

            try
            {
                _qrService.Vibrate();
            }
            catch (Exception)
            {
            }

            string algorithm = parsed.Algorithm ?? "SHA1";
            bool supported =
                string.Equals(algorithm, "SHA1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(algorithm, "SHA256", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(algorithm, "SHA512", StringComparison.OrdinalIgnoreCase);
            if (!supported)
                _feedbackService.ShowToast(_languageService["password_scan_totp_algorithm"], FeedbackSeverity.Warning);
            else
                _feedbackService.ShowToast(_languageService["password_scan_totp_ok"], FeedbackSeverity.Success);
        }

        /// <summary>
        /// Writes an unencrypted Bitwarden JSON file the vault can import again.
        /// </summary>
        public async Task ExportBitwardenJsonAsync()
        {
            if (!_vaultService.IsUnlocked || _vaultService.Vault == null)
                return;
            if (_vaultService.Vault.Entries.Count == 0)
            {
                _feedbackService.ShowToast(_languageService["password_export_empty"]);
                return;
            }
            if (_folderPickerService == null)
            {
                _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
                return;
            }

            MessageBoxResult answer = await _feedbackService.ShowMessageAsync(
                _languageService["password_export_json_warning"],
                _languageService["password_export_json_title"],
                MessageBoxButtons.ContinueCancel,
                true);
            if (answer != MessageBoxResult.Continue)
                return;

            try
            {
                string json = BitwardenImporter.ExportJson(_vaultService.Vault.Entries);
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                if (!await _folderPickerService.PickFolder())
                    return;
                string fileName = "anote-bitwarden-" + ExportStamp() + ".json";
                bool saved = await _folderPickerService.TrySaveFileToPickedFolder(fileName, bytes);
                if (!saved)
                {
                    _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
                    return;
                }
                AnoteFileLog.Info("Password", "Exported Bitwarden JSON (" + _vaultService.Vault.Entries.Count + ")");
                _feedbackService.ShowToast(
                    _languageService.LoadTextFmt("password_export_json_done", _vaultService.Vault.Entries.Count),
                    FeedbackSeverity.Success);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Password", "Bitwarden JSON export failed", ex);
                _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
            }
        }

        /// <summary>
        /// Writes the vault file as it is stored on disk (encrypted with the master password).
        /// </summary>
        public async Task ExportEncryptedVaultAsync()
        {
            if (!_vaultService.IsUnlocked)
                return;
            if (_folderPickerService == null)
            {
                _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
                return;
            }

            try
            {
                // Export the vault file already on disk. Saving again would mint a new ciphertext
                // and bump ModifiedAt, which can lose a newer remote vault on the next sync.
                byte[] cipher = _vaultService.TryReadEncryptedBytes();
                if (cipher == null || cipher.Length == 0)
                {
                    _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
                    return;
                }
                if (!await _folderPickerService.PickFolder())
                    return;
                string fileName = "anote_password_vault_" + ExportStamp() + ".anote";
                bool saved = await _folderPickerService.TrySaveFileToPickedFolder(fileName, cipher);
                if (!saved)
                {
                    _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
                    return;
                }
                AnoteFileLog.Info("Password", "Exported encrypted vault");
                _feedbackService.ShowToast(_languageService["password_export_encrypted_done"], FeedbackSeverity.Success);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Password", "Encrypted vault export failed", ex);
                _feedbackService.ShowToast(_languageService["password_export_failed"], FeedbackSeverity.Error);
            }
        }

        private async Task<bool> EnsureCameraAsync()
        {
            if (_qrService.HasCameraPermission)
                return true;
            bool granted = await _qrService.RequestCameraPermissionAsync();
            if (granted)
                return true;
            _feedbackService.ShowToast(_languageService["password_scan_denied"], FeedbackSeverity.Warning);
            return false;
        }

        private async Task RestoreEncryptedVaultAsync(byte[] content)
        {
            MessageBoxResult answer = await _feedbackService.ShowMessageAsync(
                _languageService["password_import_encrypted_warning"],
                _languageService["password_import_encrypted_title"],
                MessageBoxButtons.ContinueCancel,
                true);
            if (answer != MessageBoxResult.Continue)
                return;

            bool restored = _vaultService.WriteEncryptedBytesAndLock(content);
            if (!restored)
            {
                _feedbackService.ShowToast(_languageService["password_import_encrypted_failed"], FeedbackSeverity.Error);
                return;
            }

            CancelEdit();
            Reload();
            AnoteFileLog.Info("Password", "Restored encrypted vault");
            _feedbackService.ShowToast(_languageService["password_import_encrypted_done"], FeedbackSeverity.Success);
        }

        private static string ExportStamp()
        {
            return DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        }

        private static void ApplyImportedTotp(PasswordEntryModel entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.TotpSecret))
                return;
            if (!TotpService.TryParseOtpAuth(entry.TotpSecret, out OtpAuthParseResult parsed))
                return;
            entry.TotpPeriod = parsed.Period > 0 ? parsed.Period : 30;
            entry.TotpDigits = parsed.Digits > 0 ? parsed.Digits : 6;
            entry.TotpSecret = TotpService.ToStoredSecret(parsed);
        }

        /// <summary>
        /// Uploads the encrypted vault in the background when WebDAV password sync is configured.
        /// </summary>
        private void QueueVaultSync()
        {
            if (_vaultSyncService == null || !_vaultSyncService.IsConfigured)
                return;
            _ = _vaultSyncService.SyncAsync();
        }

        private static void SanitizeImportedEntry(PasswordEntryModel entry)
        {
            if (entry == null)
                return;
            entry.Name = XmlUtils.SanitizeXmlString(entry.Name);
            entry.Username = XmlUtils.SanitizeXmlString(entry.Username);
            entry.Password = XmlUtils.SanitizeXmlString(entry.Password);
            entry.Notes = XmlUtils.SanitizeXmlString(entry.Notes);
            entry.TotpSecret = XmlUtils.SanitizeXmlString(entry.TotpSecret);
            if (entry.Uris.Count > 0)
            {
                for (int i = 0; i < entry.Uris.Count; i++)
                    entry.Uris[i] = XmlUtils.SanitizeXmlString(entry.Uris[i]);
            }
        }

        private void OpenAutofillSettings()
        {
            _browserService.OpenAutofillServiceSettings();
        }

        private void TickTotp()
        {
            _totpTick = DateTime.UtcNow;
            foreach (var entry in _entries)
                entry.RefreshTotp();
        }

        private void ClearUnlockFields()
        {
            MasterPassword = null;
            MasterPasswordConfirmation = null;
            Pin = null;
            PinConfirmation = null;
            ErrorText = null;
        }
    }

    /// <summary>
    /// Presentation wrapper for a vault entry.
    /// </summary>
    public class PasswordEntryItemViewModel : ViewModelBase
    {
        private readonly PasswordEntryModel _model;
        private readonly Func<DateTime> _nowUtc;
        private string _totpCode;
        private int _totpRemaining;

        public PasswordEntryItemViewModel(PasswordEntryModel model, Func<DateTime> nowUtc)
        {
            _model = model;
            _nowUtc = nowUtc;
            RefreshTotp();
        }

        public Guid Id => _model.Id;
        public string Name => _model.Name;
        public string Username => _model.Username;
        public string Password => _model.Password;
        public string Notes => _model.Notes;
        public string TotpSecret => _model.TotpSecret;
        public IReadOnlyList<string> Uris => _model.Uris;
        public bool HasTotp => !string.IsNullOrWhiteSpace(_model.TotpSecret);

        public string PrimaryUri
        {
            get { return _model.Uris.FirstOrDefault(); }
        }

        public string TotpCode
        {
            get => _totpCode;
            private set => SetProperty(ref _totpCode, value);
        }

        public int TotpRemaining
        {
            get => _totpRemaining;
            private set => SetProperty(ref _totpRemaining, value);
        }

        public void RefreshTotp()
        {
            if (!HasTotp)
            {
                TotpCode = null;
                TotpRemaining = 0;
                return;
            }
            DateTime now = _nowUtc();
            TotpCode = TotpService.GenerateCode(_model.TotpSecret, _model.TotpPeriod, _model.TotpDigits, now);
            TotpRemaining = TotpService.SecondsRemaining(_model.TotpPeriod > 0 ? _model.TotpPeriod : 30, now);
        }

        public bool Matches(string query)
        {
            if (string.IsNullOrEmpty(query))
                return true;
            if ((Name ?? string.Empty).ToLowerInvariant().Contains(query))
                return true;
            if ((Username ?? string.Empty).ToLowerInvariant().Contains(query))
                return true;
            if ((Notes ?? string.Empty).ToLowerInvariant().Contains(query))
                return true;
            return Uris.Any(u => (u ?? string.Empty).ToLowerInvariant().Contains(query));
        }
    }
}
