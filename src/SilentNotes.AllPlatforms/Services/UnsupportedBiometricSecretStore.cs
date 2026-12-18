// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Threading;
using System.Threading.Tasks;

namespace SilentNotes.Services
{
    /// <summary>
    /// Biometric store used on platforms that have no hardware-backed biometric prompt.
    /// Password and PIN unlock are unchanged.
    /// </summary>
    public sealed class UnsupportedBiometricSecretStore : IBiometricSecretStore
    {
        /// <inheritdoc/>
        public bool IsSupported
        {
            get { return false; }
        }

        /// <inheritdoc/>
        public BiometricAvailability GetAvailability()
        {
            return BiometricAvailability.Unsupported;
        }

        /// <inheritdoc/>
        public bool HasSecret(string slotId)
        {
            return false;
        }

        /// <inheritdoc/>
        public Task<BiometricAuthStatus> ProtectAsync(string slotId, byte[] secret, BiometricPromptText prompt, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(BiometricAuthStatus.Unavailable);
        }

        /// <inheritdoc/>
        public Task<BiometricUnprotectResult> UnprotectAsync(string slotId, BiometricPromptText prompt, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(BiometricUnprotectResult.FromStatus(BiometricAuthStatus.Unavailable));
        }

        /// <inheritdoc/>
        public void Remove(string slotId)
        {
        }
    }
}
