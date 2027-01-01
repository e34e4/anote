// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// Moves legacy plaintext Abro/File secrets out of shared storage into encrypted private
    /// files and removes the legacy copies after verification.
    /// </summary>
    public static class AbroSecretMigration
    {
        /// <summary>Relative private path of the Abro AI store.</summary>
        public const string AiStoreRelativePath = "abro/ai/store.json";

        /// <summary>Relative private path of the Abro browser settings.</summary>
        public const string BrowserSettingsRelativePath = "abro/browser-settings.json";

        /// <summary>Relative private directory of encrypted cookie dumps.</summary>
        public const string CookiesRelativeDirectory = "abro/cookies";

        /// <summary>Relative private directory of File-tab OAuth secrets.</summary>
        public const string FileOAuthRelativeRoot = "file";

        /// <summary>Relative private path of the pending File-tab OAuth request.</summary>
        public const string OAuthPendingRelativePath = "file/oauth_pending.json";

        /// <summary>File name of the legacy pending File-tab OAuth request.</summary>
        public const string OAuthPendingFileName = "oauth_pending.json";

        /// <summary>File name of the legacy File-tab OAuth response.</summary>
        public const string OAuthResponseFileName = "oauth_response.json";

        private const string AbroFolderName = "abro";
        private const string CookiesFolderName = "cookies";
        private const string FileFolderName = "file";

        /// <summary>Gets the relative encrypted path for a cookie dump file.</summary>
        public static string GetCookieRelativePath(string hostOrFileName)
        {
            return CookiesRelativeDirectory + "/" + SanitizeSegment(hostOrFileName);
        }

        /// <summary>Gets the relative encrypted path for a File-tab OAuth response.</summary>
        public static string GetOAuthResponseRelativePath(string locationId)
        {
            return FileOAuthRelativeRoot + "/" + SanitizeSegment(locationId) + "/" + OAuthResponseFileName;
        }

        /// <summary>Migrates <c>abro/ai/store.json</c> from legacy Abro roots.</summary>
        public static bool MigrateAbroAiStore(SecretFileStore store, IEnumerable<string> legacyAbroRoots)
        {
            if (store == null)
                return false;
            return MigrateSingleFile(
                store,
                AiStoreRelativePath,
                EnumerateLegacyAbroRoots(legacyAbroRoots).Select(root => Path.Combine(root, "ai", "store.json")));
        }

        /// <summary>Migrates <c>abro/browser-settings.json</c> from legacy Abro roots.</summary>
        public static bool MigrateAbroBrowserSettings(SecretFileStore store, IEnumerable<string> legacyAbroRoots)
        {
            if (store == null)
                return false;
            return MigrateSingleFile(
                store,
                BrowserSettingsRelativePath,
                EnumerateLegacyAbroRoots(legacyAbroRoots).Select(root => Path.Combine(root, "browser-settings.json")));
        }

        /// <summary>Migrates <c>abro/cookies/*.txt</c> from legacy Abro roots.</summary>
        public static bool MigrateAbroCookies(SecretFileStore store, IEnumerable<string> legacyAbroRoots)
        {
            if (store == null)
                return false;

            bool allOk = true;
            foreach (string abroRoot in EnumerateLegacyAbroRoots(legacyAbroRoots))
            {
                string cookiesDir = Path.Combine(abroRoot, CookiesFolderName);
                if (!Directory.Exists(cookiesDir))
                    continue;

                string[] files;
                try
                {
                    files = Directory.GetFiles(cookiesDir);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Secrets", "Could not enumerate legacy cookies directory '" + cookiesDir + "'", ex);
                    allOk = false;
                    continue;
                }

                foreach (string file in files)
                {
                    string fileName = Path.GetFileName(file);
                    if (string.IsNullOrWhiteSpace(fileName))
                        continue;

                    string relativePath = GetCookieRelativePath(fileName);
                    store.TryMigrateLegacyFile(file, relativePath, out SecretFileMigrationOutcome outcome);
                    if (outcome == SecretFileMigrationOutcome.Failed)
                        allOk = false;
                }
            }

            return allOk;
        }

        /// <summary>
        /// Migrates File-tab OAuth pending and response files from legacy
        /// <c>anote/file</c> roots.
        /// </summary>
        public static bool MigrateFileOAuth(SecretFileStore store, IEnumerable<string> legacyAnoteRoots)
        {
            if (store == null)
                return false;

            bool allOk = true;
            foreach (string anoteRoot in EnumerateLegacyAnoteRoots(legacyAnoteRoots))
            {
                string fileDir = Path.Combine(anoteRoot, FileFolderName);
                if (!Directory.Exists(fileDir))
                    continue;

                string pendingPath = Path.Combine(fileDir, OAuthPendingFileName);
                store.TryMigrateLegacyFile(pendingPath, OAuthPendingRelativePath, out SecretFileMigrationOutcome pendingOutcome);
                if (pendingOutcome == SecretFileMigrationOutcome.Failed)
                    allOk = false;

                string[] locationDirs;
                try
                {
                    locationDirs = Directory.GetDirectories(fileDir);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Secrets", "Could not enumerate legacy OAuth directory '" + fileDir + "'", ex);
                    allOk = false;
                    continue;
                }

                foreach (string locationDir in locationDirs)
                {
                    string responsePath = Path.Combine(locationDir, OAuthResponseFileName);
                    if (!File.Exists(responsePath))
                        continue;

                    string locationId = Path.GetFileName(locationDir);
                    string relativePath = GetOAuthResponseRelativePath(locationId);
                    store.TryMigrateLegacyFile(responsePath, relativePath, out SecretFileMigrationOutcome outcome);
                    if (outcome == SecretFileMigrationOutcome.Failed)
                        allOk = false;
                }
            }

            return allOk;
        }

        /// <summary>Removes legacy plaintext cookie dumps from all legacy Abro roots.</summary>
        public static bool DeleteLegacyCookies(IEnumerable<string> legacyAbroRoots)
        {
            bool allOk = true;
            foreach (string abroRoot in EnumerateLegacyAbroRoots(legacyAbroRoots))
            {
                string cookiesDir = Path.Combine(abroRoot, CookiesFolderName);
                if (!Directory.Exists(cookiesDir))
                    continue;
                if (!SecretFileStore.TryDeleteLegacyDirectory(cookiesDir))
                    allOk = false;
            }

            return allOk;
        }

        /// <summary>Removes legacy plaintext OAuth files for one location.</summary>
        public static bool DeleteLegacyOAuthLocation(string locationId, IEnumerable<string> legacyAnoteRoots)
        {
            if (string.IsNullOrWhiteSpace(locationId))
                return true;

            bool allOk = true;
            string safeId = SanitizeSegment(locationId);
            foreach (string anoteRoot in EnumerateLegacyAnoteRoots(legacyAnoteRoots))
            {
                string locationDir = Path.Combine(anoteRoot, FileFolderName, safeId);
                if (Directory.Exists(locationDir) && !SecretFileStore.TryDeleteLegacyDirectory(locationDir))
                    allOk = false;
            }

            return allOk;
        }

        /// <summary>Removes the legacy pending OAuth request from all legacy roots.</summary>
        public static bool DeleteLegacyOAuthPending(IEnumerable<string> legacyAnoteRoots)
        {
            bool allOk = true;
            foreach (string anoteRoot in EnumerateLegacyAnoteRoots(legacyAnoteRoots))
            {
                string pendingPath = Path.Combine(anoteRoot, FileFolderName, OAuthPendingFileName);
                if (File.Exists(pendingPath) && !SecretFileStore.TryDeleteLegacyFile(pendingPath))
                    allOk = false;
            }

            return allOk;
        }

        /// <summary>Normalizes a file name or id into one safe path segment.</summary>
        public static string SanitizeSegment(string value)
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return "unknown";

            foreach (char invalid in Path.GetInvalidFileNameChars())
                trimmed = trimmed.Replace(invalid, '_');
            trimmed = trimmed.Replace('/', '_').Replace('\\', '_');
            if (trimmed == "." || trimmed == "..")
                return "unknown";
            return trimmed;
        }

        private static bool MigrateSingleFile(
            SecretFileStore store,
            string relativePath,
            IEnumerable<string> legacyPaths)
        {
            bool allOk = true;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string legacyPath in legacyPaths)
            {
                if (string.IsNullOrWhiteSpace(legacyPath) || !seen.Add(legacyPath))
                    continue;

                store.TryMigrateLegacyFile(legacyPath, relativePath, out SecretFileMigrationOutcome outcome);
                if (outcome == SecretFileMigrationOutcome.Failed)
                    allOk = false;
            }

            return allOk;
        }

        private static IEnumerable<string> EnumerateLegacyAbroRoots(IEnumerable<string> legacyAbroRoots)
        {
            return EnumerateDistinct(legacyAbroRoots);
        }

        private static IEnumerable<string> EnumerateLegacyAnoteRoots(IEnumerable<string> legacyAnoteRoots)
        {
            return EnumerateDistinct(legacyAnoteRoots);
        }

        private static IEnumerable<string> EnumerateDistinct(IEnumerable<string> roots)
        {
            if (roots == null)
                return Enumerable.Empty<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                string full = root.Trim();
                if (seen.Add(full))
                    result.Add(full);
            }

            return result;
        }
    }
}
