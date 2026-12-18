// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using SilentNotes.Crypto;
using VanillaCloudStorageClient;

namespace SilentNotes.Services
{
    /// <summary>
    /// Wraps the vault master password and the safe password with <see cref="IBiometricSecretStore"/>.
    /// </summary>
    public sealed class BiometricUnlockService : IBiometricUnlockService
    {
        private readonly IBiometricSecretStore _store;
        private readonly IPasswordVaultService _vault;
        private readonly object _gate = new object();
        private Task<BiometricAuthStatus> _vaultUnlock;

        /// <summary>
        /// Initializes a new instance of the <see cref="BiometricUnlockService"/> class.
        /// </summary>
        public BiometricUnlockService(IBiometricSecretStore store, IPasswordVaultService vault)
        {
            _store = store;
            _vault = vault;
        }

        /// <inheritdoc/>
        public bool IsSupported
        {
            get { return _store != null && _store.IsSupported; }
        }

        /// <inheritdoc/>
        public BiometricAvailability Availability
        {
            get
            {
                if (_store == null)
                    return BiometricAvailability.Unsupported;
                return _store.GetAvailability();
            }
        }

        /// <inheritdoc/>
        public bool CanEnroll
        {
            get { return Availability == BiometricAvailability.Available; }
        }

        /// <inheritdoc/>
        public bool HasVaultSecret
        {
            get { return _store != null && _store.HasSecret(BiometricSecretSlots.Vault); }
        }

        /// <inheritdoc/>
        public bool HasSafeSecret
        {
            get { return _store != null && _store.HasSecret(BiometricSecretSlots.Safes); }
        }

        /// <inheritdoc/>
        public async Task<BiometricAuthStatus> EnableVaultAsync(SecureString masterPassword, BiometricPromptText prompt)
        {
            if (!CanEnroll || masterPassword == null || masterPassword.Length < 1)
                return BiometricAuthStatus.Unavailable;
            byte[] bytes = Encode(masterPassword);
            try
            {
                return await _store.ProtectAsync(BiometricSecretSlots.Vault, bytes, prompt).ConfigureAwait(false);
            }
            finally
            {
                CryptoUtils.CleanArray(bytes);
            }
        }

        /// <inheritdoc/>
        public void DisableVault()
        {
            _store?.Remove(BiometricSecretSlots.Vault);
        }

        /// <inheritdoc/>
        public Task<BiometricAuthStatus> TryUnlockVaultAsync(BiometricPromptText prompt)
        {
            if (_store == null || _vault == null)
                return Task.FromResult(BiometricAuthStatus.Unavailable);

            lock (_gate)
            {
                // A recreated page awaits the prompt that is already on screen.
                if (_vaultUnlock != null && !_vaultUnlock.IsCompleted)
                    return _vaultUnlock;
                _vaultUnlock = UnlockVaultCoreAsync(prompt);
                return _vaultUnlock;
            }
        }

        /// <inheritdoc/>
        public async Task<BiometricAuthStatus> EnableSafeAsync(SecureString password, BiometricPromptText prompt)
        {
            if (!CanEnroll || password == null || password.Length < 1)
                return BiometricAuthStatus.Unavailable;
            byte[] bytes = Encode(password);
            try
            {
                return await _store.ProtectAsync(BiometricSecretSlots.Safes, bytes, prompt).ConfigureAwait(false);
            }
            finally
            {
                CryptoUtils.CleanArray(bytes);
            }
        }

        /// <inheritdoc/>
        public void DisableSafe()
        {
            _store?.Remove(BiometricSecretSlots.Safes);
        }

        /// <inheritdoc/>
        public async Task<BiometricSecretResult> TryReadSafePasswordAsync(BiometricPromptText prompt)
        {
            if (_store == null || !HasSafeSecret)
                return BiometricSecretResult.FromStatus(BiometricAuthStatus.Unavailable);

            using (BiometricUnprotectResult unprotected = await _store.UnprotectAsync(BiometricSecretSlots.Safes, prompt).ConfigureAwait(false))
            {
                if (unprotected.Status == BiometricAuthStatus.KeyInvalidated)
                {
                    _store.Remove(BiometricSecretSlots.Safes);
                    return BiometricSecretResult.FromStatus(BiometricAuthStatus.KeyInvalidated);
                }
                if (unprotected.Status != BiometricAuthStatus.Success || unprotected.Secret == null || unprotected.Secret.Length == 0)
                    return BiometricSecretResult.FromStatus(unprotected.Status);
                return BiometricSecretResult.Success(Decode(unprotected.Secret));
            }
        }

        private async Task<BiometricAuthStatus> UnlockVaultCoreAsync(BiometricPromptText prompt)
        {
            if (!HasVaultSecret)
                return BiometricAuthStatus.Unavailable;

            using (BiometricUnprotectResult unprotected = await _store.UnprotectAsync(BiometricSecretSlots.Vault, prompt).ConfigureAwait(false))
            {
                if (unprotected.Status == BiometricAuthStatus.KeyInvalidated)
                {
                    _store.Remove(BiometricSecretSlots.Vault);
                    return BiometricAuthStatus.KeyInvalidated;
                }
                if (unprotected.Status != BiometricAuthStatus.Success || unprotected.Secret == null || unprotected.Secret.Length == 0)
                    return unprotected.Status;

                SecureString masterPassword = Decode(unprotected.Secret);
                try
                {
                    if (_vault.UnlockWithMaster(masterPassword))
                        return BiometricAuthStatus.Success;

                    // The master password changed, or a synced vault replaced this one.
                    _store.Remove(BiometricSecretSlots.Vault);
                    return BiometricAuthStatus.SecretRejected;
                }
                finally
                {
                    masterPassword.Dispose();
                }
            }
        }

        private static byte[] Encode(SecureString secret)
        {
            return Encoding.UTF8.GetBytes(secret.SecureStringToString());
        }

        private static SecureString Decode(byte[] secret)
        {
            return CryptoUtils.StringToSecureString(Encoding.UTF8.GetString(secret));
        }
    }
}
