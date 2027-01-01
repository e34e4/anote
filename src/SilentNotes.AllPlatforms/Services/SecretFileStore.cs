// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// Result of trying to move a legacy plaintext file into encrypted private storage.
    /// </summary>
    public enum SecretFileMigrationOutcome
    {
        /// <summary>Neither the legacy nor the private copy exists.</summary>
        NotFound = 0,

        /// <summary>The legacy file was encrypted into private storage and removed.</summary>
        Migrated = 1,

        /// <summary>The private copy already existed and is valid; any legacy copy was removed.</summary>
        AlreadyMigrated = 2,

        /// <summary>The legacy copy could not be migrated or the private copy is unreadable; the legacy copy is kept.</summary>
        Failed = 3,
    }

    /// <summary>
    /// Stores secret files in app-private, no-backup storage protected by
    /// <see cref="IDataProtectionService"/> (Android keystore / DPAPI).
    /// </summary>
    public sealed class SecretFileStore
    {
        private const int EnvelopeVersion = 1;
        private const string EnvelopeFormat = "anote-secret-v1";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };

        private readonly object _lock = new object();
        private readonly IDataProtectionService _dataProtectionService;
        private readonly string _rootDirectory;

        /// <summary>
        /// Initializes a new instance of the <see cref="SecretFileStore"/> class.
        /// </summary>
        /// <param name="dataProtectionService">Protects file contents with the OS keystore.</param>
        /// <param name="rootDirectory">App-private, no-backup directory for encrypted secret files.</param>
        public SecretFileStore(IDataProtectionService dataProtectionService, string rootDirectory)
        {
            if (dataProtectionService == null)
                throw new ArgumentNullException(nameof(dataProtectionService));
            if (string.IsNullOrWhiteSpace(rootDirectory))
                throw new ArgumentException("A secret storage root directory is required.", nameof(rootDirectory));

            _dataProtectionService = dataProtectionService;
            _rootDirectory = Path.GetFullPath(rootDirectory);
        }

        /// <summary>Gets the root directory containing encrypted secret files.</summary>
        public string RootDirectory
        {
            get { return _rootDirectory; }
        }

        /// <summary>
        /// Resolves a path relative to the secret root, rejecting paths escaping the root.
        /// </summary>
        public string GetPath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new ArgumentException("A relative path is required.", nameof(relativePath));

            string normalized = relativePath.Replace('\\', '/').TrimStart('/');
            string fullPath = Path.GetFullPath(Path.Combine(
                _rootDirectory,
                normalized.Replace('/', Path.DirectorySeparatorChar)));
            StringComparison comparison = System.OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!fullPath.StartsWith(_rootDirectory + Path.DirectorySeparatorChar, comparison)
                && !string.Equals(fullPath, _rootDirectory, comparison))
            {
                throw new ArgumentException("The path escapes the secret storage root.", nameof(relativePath));
            }

            return fullPath;
        }

        /// <summary>Returns whether the encrypted file exists.</summary>
        public bool Exists(string relativePath)
        {
            return File.Exists(GetPath(relativePath));
        }

        /// <summary>
        /// Encrypts and atomically writes the file. The encrypted temp file is decrypted and
        /// compared before it replaces the destination, so a failed write keeps any old copy.
        /// </summary>
        public bool TryWrite(string relativePath, byte[] unprotectedData, bool verify = true)
        {
            if (unprotectedData == null)
                return false;

            lock (_lock)
            {
                string tempPath = null;
                try
                {
                    string path = GetPath(relativePath);
                    string directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    string protectedData = _dataProtectionService.Protect(unprotectedData);
                    if (string.IsNullOrEmpty(protectedData))
                        return false;

                    string payload = JsonSerializer.Serialize(
                        new SecretFileEnvelope
                        {
                            Format = EnvelopeFormat,
                            Version = EnvelopeVersion,
                            ProtectedData = protectedData,
                        },
                        JsonOptions);

                    tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllText(tempPath, payload, Encoding.UTF8);

                    if (verify)
                    {
                        if (!TryReadFileUnlocked(tempPath, out byte[] readBack))
                            return false;
                        if (!ByteArraysEqual(readBack, unprotectedData))
                            return false;
                    }

                    File.Move(tempPath, path, overwrite: true);
                    tempPath = null;
                    return true;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Secrets", "Could not write encrypted secret file '" + relativePath + "'", ex);
                    return false;
                }
                finally
                {
                    if (!string.IsNullOrEmpty(tempPath))
                    {
                        try
                        {
                            if (File.Exists(tempPath))
                                File.Delete(tempPath);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            }
        }

        /// <summary>Encrypts and writes UTF-8 text.</summary>
        public bool TryWriteText(string relativePath, string text)
        {
            return TryWrite(relativePath, Encoding.UTF8.GetBytes(text ?? string.Empty));
        }

        /// <summary>Reads and decrypts the file. Returns false when missing or unreadable.</summary>
        public bool TryRead(string relativePath, out byte[] unprotectedData)
        {
            unprotectedData = null;
            lock (_lock)
            {
                try
                {
                    string path = GetPath(relativePath);
                    if (!File.Exists(path))
                        return false;
                    if (!TryReadFileUnlocked(path, out byte[] result))
                        return false;
                    unprotectedData = result;
                    return true;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Secrets", "Could not read encrypted secret file '" + relativePath + "'", ex);
                    return false;
                }
            }
        }

        /// <summary>Reads and decrypts UTF-8 text.</summary>
        public bool TryReadText(string relativePath, out string text)
        {
            text = null;
            if (!TryRead(relativePath, out byte[] bytes))
                return false;
            text = Encoding.UTF8.GetString(bytes);
            // Legacy files were written with File.WriteAllText(..., Encoding.UTF8), which can
            // leave a UTF-8 BOM. Preserve the bytes, but hand callers clean text.
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text.Substring(1);
            return true;
        }

        /// <summary>Deletes the encrypted file if it exists.</summary>
        public bool TryDelete(string relativePath)
        {
            lock (_lock)
            {
                try
                {
                    string path = GetPath(relativePath);
                    if (File.Exists(path))
                        File.Delete(path);
                    string directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                        TryDeleteEmptyDirectory(directory);
                    return true;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Secrets", "Could not delete encrypted secret file '" + relativePath + "'", ex);
                    return false;
                }
            }
        }

        /// <summary>Deletes a directory subtree below the secret root.</summary>
        public bool TryDeleteDirectory(string relativePath)
        {
            lock (_lock)
            {
                try
                {
                    string path = GetPath(relativePath);
                    if (Directory.Exists(path))
                        Directory.Delete(path, recursive: true);
                    return true;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Secrets", "Could not delete encrypted secret directory '" + relativePath + "'", ex);
                    return false;
                }
            }
        }

        /// <summary>
        /// Moves a legacy plaintext file into encrypted private storage. Only deletes the legacy
        /// file after the private copy has been written and verified. If the private copy exists
        /// but cannot be decrypted, the legacy file is kept intact.
        /// </summary>
        public bool TryMigrateLegacyFile(
            string legacyFilePath,
            string relativePath,
            out SecretFileMigrationOutcome outcome)
        {
            outcome = SecretFileMigrationOutcome.Failed;
            lock (_lock)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(legacyFilePath))
                    {
                        outcome = SecretFileMigrationOutcome.NotFound;
                        return false;
                    }

                    string destinationPath = GetPath(relativePath);
                    if (string.Equals(
                        Path.GetFullPath(legacyFilePath),
                        destinationPath,
                        System.OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        outcome = SecretFileMigrationOutcome.AlreadyMigrated;
                        return true;
                    }

                    bool destinationExists = File.Exists(destinationPath);
                    bool legacyExists = File.Exists(legacyFilePath);

                    if (destinationExists)
                    {
                        if (TryRead(relativePath, out _))
                        {
                            outcome = SecretFileMigrationOutcome.AlreadyMigrated;
                            if (legacyExists)
                                TryDeleteLegacyFile(legacyFilePath);
                            return true;
                        }

                        // An existing private file that cannot be decrypted must not be
                        // overwritten, and the legacy copy is kept so data is not lost.
                        outcome = SecretFileMigrationOutcome.Failed;
                        AnoteFileLog.Warn(
                            "Secrets",
                            "Existing encrypted secret file '" + relativePath + "' is unreadable; keeping legacy copy.");
                        return false;
                    }

                    if (!legacyExists)
                    {
                        outcome = SecretFileMigrationOutcome.NotFound;
                        return false;
                    }

                    byte[] legacyBytes;
                    try
                    {
                        legacyBytes = File.ReadAllBytes(legacyFilePath);
                    }
                    catch (Exception ex)
                    {
                        outcome = SecretFileMigrationOutcome.Failed;
                        AnoteFileLog.Warn("Secrets", "Could not read legacy secret file '" + legacyFilePath + "'", ex);
                        return false;
                    }

                    if (!TryWrite(relativePath, legacyBytes, verify: true))
                    {
                        outcome = SecretFileMigrationOutcome.Failed;
                        return false;
                    }

                    AlertMigratedIfNeeded(legacyFilePath, relativePath);
                    TryDeleteLegacyFile(legacyFilePath);
                    outcome = SecretFileMigrationOutcome.Migrated;
                    return true;
                }
                catch (Exception ex)
                {
                    outcome = SecretFileMigrationOutcome.Failed;
                    AnoteFileLog.Warn("Secrets", "Could not migrate legacy secret file '" + legacyFilePath + "'", ex);
                    return false;
                }
            }
        }

        /// <summary>Attempts to delete a legacy file, logging failures instead of throwing.</summary>
        public static bool TryDeleteLegacyFile(string legacyFilePath)
        {
            if (string.IsNullOrWhiteSpace(legacyFilePath))
                return true;
            try
            {
                if (File.Exists(legacyFilePath))
                    File.Delete(legacyFilePath);
                return true;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Could not remove legacy secret file '" + legacyFilePath + "'", ex);
                return false;
            }
        }

        /// <summary>Attempts to remove a directory tree of legacy plaintext files.</summary>
        public static bool TryDeleteLegacyDirectory(string legacyDirectoryPath)
        {
            if (string.IsNullOrWhiteSpace(legacyDirectoryPath))
                return true;
            try
            {
                if (Directory.Exists(legacyDirectoryPath))
                    Directory.Delete(legacyDirectoryPath, recursive: true);
                return true;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Could not remove legacy secret directory '" + legacyDirectoryPath + "'", ex);
                return false;
            }
        }

        private bool TryReadFileUnlocked(string path, out byte[] unprotectedData)
        {
            unprotectedData = null;
            try
            {
                if (!File.Exists(path))
                    return false;

                string payload = File.ReadAllText(path, Encoding.UTF8);
                SecretFileEnvelope envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<SecretFileEnvelope>(payload, JsonOptions);
                }
                catch (JsonException)
                {
                    return false;
                }

                if (envelope == null
                    || envelope.Version != EnvelopeVersion
                    || !string.Equals(envelope.Format, EnvelopeFormat, StringComparison.Ordinal)
                    || string.IsNullOrEmpty(envelope.ProtectedData))
                {
                    return false;
                }

                byte[] bytes = _dataProtectionService.Unprotect(envelope.ProtectedData);
                if (bytes == null)
                    return false;
                unprotectedData = bytes;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void AlertMigratedIfNeeded(string legacyFilePath, string relativePath)
        {
            try
            {
                AnoteFileLog.Info("Secrets", "Migrated legacy secret into encrypted private storage: " + relativePath + " (from " + legacyFilePath + ")");
            }
            catch (Exception)
            {
            }
        }

        private static void TryDeleteEmptyDirectory(string directory)
        {
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch (Exception)
            {
            }
        }

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }
            return true;
        }

        private sealed class SecretFileEnvelope
        {
            public string Format { get; set; }

            public int Version { get; set; }

            public string ProtectedData { get; set; }
        }
    }
}
