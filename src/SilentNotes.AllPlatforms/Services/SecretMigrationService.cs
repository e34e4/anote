// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <inheritdoc/>
    public sealed class SecretMigrationService : ISecretMigrationService
    {
        private readonly SecretFileStore _store;
        private readonly IReadOnlyList<string> _legacyAbroRoots;
        private readonly IReadOnlyList<string> _legacyAnoteRoots;

        /// <summary>
        /// Initializes a new instance of the <see cref="SecretMigrationService"/> class using
        /// the default private secret root and generated legacy roots.
        /// </summary>
        public SecretMigrationService(IDataProtectionService dataProtectionService)
            : this(
                dataProtectionService,
                AnotePaths.GetPrivateSecretRootDirectory(),
                AnotePaths.GetLegacyAbroRootDirectories(),
                AnotePaths.GetLegacyAnoteRootDirectories())
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SecretMigrationService"/> class with
        /// explicit roots (primarily for unit tests).
        /// </summary>
        public SecretMigrationService(
            IDataProtectionService dataProtectionService,
            string secretRootDirectory,
            IEnumerable<string> legacyAbroRoots,
            IEnumerable<string> legacyAnoteRoots)
        {
            if (dataProtectionService == null)
                throw new ArgumentNullException(nameof(dataProtectionService));

            _store = new SecretFileStore(dataProtectionService, secretRootDirectory);
            _legacyAbroRoots = CopyRoots(legacyAbroRoots);
            _legacyAnoteRoots = CopyRoots(legacyAnoteRoots);
        }

        /// <summary>Gets the encrypted secret store used by the migration.</summary>
        public SecretFileStore Store
        {
            get { return _store; }
        }

        /// <inheritdoc/>
        public void MigrateAll()
        {
            try
            {
                AbroSecretMigration.MigrateAbroAiStore(_store, _legacyAbroRoots);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "AI store migration failed", ex);
            }

            try
            {
                AbroSecretMigration.MigrateAbroBrowserSettings(_store, _legacyAbroRoots);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Browser settings migration failed", ex);
            }

            try
            {
                AbroSecretMigration.MigrateAbroCookies(_store, _legacyAbroRoots);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Cookie dump migration failed", ex);
            }

            try
            {
                AbroSecretMigration.MigrateFileOAuth(_store, _legacyAnoteRoots);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "OAuth secret migration failed", ex);
            }
        }

        private static IReadOnlyList<string> CopyRoots(IEnumerable<string> roots)
        {
            var result = new List<string>();
            if (roots == null)
                return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                string trimmed = root.Trim();
                if (seen.Add(trimmed))
                    result.Add(trimmed);
            }

            return result;
        }
    }
}
