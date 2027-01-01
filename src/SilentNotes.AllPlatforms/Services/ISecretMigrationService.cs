// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Runs the one-time/idempotent migration of legacy shared-storage secrets into encrypted
    /// app-private storage.
    /// </summary>
    public interface ISecretMigrationService
    {
        /// <summary>Migrates all known legacy secret files and removes the legacy copies.</summary>
        void MigrateAll();
    }
}
