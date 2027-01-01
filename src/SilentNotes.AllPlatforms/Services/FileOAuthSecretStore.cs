// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Stores File-tab OAuth pending requests and token responses in encrypted private storage.
    /// </summary>
    public sealed class FileOAuthSecretStore
    {
        private readonly SecretFileStore _store;

        /// <summary>
        /// Initializes a new instance of the <see cref="FileOAuthSecretStore"/> class.
        /// </summary>
        public FileOAuthSecretStore(SecretFileStore store)
        {
            _store = store;
        }

        /// <summary>Gets the underlying encrypted secret file store.</summary>
        public SecretFileStore Store
        {
            get { return _store; }
        }

        /// <summary>Encrypts and saves the pending OAuth request (state and PKCE verifier).</summary>
        public bool TryWritePending(string json)
        {
            if (_store == null)
                return false;
            return _store.TryWriteText(AbroSecretMigration.OAuthPendingRelativePath, json);
        }

        /// <summary>Reads and decrypts the pending OAuth request.</summary>
        public bool TryReadPending(out string json)
        {
            json = null;
            if (_store == null || !_store.Exists(AbroSecretMigration.OAuthPendingRelativePath))
                return false;
            return _store.TryReadText(AbroSecretMigration.OAuthPendingRelativePath, out json);
        }

        /// <summary>Deletes the pending OAuth request.</summary>
        public bool TryDeletePending()
        {
            if (_store == null)
                return false;
            return _store.TryDelete(AbroSecretMigration.OAuthPendingRelativePath);
        }

        /// <summary>Encrypts and saves the OAuth token response for a location.</summary>
        public bool TryWriteResponse(string locationId, string json)
        {
            if (_store == null)
                return false;
            return _store.TryWriteText(AbroSecretMigration.GetOAuthResponseRelativePath(locationId), json);
        }

        /// <summary>Reads and decrypts the OAuth token response for a location.</summary>
        public bool TryReadResponse(string locationId, out string json)
        {
            json = null;
            if (_store == null)
                return false;
            string relativePath = AbroSecretMigration.GetOAuthResponseRelativePath(locationId);
            if (!_store.Exists(relativePath))
                return false;
            return _store.TryReadText(relativePath, out json);
        }

        /// <summary>Deletes the OAuth token response for a location.</summary>
        public bool TryDeleteLocation(string locationId)
        {
            if (_store == null)
                return false;
            return _store.TryDelete(AbroSecretMigration.GetOAuthResponseRelativePath(locationId));
        }
    }
}
