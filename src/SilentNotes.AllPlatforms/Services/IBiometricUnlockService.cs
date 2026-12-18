// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Security;
using System.Threading.Tasks;

namespace SilentNotes.Services
{
    /// <summary>
    /// Well-known slot ids for biometric wraps. The wrapped value is the same secret the user
    /// would otherwise type: the vault master password, or the password that opens safes.
    /// </summary>
    public static class BiometricSecretSlots
    {
        /// <summary>Vault master password.</summary>
        public const string Vault = "vault";

        /// <summary>Password used to open note safes.</summary>
        public const string Safes = "safes";
    }

    /// <summary>
    /// A safe password read from the biometric store. Disposing clears the <see cref="Secret"/>.
    /// </summary>
    public sealed class BiometricSecretResult : IDisposable
    {
        private SecureString _secret;

        private BiometricSecretResult(BiometricAuthStatus status, SecureString secret)
        {
            Status = status;
            _secret = secret;
        }

        /// <summary>Gets the prompt outcome.</summary>
        public BiometricAuthStatus Status { get; private set; }

        /// <summary>Gets the unwrapped password, or null when <see cref="Status"/> is not success.</summary>
        public SecureString Secret
        {
            get { return _secret; }
        }

        /// <summary>Builds a successful result. The caller owns <paramref name="secret"/>.</summary>
        public static BiometricSecretResult Success(SecureString secret)
        {
            return new BiometricSecretResult(BiometricAuthStatus.Success, secret);
        }

        /// <summary>Builds a result that carries no password.</summary>
        public static BiometricSecretResult FromStatus(BiometricAuthStatus status)
        {
            return new BiometricSecretResult(status, null);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            SecureString secret = _secret;
            _secret = null;
            if (secret != null)
                secret.Dispose();
        }
    }

    /// <summary>
    /// Enables fingerprint or face unlock for the password vault and for note safes.
    /// Typing the master password, PIN, or safe password always remains available.
    /// </summary>
    public interface IBiometricUnlockService
    {
        /// <summary>Gets a value indicating whether this platform can store a biometric wrap.</summary>
        bool IsSupported { get; }

        /// <summary>Gets the current biometric hardware state.</summary>
        BiometricAvailability Availability { get; }

        /// <summary>Gets a value indicating whether the user can enroll a wrap right now.</summary>
        bool CanEnroll { get; }

        /// <summary>Gets a value indicating whether the vault master password is wrapped.</summary>
        bool HasVaultSecret { get; }

        /// <summary>Gets a value indicating whether a safe password is wrapped.</summary>
        bool HasSafeSecret { get; }

        /// <summary>Wraps the vault master password after a biometric prompt.</summary>
        Task<BiometricAuthStatus> EnableVaultAsync(SecureString masterPassword, BiometricPromptText prompt);

        /// <summary>Forgets the vault wrap. The vault file itself is unchanged.</summary>
        void DisableVault();

        /// <summary>
        /// Prompts for a biometric and unlocks the vault with the unwrapped master password.
        /// A second call made while a prompt is already showing waits for that prompt.
        /// </summary>
        Task<BiometricAuthStatus> TryUnlockVaultAsync(BiometricPromptText prompt);

        /// <summary>Wraps the safe password after a biometric prompt.</summary>
        Task<BiometricAuthStatus> EnableSafeAsync(SecureString password, BiometricPromptText prompt);

        /// <summary>Forgets the safe-password wrap. Open safes stay open.</summary>
        void DisableSafe();

        /// <summary>Prompts for a biometric and returns the unwrapped safe password.</summary>
        Task<BiometricSecretResult> TryReadSafePasswordAsync(BiometricPromptText prompt);
    }

    /// <summary>Localized labels for the system biometric dialog.</summary>
    public static class BiometricPrompts
    {
        /// <summary>Prompt used to unlock an existing wrap.</summary>
        public static BiometricPromptText Unlock(ILanguageService language)
        {
            return new BiometricPromptText
            {
                Title = language["biometric_prompt_title"],
                Description = language["biometric_prompt_unlock"],
                Cancel = language["biometric_use_password"],
            };
        }

        /// <summary>Prompt used the first time a secret is wrapped.</summary>
        public static BiometricPromptText Enroll(ILanguageService language)
        {
            return new BiometricPromptText
            {
                Title = language["biometric_prompt_title"],
                Description = language["biometric_prompt_enroll"],
                Cancel = language["cancel"],
            };
        }
    }
}
