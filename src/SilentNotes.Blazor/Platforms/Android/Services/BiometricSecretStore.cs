// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.Hardware.Fingerprints;
using Android.OS;
using Android.Runtime;
using Android.Security.Keystore;
using Java.Security;
using Java.Util.Concurrent;
using Javax.Crypto;
using Javax.Crypto.Spec;
using SilentNotes.Crypto;
using SilentNotes.Services;
using SilentNotes.Workers;
using AndroidApplication = Android.App.Application;
using BiometricPrompt = Android.Hardware.Biometrics.BiometricPrompt;
using FingerprintManager = Android.Hardware.Fingerprints.FingerprintManager;

namespace SilentNotes.Platforms.Services
{
    /// <summary>
    /// Wraps unlock secrets with an AES-GCM key that lives in the Android hardware keystore
    /// and can be used only after <see cref="BiometricPrompt"/> (or the legacy fingerprint
    /// sensor on Android 7). The ciphertext is stored in app-private files. A new fingerprint
    /// or face enrollment invalidates the key, and the user falls back to the typed password.
    /// </summary>
    internal sealed class BiometricSecretStore : IBiometricSecretStore
    {
        private const string KeyStoreName = "AndroidKeyStore";
        private const string Transformation = "AES/GCM/NoPadding";
        private const string PerUseAlias = "anote.biometric.peruse.v1";
        private const string TimedAlias = "anote.biometric.timed.v1";
        private const string CatalogFileName = "anote_biometric_unlock.v1";
        private const int GcmTagBits = 128;
        private const int TimedValiditySeconds = 10;

        private readonly IAppContextService _appContext;
        private readonly object _catalogGate = new object();
        private readonly object _promptGate = new object();
        private readonly Handler _mainHandler = new Handler(Looper.MainLooper);
        private BiometricSlotCatalog _catalog;
        private bool _catalogLoaded;
        private PromptSession _session;

        /// <summary>
        /// Initializes a new instance of the <see cref="BiometricSecretStore"/> class.
        /// </summary>
        public BiometricSecretStore(IAppContextService appContext)
        {
            _appContext = appContext;
        }

        /// <summary>
        /// Uses <paramref name="activity"/> as the host of the biometric dialog.
        /// Autofill unlock runs in its own activity, which is not always
        /// <c>Platform.CurrentActivity</c> yet.
        /// </summary>
        internal void SetPromptHost(Activity activity)
        {
            PromptHost = activity;
        }

        /// <summary>Clears the host when it is the activity that is closing.</summary>
        internal void ClearPromptHost(Activity activity)
        {
            if (ReferenceEquals(PromptHost, activity))
                PromptHost = null;
        }

        private Activity PromptHost { get; set; }

        /// <inheritdoc/>
        public bool IsSupported
        {
            get { return GetAvailability() != BiometricAvailability.Unsupported; }
        }

        /// <inheritdoc/>
        public BiometricAvailability GetAvailability()
        {
            try
            {
                Context context = ResolveContext();
                if (context == null)
                    return BiometricAvailability.Unsupported;

                if (System.OperatingSystem.IsAndroidVersionAtLeast(29))
                {
                    var manager = context.GetSystemService(Context.BiometricService) as BiometricManager;
                    if (manager == null)
                        return BiometricAvailability.Unsupported;
                    BiometricCode code = System.OperatingSystem.IsAndroidVersionAtLeast(30)
                        ? manager.CanAuthenticate((int)BiometricManagerAuthenticators.BiometricStrong)
                        : manager.CanAuthenticate();
                    return MapAvailability(code);
                }

                return FingerprintAvailability(context);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Biometric", "Availability check failed", ex);
                return BiometricAvailability.Unsupported;
            }
        }

        /// <inheritdoc/>
        public bool HasSecret(string slotId)
        {
            lock (_catalogGate)
            {
                BiometricSlotCatalog catalog = LoadCatalog();
                return catalog != null && catalog.Has(slotId);
            }
        }

