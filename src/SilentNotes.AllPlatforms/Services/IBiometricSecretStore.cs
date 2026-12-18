// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading;
using System.Threading.Tasks;
using SilentNotes.Crypto;

namespace SilentNotes.Services
{
    /// <summary>
    /// Whether this device can gate a hardware key with a biometric prompt.
    /// </summary>
    public enum BiometricAvailability
    {
        /// <summary>This platform or device has no usable biometric hardware.</summary>
        Unsupported = 0,

        /// <summary>Hardware exists but is temporarily unavailable.</summary>
        HardwareUnavailable = 1,

        /// <summary>Hardware exists, but the user has not enrolled a strong biometric.</summary>
        NoneEnrolled = 2,

        /// <summary>A strong biometric can authorize a keystore key right now.</summary>
        Available = 3,
    }

    /// <summary>
    /// Outcome of a biometric protect or unprotect attempt.
    /// </summary>
    public enum BiometricAuthStatus
    {
        /// <summary>The biometric check succeeded.</summary>
        Success = 0,

        /// <summary>The user dismissed the prompt.</summary>
        Cancelled = 1,

        /// <summary>The biometric was not recognized, or the sensor reported a failure.</summary>
        Failed = 2,

        /// <summary>Too many attempts; the user must use the password or PIN.</summary>
        Lockout = 3,

        /// <summary>
        /// Enrolled biometrics changed, so the hardware key can no longer decrypt.
        /// The stored wrap has been removed.
        /// </summary>
        KeyInvalidated = 4,

        /// <summary>
        /// The wrap decrypted, but the secret no longer unlocks the vault or safe.
        /// The stored wrap has been removed.
        /// </summary>
        SecretRejected = 5,

        /// <summary>Biometric unlock is not available.</summary>
        Unavailable = 6,

        /// <summary>The keystore or prompt failed for another reason.</summary>
        Error = 7,
    }

    /// <summary>
    /// Labels shown on the system biometric dialog.
    /// </summary>
    public sealed class BiometricPromptText
    {
        /// <summary>Gets or sets the dialog title.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets the dialog description.</summary>
        public string Description { get; set; }

        /// <summary>Gets or sets the label of the button that falls back to a typed secret.</summary>
        public string Cancel { get; set; }
    }

    /// <summary>
    /// Decrypted bytes from a biometric-gated slot. Disposing wipes <see cref="Secret"/>.
    /// </summary>
    public sealed class BiometricUnprotectResult : IDisposable
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="BiometricUnprotectResult"/> class.
        /// </summary>
        public BiometricUnprotectResult(BiometricAuthStatus status, byte[] secret)
        {
            Status = status;
            Secret = secret;
        }

        /// <summary>Gets the prompt outcome.</summary>
        public BiometricAuthStatus Status { get; private set; }

        /// <summary>Gets the decrypted secret, or null unless <see cref="Status"/> is success.</summary>
        public byte[] Secret { get; private set; }

        /// <summary>Builds a result that carries no secret.</summary>
        public static BiometricUnprotectResult FromStatus(BiometricAuthStatus status)
        {
            return new BiometricUnprotectResult(status, null);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            byte[] secret = Secret;
            Secret = null;
            CryptoUtils.CleanArray(secret);
        }
    }

    /// <summary>
    /// Stores short secrets encrypted by an Android hardware key that the user must
    /// authorize with a biometric prompt. Other platforms report <see cref="BiometricAvailability.Unsupported"/>.
    /// </summary>
    public interface IBiometricSecretStore
    {
        /// <summary>Gets a value indicating whether this platform implements biometric wrapping.</summary>
        bool IsSupported { get; }

        /// <summary>Checks whether a strong biometric can authorize the hardware key.</summary>
        BiometricAvailability GetAvailability();

        /// <summary>Gets a value indicating whether <paramref name="slotId"/> has a stored wrap.</summary>
        bool HasSecret(string slotId);

        /// <summary>
        /// Shows a biometric prompt and stores <paramref name="secret"/> under a hardware key.
        /// </summary>
        Task<BiometricAuthStatus> ProtectAsync(string slotId, byte[] secret, BiometricPromptText prompt, CancellationToken cancellationToken = default);

        /// <summary>
        /// Shows a biometric prompt and decrypts the secret stored in <paramref name="slotId"/>.
        /// </summary>
        Task<BiometricUnprotectResult> UnprotectAsync(string slotId, BiometricPromptText prompt, CancellationToken cancellationToken = default);

        /// <summary>Deletes one stored wrap. Does not require a biometric prompt.</summary>
        void Remove(string slotId);
    }
}
