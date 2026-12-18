// Copyright © 2019 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// View model to present the cloud storage settings to the user.
    /// </summary>
    public class OpenSafeViewModel : ViewModelBase
    {
        private readonly INavigationService _navigationService;
        private readonly IFeedbackService _feedbackService;
        private readonly ICryptoRandomService _randomService;
        private readonly ISettingsService _settingsService;
        private readonly IRepositoryStorageService _repositoryService;
        private readonly ISafeKeyService _keyService;
        private readonly IBiometricUnlockService _biometric;
        private readonly string _navigationTargetRoute;
        private SecureString _password;
        private bool _rememberWithBiometric;
        private static readonly object SafePromptGate = new object();
        private static Task _safePrompt;
        private SecureString _passwordConfirmation;
        private bool _hasPasswordError;
        private string _passwordErrorText;
        private bool _hasPasswordConfirmationError;

        /// <summary>
        /// Initializes a new instance of the <see cref="OpenSafeViewModel"/> class.
        /// </summary>
        public OpenSafeViewModel(
            ILanguageService languageService,
            INavigationService navigationService,
            IFeedbackService feedbackService,
            ICryptoRandomService randomService,
            ISettingsService settingsService,
            IRepositoryStorageService repositoryService,
            ISafeKeyService safeKeyService,
            string navigationTargetRoute,
            IBiometricUnlockService biometricUnlock = null)
        {
            Language = languageService;
            _navigationService = navigationService;
            _feedbackService = feedbackService;
            _randomService = randomService;
            _settingsService = settingsService;
            _repositoryService = repositoryService;
            _navigationTargetRoute = navigationTargetRoute;
            _keyService = safeKeyService;
            _biometric = biometricUnlock;

            _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel noteRepository);
            Model = noteRepository;
            Modifications = new ModificationDetector(() => Model?.GetModificationFingerprint());

            OkCommand = new RelayCommand(Ok);
            ResetSafeCommand = new RelayCommand(ResetSafe);
        }

        private ILanguageService Language { get; }

        /// <summary>
        /// Gets a modification detector.
        /// </summary>
        internal ModificationDetector Modifications { get; }

        /// <inheritdoc />
        public void OnStoringUnsavedData()
        {
            if (Modifications.IsModified())
            {
                _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel noteRepository);
                _repositoryService.TrySaveRepository(noteRepository);
                Modifications.MemorizeCurrentState();
            }
        }

        /// <summary>
        /// Gets the command to create the service.
        /// </summary>
        public ICommand OkCommand { get; private set; }

        private void Ok()
        {
            if (!TryOpenOrCreate(Password))
                return;
            NavigateAfterOpen();
        }

        /// <summary>
        /// Opens or creates the safe, then enrolls biometric unlock when the user opted in.
        /// </summary>
        public async Task SubmitAsync()
        {
            SecureString password = Password;
            if (!TryOpenOrCreate(password))
                return;
            if (RememberWithBiometric && _biometric != null && _biometric.CanEnroll)
            {
                BiometricAuthStatus status = await _biometric.EnableSafeAsync(password, BiometricPrompts.Enroll(Language));
                if (status == BiometricAuthStatus.Success)
                    _feedbackService.ShowToast(Language["biometric_enabled"]);
                else if (status != BiometricAuthStatus.Cancelled && status != BiometricAuthStatus.Unavailable)
                    _feedbackService.ShowToast(Language["biometric_enable_failed"]);
                OnPropertyChanged(nameof(HasSafeBiometric));
            }
            NavigateAfterOpen();
        }

        /// <summary>
        /// Prompts immediately when a safe password is already wrapped. A second call while the
        /// prompt is showing waits for it, so a recreated page does not stack dialogs.
        /// </summary>
        public Task TryAutoUnlockAsync()
        {
            if (SafesAlreadyOpen)
            {
                NavigateAfterOpen();
                return Task.CompletedTask;
            }
            if (!SafeExists || !HasSafeBiometric || !BiometricCanEnroll)
                return Task.CompletedTask;
            return JoinSafePrompt();
        }

        /// <summary>Shows the biometric prompt and opens every safe that accepts the stored password.</summary>
        public Task UnlockWithBiometricAsync()
        {
            if (!HasSafeBiometric || _biometric == null)
                return Task.CompletedTask;
            return JoinSafePrompt();
        }

        /// <summary>Forgets the wrapped safe password.</summary>
        public void DisableSafeBiometric()
        {
            _biometric?.DisableSafe();
            RememberWithBiometric = false;
            OnPropertyChanged(nameof(HasSafeBiometric), nameof(BiometricCanEnroll));
        }

        private Task JoinSafePrompt()
        {
            Task prompt;
            lock (SafePromptGate)
            {
                if (_safePrompt == null || _safePrompt.IsCompleted)
                    _safePrompt = UnlockWithBiometricCoreAsync();
                prompt = _safePrompt;
            }
            return ContinueAfterSafePrompt(prompt);
        }

        private async Task ContinueAfterSafePrompt(Task prompt)
        {
            try
            {
                await prompt;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Biometric", "Safe prompt failed", ex);
            }
            if (SafesAlreadyOpen)
                NavigateAfterOpen();
        }

        private async Task UnlockWithBiometricCoreAsync()
        {
            if (_biometric == null || !HasSafeBiometric)
                return;

            BiometricSecretResult result = await _biometric.TryReadSafePasswordAsync(BiometricPrompts.Unlock(Language));
            using (result)
            {
                if (result.Status != BiometricAuthStatus.Success || result.Secret == null)
                {
                    ApplyBiometricStatus(result.Status);
                    OnPropertyChanged(nameof(HasSafeBiometric));
                    return;
                }
                if (!TryOpenExisting(result.Secret))
                {
                    _biometric.DisableSafe();
                    HasPasswordError = true;
                    PasswordErrorText = Language.LoadText("password_wrong_error");
                    OnPropertyChanged(nameof(HasSafeBiometric));
                }
            }
        }

        private bool TryOpenOrCreate(SecureString password)
        {
            ValidatePassword(password);
            ValidatePasswordConfirmation(password, PasswordConfirmation);
            if (HasPasswordError || HasPasswordConfirmationError)
                return false;

            int openedSafeCount = 0;
            if (SafeExists)
            {
                List<SafeOpenResult> openedSafes = TryOpenSafes(password);
                openedSafeCount = openedSafes.Count;
                ReEncryptSafesIfNecessary(openedSafes, password);
            }
            else
            {
                CreateNewSafe(password);
                openedSafeCount++;
            }

            if (openedSafeCount == 0)
            {
                HasPasswordError = true;
                PasswordErrorText = Language.LoadText("password_wrong_error");
                return false;
            }
            return true;
        }

        private bool TryOpenExisting(SecureString password)
        {
            if (!SafeExists || password == null)
                return false;
            List<SafeOpenResult> openedSafes = TryOpenSafes(password);
            if (openedSafes.Count == 0)
                return false;
            ReEncryptSafesIfNecessary(openedSafes, password);
            return true;
        }

        private void NavigateAfterOpen()
        {
            if (string.IsNullOrEmpty(_navigationTargetRoute))
                _navigationService.NavigateTo(RouteNames.NoteRepository);
            else
                _navigationService.NavigateTo(_navigationTargetRoute);
        }

        private void ApplyBiometricStatus(BiometricAuthStatus status)
        {
            if (status == BiometricAuthStatus.Cancelled || status == BiometricAuthStatus.Success)
            {
                HasPasswordError = false;
                PasswordErrorText = null;
                return;
            }
            HasPasswordError = true;
            switch (status)
            {
                case BiometricAuthStatus.Lockout:
                    PasswordErrorText = Language["biometric_lockout"];
                    break;
                case BiometricAuthStatus.KeyInvalidated:
                    PasswordErrorText = Language["biometric_changed"];
                    break;
                case BiometricAuthStatus.Unavailable:
                    PasswordErrorText = Language["biometric_unavailable"];
                    break;
                default:
                    PasswordErrorText = Language["biometric_failed"];
                    break;
            }
        }

        private void ReEncryptSafesIfNecessary(List<SafeOpenResult> openedSafes, SecureString password)
        {
            var safesNeedingReEncryption = openedSafes.Where(item => item.NeedsReEncryption).ToArray();
            if (safesNeedingReEncryption.Length > 0)
            {
                string algorithm = _settingsService.LoadSettingsOrDefault().SelectedEncryptionAlgorithm;
                string kdfAlgorithm = _settingsService.LoadSettingsOrDefault().SelectedKdfAlgorithm;

                foreach (var safeNeedingReEncryption in safesNeedingReEncryption)
                {
                    // No need to open or close the safe, just replace the encrypted key.
                    safeNeedingReEncryption.Safe.SerializeableKey = SafeModel.EncryptKey(safeNeedingReEncryption.Key, password, _randomService, algorithm, kdfAlgorithm);
                    safeNeedingReEncryption.Safe.RefreshModifiedAt();
                }
            }
        }

        private void CreateNewSafe(SecureString password)
        {
            SafeModel safe = new SafeModel();
            string algorithm = _settingsService.LoadSettingsOrDefault().SelectedEncryptionAlgorithm;
            string kdfAlgorithm = _settingsService.LoadSettingsOrDefault().SelectedKdfAlgorithm;

            // We generate a 256 bit key, this is required by all available symmetric encryption
            // algorithms and is more than big enough even for future algorithms.
            var key = _randomService.GetRandomBytes(32);
            safe.SerializeableKey = SafeModel.EncryptKey(key, password, _randomService, algorithm, kdfAlgorithm);

            // Double check that key can be decrypted
            if (!_keyService.TryOpenSafe(safe, password, out _))
                throw new Exception("Safe could not be opened!");

            Model.Safes.Add(safe);
        }

        private List<SafeOpenResult> TryOpenSafes(SecureString password)
        {
            var result = new List<SafeOpenResult>();
            foreach (SafeModel safe in Model.Safes)
            {
                _keyService.CloseSafe(safe.Id); // Actually it shouldn't be possible to have an open safe at this time...
                if (_keyService.TryOpenSafe(safe, password, out bool needsReEncryption))
                {
                    _keyService.TryGetKey(safe.Id, out byte[] key); // Doesn't copy the key in memory
                    result.Add(new SafeOpenResult(safe, key, needsReEncryption));
                }
            }
            return result;
        }

        /// <summary>
        /// Gets the command to reset the safe(s). This command can only be called from the safe-open
        /// dialog, so there cannot be any open notes at this time.
        /// </summary>
        public ICommand ResetSafeCommand { get; private set; }

        private async void ResetSafe()
        {
            MessageBoxResult dialogResult = await _feedbackService.ShowMessageAsync(Language.LoadText("safe_reset_warning"), Language.LoadText("safe_reset"), MessageBoxButtons.ContinueCancel, true);
            if (dialogResult == MessageBoxResult.Continue)
            {
                // Move all protected notes to the deleted notes
                List<NoteModel> protectedNotes = Model.Notes.Where(item => item.SafeId != null).ToList();
                foreach (NoteModel protectedNote in protectedNotes)
                {
                    Model.DeletedNotes.AddIdOrRefreshDeletedAt(protectedNote.Id);
                    Model.Notes.Remove(protectedNote);
                }

                // Remove all safes
                Model.Safes.Clear();
                _keyService.CloseAllSafes();
                _biometric?.DisableSafe();

                // Continue with the create safe dialog.
                OnStoringUnsavedData();
                _navigationService.NavigateReload();
            }
        }

        /// <summary>
        /// Gets a value indicating whether there are already one or more safes in the repository.
        /// </summary>
        public bool SafeExists
        {
            get { return Model.Safes.Count >= 1; }
        }

        /// <summary>Gets a value indicating whether every safe already has its key in memory.</summary>
        public bool SafesAlreadyOpen
        {
            get { return SafeExists && Model.Safes.All(safe => _keyService.IsSafeOpen(safe.Id)); }
        }

        /// <summary>Gets a value indicating whether a biometric wrap can be created right now.</summary>
        public bool BiometricCanEnroll
        {
            get { return _biometric != null && _biometric.CanEnroll; }
        }

        /// <summary>Gets a value indicating whether the device has biometric hardware but nothing enrolled.</summary>
        public bool BiometricNeedsEnrollment
        {
            get { return _biometric != null && _biometric.Availability == BiometricAvailability.NoneEnrolled; }
        }

        /// <summary>Gets a value indicating whether a safe password is wrapped for biometrics.</summary>
        public bool HasSafeBiometric
        {
            get { return _biometric != null && _biometric.HasSafeSecret; }
        }

        /// <summary>Gets or sets whether the next successful password should be wrapped for biometrics.</summary>
        public bool RememberWithBiometric
        {
            get { return _rememberWithBiometric; }
            set { SetProperty(ref _rememberWithBiometric, value); }
        }

        /// <summary>
        /// Gets or sets the user entered password.
        /// </summary>
        public SecureString Password
        {
            get { return _password; }

            set
            {
                _password?.Clear();
                _password = value;
            }
        }

        public bool HasPasswordError
        {
            get { return _hasPasswordError; }
            set { SetProperty(ref _hasPasswordError, value); }
        }

        public string PasswordErrorText
        {
            get { return _passwordErrorText; }
            set { SetProperty(ref _passwordErrorText, value); }
        }

        /// <summary>
        /// Gets or sets the user entered password confirmation.
        /// </summary>
        public SecureString PasswordConfirmation
        {
            get { return _passwordConfirmation; }

            set
            {
                _passwordConfirmation?.Clear();
                _passwordConfirmation = value;
            }
        }

        public bool HasPasswordConfirmationError
        {
            get { return _hasPasswordConfirmationError; }
            set { SetProperty(ref _hasPasswordConfirmationError, value); }
        }

        private void ValidatePassword(SecureString password)
        {
            if ((password == null) || (password.Length < 5))
            {
                HasPasswordError = true;
                PasswordErrorText = Language.LoadText("password_short_error");
            }
            else
            {
                HasPasswordError = false;
                PasswordErrorText = null;
            }
        }

        private void ValidatePasswordConfirmation(SecureString password, SecureString passwordConfirmation)
        {
            if (SafeExists)
                HasPasswordConfirmationError = false; // open dialog, not creation
            else if (SecureStringExtensions.AreEqual(password, passwordConfirmation))
                HasPasswordConfirmationError = false;
            else
                HasPasswordConfirmationError = true;
        }

        /// <summary>
        /// Gets the wrapped model.
        /// </summary>
        internal NoteRepositoryModel Model { get; private set; }
    }
}