        /// <inheritdoc/>
        public async Task<BiometricAuthStatus> ProtectAsync(string slotId, byte[] secret, BiometricPromptText prompt, CancellationToken cancellationToken = default)
        {
            if (!IsSlotId(slotId) || secret == null || secret.Length == 0)
                return BiometricAuthStatus.Error;
            if (GetAvailability() != BiometricAvailability.Available)
                return BiometricAuthStatus.Unavailable;
            if (!TryBeginPrompt())
                return BiometricAuthStatus.Cancelled;

            try
            {
                return await ProtectCoreAsync(slotId, secret, prompt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPermanentlyInvalidated(ex))
            {
                Wipe();
                return BiometricAuthStatus.KeyInvalidated;
            }
            catch (System.OperationCanceledException)
            {
                return BiometricAuthStatus.Cancelled;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Biometric", "Protect failed", ex);
                return BiometricAuthStatus.Error;
            }
            finally
            {
                EndPrompt();
            }
        }

        /// <inheritdoc/>
        public async Task<BiometricUnprotectResult> UnprotectAsync(string slotId, BiometricPromptText prompt, CancellationToken cancellationToken = default)
        {
            if (!HasSecret(slotId))
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Unavailable);
            if (GetAvailability() != BiometricAvailability.Available)
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Unavailable);
            if (!TryBeginPrompt())
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Cancelled);

            try
            {
                return await UnprotectCoreAsync(slotId, prompt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPermanentlyInvalidated(ex))
            {
                Wipe();
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.KeyInvalidated);
            }
            catch (System.OperationCanceledException)
            {
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Cancelled);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Biometric", "Unprotect failed", ex);
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Error);
            }
            finally
            {
                EndPrompt();
            }
        }

        /// <inheritdoc/>
        public void Remove(string slotId)
        {
            lock (_catalogGate)
            {
                BiometricSlotCatalog catalog = LoadCatalog();
                if (catalog == null || !catalog.Has(slotId))
                    return;
                catalog.Remove(slotId);
                SaveCatalog(catalog);
            }
        }

        private async Task<BiometricAuthStatus> ProtectCoreAsync(string slotId, byte[] secret, BiometricPromptText prompt, CancellationToken cancellationToken)
        {
            BiometricSlotCatalog catalog = RequireCatalog();
            if (!EnsureKey(catalog, allowRecreate: true))
            {
                Wipe();
                return BiometricAuthStatus.KeyInvalidated;
            }

            CryptoPayload payload = await EncryptAsync(catalog, secret, prompt, cancellationToken).ConfigureAwait(false);
            // Per-use keys cannot be initialized on some devices. A timed key still
            // requires the biometric prompt; existing wraps used the unusable key.
            if (payload.SwitchToTimed)
            {
                SwitchToTimed(catalog);
                payload = await EncryptAsync(catalog, secret, prompt, cancellationToken).ConfigureAwait(false);
            }
            if (payload.KeyInvalidated)
            {
                Wipe();
                return BiometricAuthStatus.KeyInvalidated;
            }
            if (payload.Status != BiometricAuthStatus.Success)
                return payload.Status;

            lock (_catalogGate)
            {
                catalog.Set(slotId, payload.Iv, payload.Data);
                SaveCatalog(catalog);
            }
            CryptoUtils.CleanArray(payload.Data);
            return BiometricAuthStatus.Success;
        }

        private async Task<BiometricUnprotectResult> UnprotectCoreAsync(string slotId, BiometricPromptText prompt, CancellationToken cancellationToken)
        {
            BiometricSlotCatalog catalog;
            BiometricSlotRecord record;
            lock (_catalogGate)
            {
                catalog = LoadCatalog();
                if (catalog == null || !catalog.TryGet(slotId, out record))
                    return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Unavailable);
            }

            if (!KeyExists(catalog.Alias))
            {
                Wipe();
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.KeyInvalidated);
            }

            CryptoPayload payload = await DecryptAsync(catalog, record, prompt, cancellationToken).ConfigureAwait(false);
            if (payload.KeyInvalidated)
            {
                Wipe();
                return BiometricUnprotectResult.FromStatus(BiometricAuthStatus.KeyInvalidated);
            }
            if (payload.Status != BiometricAuthStatus.Success)
                return BiometricUnprotectResult.FromStatus(payload.Status);
            return new BiometricUnprotectResult(BiometricAuthStatus.Success, payload.Data);
        }

        private async Task<CryptoPayload> EncryptAsync(BiometricSlotCatalog catalog, byte[] secret, BiometricPromptText prompt, CancellationToken cancellationToken)
        {
            if (catalog.Mode == BiometricSlotCatalog.ModePerUse)
            {
                Cipher cipher = null;
                try
                {
                    cipher = Cipher.GetInstance(Transformation);
                    cipher.Init(CipherMode.EncryptMode, LoadKey(catalog.Alias));
                }
                catch (Exception ex) when (IsUserNotAuthenticated(ex))
                {
                    cipher?.Dispose();
                    return CryptoPayload.SwitchTimed();
                }
                catch (Exception ex) when (IsPermanentlyInvalidated(ex))
                {
                    cipher?.Dispose();
                    return CryptoPayload.Invalidated();
                }

                using (cipher)
                {
                    return await AuthorizeAsync(prompt, cipher, authed =>
                    {
                        byte[] ciphertext = authed.DoFinal(secret);
                        return CryptoPayload.Ok(authed.GetIV(), ciphertext);
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            return await AuthorizeAsync(prompt, null, _ =>
            {
                using (Cipher cipher = Cipher.GetInstance(Transformation))
                {
                    cipher.Init(CipherMode.EncryptMode, LoadKey(catalog.Alias));
                    byte[] ciphertext = cipher.DoFinal(secret);
                    return CryptoPayload.Ok(cipher.GetIV(), ciphertext);
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        private Task<CryptoPayload> DecryptAsync(BiometricSlotCatalog catalog, BiometricSlotRecord record, BiometricPromptText prompt, CancellationToken cancellationToken)
        {
            if (catalog.Mode == BiometricSlotCatalog.ModePerUse)
            {
                Cipher cipher = Cipher.GetInstance(Transformation);
                try
                {
                    cipher.Init(CipherMode.DecryptMode, LoadKey(catalog.Alias), new GCMParameterSpec(GcmTagBits, record.Iv));
                }
                catch (Exception ex) when (IsPermanentlyInvalidated(ex))
                {
                    cipher.Dispose();
                    return Task.FromResult(CryptoPayload.Invalidated());
                }
                catch (Exception ex) when (IsUserNotAuthenticated(ex))
                {
                    // Init refused the per-use key, so this wrap can never be decrypted.
                    // Drop it and let the user enroll again (that path can fall back to a timed key).
                    cipher.Dispose();
                    return Task.FromResult(CryptoPayload.Invalidated());
                }

                return AuthorizeAndDisposeAsync(prompt, cipher, authed =>
                {
                    byte[] plain = authed.DoFinal(record.Ciphertext);
                    return CryptoPayload.Ok(record.Iv, plain);
                }, cancellationToken);
            }

            return AuthorizeAsync(prompt, null, _ =>
            {
                using (Cipher cipher = Cipher.GetInstance(Transformation))
                {
                    cipher.Init(CipherMode.DecryptMode, LoadKey(catalog.Alias), new GCMParameterSpec(GcmTagBits, record.Iv));
                    byte[] plain = cipher.DoFinal(record.Ciphertext);
                    return CryptoPayload.Ok(record.Iv, plain);
                }
            }, cancellationToken);
        }

        private async Task<CryptoPayload> AuthorizeAndDisposeAsync(BiometricPromptText prompt, Cipher cipher, Func<Cipher, CryptoPayload> operation, CancellationToken cancellationToken)
        {
            using (cipher)
            {
                return await AuthorizeAsync(prompt, cipher, operation, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Shows the system prompt. <paramref name="operation"/> runs inside the success callback
        /// so a per-use key is still authorized, and a timed key is still inside its window.
        /// </summary>
        private Task<CryptoPayload> AuthorizeAsync(BiometricPromptText prompt, Cipher preparedCipher, Func<Cipher, CryptoPayload> operation, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<CryptoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _mainHandler.Post(() =>
            {
                try
                {
                    StartPrompt(prompt, preparedCipher, operation, tcs, cancellationToken);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Error("Biometric", "Could not show biometric prompt", ex);
                    tcs.TrySetResult(CryptoPayload.Failed(BiometricAuthStatus.Error));
                }
            });
            return tcs.Task;
        }

        private void StartPrompt(BiometricPromptText prompt, Cipher preparedCipher, Func<Cipher, CryptoPayload> operation, TaskCompletionSource<CryptoPayload> tcs, CancellationToken cancellationToken)
        {
            Activity activity = ResolveActivity();
            if (activity == null)
            {
                tcs.TrySetResult(CryptoPayload.Failed(BiometricAuthStatus.Unavailable));
                return;
            }

            var session = new PromptSession
            {
                Completion = tcs,
                Signal = new CancellationSignal(),
                PreparedCipher = preparedCipher,
                Operation = operation,
            };
            _session = session;
            cancellationToken.Register(() => CancelSession(session));

            if (System.OperatingSystem.IsAndroidVersionAtLeast(28))
                StartBiometricPrompt(activity, prompt, preparedCipher, session);
            else
                StartFingerprintPrompt(activity, prompt, session);
        }

        private void StartBiometricPrompt(Activity activity, BiometricPromptText prompt, Cipher preparedCipher, PromptSession session)
        {
            session.Executor = new MainExecutor(_mainHandler);
            session.Negative = new NegativeListener(() => CancelSession(session));
            string title = string.IsNullOrWhiteSpace(prompt?.Title) ? "aNote" : prompt.Title;
            string cancel = string.IsNullOrWhiteSpace(prompt?.Cancel) ? "Use password" : prompt.Cancel;
            var builder = new BiometricPrompt.Builder(activity)
                .SetTitle(title)
                .SetNegativeButton(cancel, session.Executor, session.Negative)
                .SetConfirmationRequired(false);
            if (!string.IsNullOrWhiteSpace(prompt?.Description))
                builder.SetDescription(prompt.Description);
            if (System.OperatingSystem.IsAndroidVersionAtLeast(30))
                builder.SetAllowedAuthenticators((int)BiometricManagerAuthenticators.BiometricStrong);

            session.Callback = new BiometricCallback(this, session);
            BiometricPrompt dialog = builder.Build();
            session.Prompt = dialog;
            if (preparedCipher != null)
                dialog.Authenticate(new BiometricPrompt.CryptoObject(preparedCipher), session.Signal, session.Executor, (BiometricCallback)session.Callback);
            else
                dialog.Authenticate(session.Signal, session.Executor, (BiometricCallback)session.Callback);
        }

#pragma warning disable CS0618 // FingerprintManager is the biometric API on Android 7.
        private void StartFingerprintPrompt(Activity activity, BiometricPromptText prompt, PromptSession session)
        {
            var manager = activity.GetSystemService(Context.FingerprintService) as FingerprintManager;
            if (manager == null || !manager.IsHardwareDetected)
            {
                session.Completion.TrySetResult(CryptoPayload.Failed(BiometricAuthStatus.Unavailable));
                return;
            }

            string title = string.IsNullOrWhiteSpace(prompt?.Title) ? "aNote" : prompt.Title;
            string description = string.IsNullOrWhiteSpace(prompt?.Description) ? "Confirm your fingerprint" : prompt.Description;
            string cancel = string.IsNullOrWhiteSpace(prompt?.Cancel) ? "Use password" : prompt.Cancel;
            session.Dialog = new AlertDialog.Builder(activity)
                .SetTitle(title)
                .SetMessage(description)
                .SetNegativeButton(cancel, (sender, args) => CancelSession(session))
                .SetCancelable(true)
                .Create();
            session.Dialog.SetOnCancelListener(new CancelListener(() => CancelSession(session)));
            session.Dialog.Show();
            session.Callback = new FingerprintCallback(this, session);
            manager.Authenticate(
                null,
                session.Signal,
                FingerprintAuthenticationFlags.None,
                (FingerprintCallback)session.Callback,
                _mainHandler);
        }
#pragma warning restore CS0618

        private void CompleteSuccess(PromptSession session, Cipher authedCipher)
        {
            if (session == null)
                return;
            try
            {
                Cipher cipher = authedCipher ?? session.PreparedCipher;
                CryptoPayload payload = session.Operation(cipher);
                DismissDialog(session);
                session.Completion.TrySetResult(payload ?? CryptoPayload.Failed(BiometricAuthStatus.Error));
            }
            catch (Exception ex) when (IsPermanentlyInvalidated(ex))
            {
                DismissDialog(session);
                session.Completion.TrySetResult(CryptoPayload.Invalidated());
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Biometric", "Authorized cipher failed", ex);
                DismissDialog(session);
                session.Completion.TrySetResult(CryptoPayload.Failed(BiometricAuthStatus.Error));
            }
        }

        private void CompleteStatus(PromptSession session, BiometricAuthStatus status)
        {
            DismissDialog(session);
            session?.Completion.TrySetResult(CryptoPayload.Failed(status));
        }

        private void CancelSession(PromptSession session)
        {
            if (session == null)
                return;
            try
            {
                if (session.Signal != null && !session.Signal.IsCanceled)
                    session.Signal.Cancel();
            }
            catch (Exception)
            {
                // The signal may already be used up.
            }
            CompleteStatus(session, BiometricAuthStatus.Cancelled);
        }

        private static void DismissDialog(PromptSession session)
        {
            try
            {
                if (session?.Dialog != null && session.Dialog.IsShowing)
                    session.Dialog.Dismiss();
            }
            catch (Exception)
            {
                // The activity may already be gone.
            }
        }

        private BiometricSlotCatalog RequireCatalog()
        {
            lock (_catalogGate)
            {
                BiometricSlotCatalog catalog = LoadCatalog();
                if (catalog != null)
                    return catalog;
                catalog = CreateEmptyCatalog();
                SaveCatalog(catalog);
                return catalog;
            }
        }

        private BiometricSlotCatalog CreateEmptyCatalog()
        {
            if (System.OperatingSystem.IsAndroidVersionAtLeast(30))
                return new BiometricSlotCatalog(BiometricSlotCatalog.ModePerUse, PerUseAlias);
            return new BiometricSlotCatalog(BiometricSlotCatalog.ModeTimed, TimedAlias);
        }

        private void SwitchToTimed(BiometricSlotCatalog catalog)
        {
            DeleteKey(catalog.Alias);
            catalog.SwitchKey(BiometricSlotCatalog.ModeTimed, TimedAlias);
            CreateKey(catalog.Alias, catalog.Mode);
            lock (_catalogGate)
            {
                SaveCatalog(catalog);
            }
        }

        private bool EnsureKey(BiometricSlotCatalog catalog, bool allowRecreate)
        {
            if (KeyExists(catalog.Alias))
                return true;
            if (!allowRecreate && catalog.Count > 0)
                return false;
            if (catalog.Count > 0)
                catalog.SwitchKey(catalog.Mode, catalog.Alias);
            CreateKey(catalog.Alias, catalog.Mode);
            return KeyExists(catalog.Alias);
        }

        private void CreateKey(string alias, string mode)
        {
            DeleteKey(alias);
            KeyGenerator generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreName);
            var builder = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
                .SetKeySize(256)
                .SetUserAuthenticationRequired(true)
                .SetInvalidatedByBiometricEnrollment(true);
            if (System.OperatingSystem.IsAndroidVersionAtLeast(28))
                builder.SetUnlockedDeviceRequired(true);

            if (System.OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                int timeout = mode == BiometricSlotCatalog.ModePerUse ? 0 : TimedValiditySeconds;
                builder.SetUserAuthenticationParameters(timeout, (int)KeyPropertiesAuthType.BiometricStrong);
            }
            else if (mode == BiometricSlotCatalog.ModePerUse)
            {
#pragma warning disable CS0618 // Replaced by SetUserAuthenticationParameters on API 30+.
                builder.SetUserAuthenticationValidityDurationSeconds(-1);
            }
            else
            {
                builder.SetUserAuthenticationValidityDurationSeconds(TimedValiditySeconds);
#pragma warning restore CS0618
            }

            generator.Init(builder.Build());
            generator.GenerateKey();
        }

        private static KeyStore OpenKeyStore()
        {
            KeyStore keyStore = KeyStore.GetInstance(KeyStoreName);
            keyStore.Load(null);
            return keyStore;
        }

        private static bool KeyExists(string alias)
        {
            return OpenKeyStore().ContainsAlias(alias);
        }

        private static IKey LoadKey(string alias)
        {
            return OpenKeyStore().GetKey(alias, null);
        }

        private static void DeleteKey(string alias)
        {
            KeyStore keyStore = OpenKeyStore();
            if (keyStore.ContainsAlias(alias))
                keyStore.DeleteEntry(alias);
        }

        private void Wipe()
        {
            lock (_catalogGate)
            {
                BiometricSlotCatalog catalog = LoadCatalog();
                if (catalog != null)
                    DeleteKey(catalog.Alias);
                DeleteKey(PerUseAlias);
                DeleteKey(TimedAlias);
                _catalog = null;
                _catalogLoaded = false;
                try
                {
                string path = CatalogPath();
                if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Error("Biometric", "Could not delete biometric catalog", ex);
                }
            }
        }

        private BiometricSlotCatalog LoadCatalog()
        {
            if (_catalogLoaded)
                return _catalog;
            _catalogLoaded = true;
            _catalog = null;
            try
            {
                string path = CatalogPath();
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
                    return null;
                if (!BiometricSlotCatalog.TryParse(System.IO.File.ReadAllText(path), out BiometricSlotCatalog catalog))
                    return null;
                _catalog = catalog;
                return _catalog;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Biometric", "Could not read biometric catalog", ex);
                return null;
            }
        }

        private void SaveCatalog(BiometricSlotCatalog catalog)
        {
            string path = CatalogPath();
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("App storage is not available.");
            string temporary = path + ".tmp";
            System.IO.File.WriteAllText(temporary, catalog.Serialize());
            System.IO.File.Move(temporary, path, overwrite: true);
            _catalog = catalog;
            _catalogLoaded = true;
        }

        private string CatalogPath()
        {
            Java.IO.File directory = ResolveContext()?.FilesDir;
            if (directory == null || string.IsNullOrEmpty(directory.AbsolutePath))
                return null;
            return Path.Combine(directory.AbsolutePath, CatalogFileName);
        }

        private Context ResolveContext()
        {
            return _appContext?.Context ?? AndroidApplication.Context;
        }

        private Activity ResolveActivity()
        {
            Activity host = PromptHost;
            if (IsUsable(host))
                return host;
            Activity current = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;
            if (IsUsable(current))
                return current;
            Activity root = _appContext?.RootActivity;
            if (IsUsable(root))
                return root;
            return null;
        }

        private static bool IsUsable(Activity activity)
        {
            return activity != null && !activity.IsFinishing && !activity.IsDestroyed;
        }

        private bool TryBeginPrompt()
        {
            lock (_promptGate)
            {
                if (_session != null)
                    return false;
                _session = new PromptSession();
                return true;
            }
        }

        private void EndPrompt()
        {
            lock (_promptGate)
            {
                _session = null;
            }
        }

        private static BiometricAvailability MapAvailability(BiometricCode code)
        {
            if (code == BiometricCode.Success)
                return BiometricAvailability.Available;
            if (code == BiometricCode.ErrorNoneEnrolled)
                return BiometricAvailability.NoneEnrolled;
            if (code == BiometricCode.ErrorHwUnavailable || code == BiometricCode.ErrorSecurityUpdateRequired)
                return BiometricAvailability.HardwareUnavailable;
            return BiometricAvailability.Unsupported;
        }

#pragma warning disable CS0618 // FingerprintManager is the biometric API on Android 7.
        private static BiometricAvailability FingerprintAvailability(Context context)
        {
            var manager = context.GetSystemService(Context.FingerprintService) as FingerprintManager;
            if (manager == null || !manager.IsHardwareDetected)
                return BiometricAvailability.Unsupported;
            if (!manager.HasEnrolledFingerprints)
                return BiometricAvailability.NoneEnrolled;
            return BiometricAvailability.Available;
        }
#pragma warning restore CS0618

        private static bool IsPermanentlyInvalidated(Exception exception)
        {
            return ContainsException<KeyPermanentlyInvalidatedException>(exception);
        }

        private static bool IsUserNotAuthenticated(Exception exception)
        {
            return ContainsException<UserNotAuthenticatedException>(exception);
        }

        private static bool ContainsException<TException>(Exception exception)
            where TException : Exception
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is TException)
                    return true;
            }
            return false;
        }

        private static bool IsSlotId(string slotId)
        {
            return slotId == BiometricSecretSlots.Vault || slotId == BiometricSecretSlots.Safes;
        }

        private static BiometricAuthStatus MapBiometricError(BiometricErrorCode code)
        {
            if (code == BiometricErrorCode.Canceled || code == BiometricErrorCode.UserCanceled || code == BiometricErrorCode.Timeout)
                return BiometricAuthStatus.Cancelled;
            if (code == BiometricErrorCode.Lockout || code == BiometricErrorCode.LockoutPermanent)
                return BiometricAuthStatus.Lockout;
            if (code == BiometricErrorCode.HwNotPresent || code == BiometricErrorCode.HwUnavailable || code == BiometricErrorCode.NoBiometrics)
                return BiometricAuthStatus.Unavailable;
            return BiometricAuthStatus.Failed;
        }

        private static BiometricAuthStatus MapFingerprintError(FingerprintState code)
        {
            if (code == FingerprintState.ErrorCanceled || code == FingerprintState.ErrorUserCanceled || code == FingerprintState.ErrorTimeout)
                return BiometricAuthStatus.Cancelled;
            if (code == FingerprintState.ErrorLockout || code == FingerprintState.ErrorLockoutPermanent)
                return BiometricAuthStatus.Lockout;
            if (code == FingerprintState.ErrorHwNotPresent || code == FingerprintState.ErrorHwUnavailable || code == FingerprintState.ErrorNoFingerprints)
                return BiometricAuthStatus.Unavailable;
            return BiometricAuthStatus.Failed;
        }

        private sealed class CryptoPayload
        {
            public BiometricAuthStatus Status { get; private set; }

            public byte[] Iv { get; private set; }

            public byte[] Data { get; private set; }

            public bool KeyInvalidated { get; private set; }

            public bool SwitchToTimed { get; private set; }

            public static CryptoPayload Ok(byte[] iv, byte[] data)
            {
                return new CryptoPayload
                {
                    Status = BiometricAuthStatus.Success,
                    Iv = CopyBytes(iv),
                    Data = CopyBytes(data),
                };
            }

            private static byte[] CopyBytes(byte[] value)
            {
                if (value == null)
                    return null;
                var copy = new byte[value.Length];
                Buffer.BlockCopy(value, 0, copy, 0, value.Length);
                return copy;
            }

            public static CryptoPayload Failed(BiometricAuthStatus status)
            {
                return new CryptoPayload { Status = status };
            }

            public static CryptoPayload Invalidated()
            {
                return new CryptoPayload { Status = BiometricAuthStatus.KeyInvalidated, KeyInvalidated = true };
            }

            public static CryptoPayload SwitchTimed()
            {
                return new CryptoPayload { Status = BiometricAuthStatus.Error, SwitchToTimed = true };
            }
        }

        private sealed class PromptSession
        {
            public TaskCompletionSource<CryptoPayload> Completion { get; set; }

            public CancellationSignal Signal { get; set; }

            public Cipher PreparedCipher { get; set; }

            public Func<Cipher, CryptoPayload> Operation { get; set; }

            public BiometricPrompt Prompt { get; set; }

            public AlertDialog Dialog { get; set; }

            public object Callback { get; set; }

            public MainExecutor Executor { get; set; }

            public NegativeListener Negative { get; set; }
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
        [Preserve(AllMembers = true)]
        private sealed class MainExecutor : Java.Lang.Object, IExecutor
        {
            private readonly Handler _handler;

            public MainExecutor(Handler handler)
            {
                _handler = handler;
            }

            public void Execute(Java.Lang.IRunnable command)
            {
                if (command != null)
                    _handler.Post(command);
            }
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
        [Preserve(AllMembers = true)]
        private sealed class NegativeListener : Java.Lang.Object, IDialogInterfaceOnClickListener
        {
            private readonly Action _action;

            public NegativeListener(Action action)
            {
                _action = action;
            }

            public void OnClick(IDialogInterface dialog, int which)
            {
                _action?.Invoke();
            }
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
        [Preserve(AllMembers = true)]
        private sealed class CancelListener : Java.Lang.Object, IDialogInterfaceOnCancelListener
        {
            private readonly Action _action;

            public CancelListener(Action action)
            {
                _action = action;
            }

            public void OnCancel(IDialogInterface dialog)
            {
                _action?.Invoke();
            }
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
        [Preserve(AllMembers = true)]
        private sealed class BiometricCallback : BiometricPrompt.AuthenticationCallback
        {
            private readonly BiometricSecretStore _store;
            private readonly PromptSession _session;

            public BiometricCallback(BiometricSecretStore store, PromptSession session)
            {
                _store = store;
                _session = session;
            }

            public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult result)
            {
                _store.CompleteSuccess(_session, result?.CryptoObject?.Cipher);
            }

            public override void OnAuthenticationError(BiometricErrorCode errorCode, Java.Lang.ICharSequence errString)
            {
                _store.CompleteStatus(_session, MapBiometricError(errorCode));
            }

            public override void OnAuthenticationFailed()
            {
                // The dialog stays up so the user can try again.
            }
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
        [Preserve(AllMembers = true)]
#pragma warning disable CS0618
        private sealed class FingerprintCallback : FingerprintManager.AuthenticationCallback
        {
            private readonly BiometricSecretStore _store;
            private readonly PromptSession _session;

            public FingerprintCallback(BiometricSecretStore store, PromptSession session)
            {
                _store = store;
                _session = session;
            }

            public override void OnAuthenticationSucceeded(FingerprintManager.AuthenticationResult result)
            {
                _store.CompleteSuccess(_session, null);
            }

            public override void OnAuthenticationError(FingerprintState errorCode, Java.Lang.ICharSequence errString)
            {
                _store.CompleteStatus(_session, MapFingerprintError(errorCode));
            }

            public override void OnAuthenticationFailed()
            {
            }
        }
#pragma warning restore CS0618
    }
}
