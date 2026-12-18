// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SilentNotes.Crypto;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <inheritdoc/>
    public class NoteSnapshotService : INoteSnapshotService
    {
        /// <summary>Maximum number of snapshots retained per note.</summary>
        public const int MaxSnapshotsPerNote = 20;

        private const string SnapshotsFolderName = "note_snapshots";
        private const string DeviceKeyPrefix = "d:";
        private const int SnapshotKeySize = 32;
        private const int EnvelopeVersion = 1;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };

        private readonly IDataProtectionService _dataProtectionService;
        private readonly ICryptoRandomService _randomService;
        private readonly string _rootDirectoryOverride;
        private readonly object _syncRoot = new object();

        /// <summary>
        /// Initializes a new instance of the <see cref="NoteSnapshotService"/> class using the
        /// default anote storage root.
        /// </summary>
        /// <param name="dataProtectionService">Protects the per-note snapshot key with the OS keystore.</param>
        /// <param name="randomService">Source of the per-note snapshot key.</param>
        public NoteSnapshotService(IDataProtectionService dataProtectionService, ICryptoRandomService randomService)
            : this(dataProtectionService, randomService, null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="NoteSnapshotService"/> class with a custom
        /// directory (primarily for unit tests).
        /// </summary>
        /// <param name="dataProtectionService">Protects the per-note snapshot key with the OS keystore.</param>
        /// <param name="randomService">Source of the per-note snapshot key.</param>
        /// <param name="rootDirectoryOverride">Directory that stores snapshot files, or null for the default.</param>
        public NoteSnapshotService(
            IDataProtectionService dataProtectionService,
            ICryptoRandomService randomService,
            string rootDirectoryOverride)
        {
            if (dataProtectionService == null)
                throw new ArgumentNullException(nameof(dataProtectionService));
            if (randomService == null)
                throw new ArgumentNullException(nameof(randomService));

            _dataProtectionService = dataProtectionService;
            _randomService = randomService;
            _rootDirectoryOverride = rootDirectoryOverride;
        }

        /// <inheritdoc/>
        public IReadOnlyList<NoteSnapshotEntry> ListSnapshots(Guid noteId)
        {
            if (noteId == Guid.Empty)
                return Array.Empty<NoteSnapshotEntry>();

            lock (_syncRoot)
            {
                return LoadInternal(noteId);
            }
        }

        /// <inheritdoc/>
        public bool TrySaveSnapshot(Guid noteId, string htmlContent, bool skipIfDuplicate = true)
        {
            if (noteId == Guid.Empty || string.IsNullOrWhiteSpace(htmlContent))
                return false;

            lock (_syncRoot)
            {
                List<NoteSnapshotEntry> entries = LoadInternal(noteId);
                if (skipIfDuplicate && entries.Count > 0 && string.Equals(entries[0].HtmlContent, htmlContent, StringComparison.Ordinal))
                    return false;

                string preview = NoteHtmlUtils.GetTitle(htmlContent);
                if (string.IsNullOrWhiteSpace(preview))
                    preview = "Untitled note";

                var entry = new NoteSnapshotEntry
                {
                    Id = Guid.NewGuid(),
                    CreatedUtc = DateTime.UtcNow,
                    HtmlContent = htmlContent,
                    TitlePreview = preview,
                    LengthChars = htmlContent.Length,
                };

                entries.Insert(0, entry);
                if (entries.Count > MaxSnapshotsPerNote)
                    entries.RemoveRange(MaxSnapshotsPerNote, entries.Count - MaxSnapshotsPerNote);

                return SaveInternal(noteId, entries);
            }
        }

        /// <inheritdoc/>
        public bool TryDeleteSnapshot(Guid noteId, Guid snapshotId)
        {
            if (noteId == Guid.Empty || snapshotId == Guid.Empty)
                return false;

            lock (_syncRoot)
            {
                List<NoteSnapshotEntry> entries = LoadInternal(noteId);
                int removed = entries.RemoveAll(e => e.Id == snapshotId);
                if (removed == 0)
                    return false;
                return SaveInternal(noteId, entries);
            }
        }

        /// <inheritdoc/>
        public void ClearSnapshots(Guid noteId)
        {
            if (noteId == Guid.Empty)
                return;

            lock (_syncRoot)
            {
                try
                {
                    string path = GetSnapshotFilePath(noteId);
                    if (File.Exists(path))
                        File.Delete(path);
                    string tempPath = path + ".tmp";
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                }
            }
        }

        private List<NoteSnapshotEntry> LoadInternal(Guid noteId)
        {
            try
            {
                string path = GetSnapshotFilePath(noteId);
                if (!File.Exists(path))
                    return new List<NoteSnapshotEntry>();

                string payload = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(payload))
                    return new List<NoteSnapshotEntry>();

                if (TryReadEnvelope(payload, out SnapshotFileEnvelope envelope))
                    return ParseEntries(DecryptPayload(envelope));

                // Files written before encryption was added are a JSON array. Rewrite them
                // encrypted so unlocked HTML does not stay on shared storage.
                List<NoteSnapshotEntry> legacy = ParseEntries(payload);
                if (legacy.Count > 0)
                    SaveInternal(noteId, legacy);
                return legacy;
            }
            catch (Exception)
            {
                return new List<NoteSnapshotEntry>();
            }
        }

        private bool SaveInternal(Guid noteId, List<NoteSnapshotEntry> entries)
        {
            try
            {
                string json = JsonSerializer.Serialize(entries, JsonOptions);
                string protectedKey;
                byte[] key;
                if (!TryReadExistingKey(noteId, out key, out protectedKey))
                {
                    key = _randomService.GetRandomBytes(SnapshotKeySize);
                    protectedKey = DeviceKeyPrefix + _dataProtectionService.Protect(key);
                }

                byte[] cipher = CreateCryptor().Encrypt(
                    Encoding.UTF8.GetBytes(json),
                    key,
                    BouncyCastleXChaCha20.CryptoAlgorithmName);
                var envelope = new SnapshotFileEnvelope
                {
                    Version = EnvelopeVersion,
                    ProtectedKey = protectedKey,
                    Cipher = Convert.ToBase64String(cipher),
                };

                string dir = GetSnapshotsDirectory();
                Directory.CreateDirectory(dir);
                string path = GetSnapshotFilePath(noteId);
                string tempPath = path + ".tmp";
                string payload = JsonSerializer.Serialize(envelope, JsonOptions);
                File.WriteAllText(tempPath, payload, Encoding.UTF8);
                File.Move(tempPath, path, overwrite: true);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool TryReadExistingKey(Guid noteId, out byte[] key, out string protectedKey)
        {
            key = null;
            protectedKey = null;
            try
            {
                string path = GetSnapshotFilePath(noteId);
                if (!File.Exists(path))
                    return false;

                string payload = File.ReadAllText(path, Encoding.UTF8);
                if (!TryReadEnvelope(payload, out SnapshotFileEnvelope envelope))
                    return false;

                key = _dataProtectionService.Unprotect(envelope.ProtectedKey.Substring(DeviceKeyPrefix.Length));
                if (key == null || key.Length == 0)
                    return false;

                protectedKey = envelope.ProtectedKey;
                return true;
            }
            catch (Exception)
            {
                key = null;
                protectedKey = null;
                return false;
            }
        }

        private string DecryptPayload(SnapshotFileEnvelope envelope)
        {
            byte[] key = _dataProtectionService.Unprotect(envelope.ProtectedKey.Substring(DeviceKeyPrefix.Length));
            byte[] cipher = Convert.FromBase64String(envelope.Cipher);
            byte[] plain = CreateCryptor().Decrypt(cipher, key);
            return Encoding.UTF8.GetString(plain);
        }

        private static bool TryReadEnvelope(string payload, out SnapshotFileEnvelope envelope)
        {
            envelope = null;
            if (string.IsNullOrWhiteSpace(payload) || payload.TrimStart().StartsWith("[", StringComparison.Ordinal))
                return false;

            try
            {
                envelope = JsonSerializer.Deserialize<SnapshotFileEnvelope>(payload, JsonOptions);
            }
            catch (Exception)
            {
                return false;
            }

            return envelope != null
                && envelope.Version == EnvelopeVersion
                && !string.IsNullOrEmpty(envelope.ProtectedKey)
                && envelope.ProtectedKey.StartsWith(DeviceKeyPrefix, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(envelope.Cipher);
        }

        private static List<NoteSnapshotEntry> ParseEntries(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new List<NoteSnapshotEntry>();

            List<NoteSnapshotEntry> parsed = JsonSerializer.Deserialize<List<NoteSnapshotEntry>>(json, JsonOptions);
            return parsed?
                .Where(entry => entry != null && !string.IsNullOrEmpty(entry.HtmlContent))
                .OrderByDescending(entry => entry.CreatedUtc)
                .ToList() ?? new List<NoteSnapshotEntry>();
        }

        private ICryptor CreateCryptor()
        {
            return new Cryptor(NoteModel.CryptorPackageName, _randomService);
        }

        /// <summary>
        /// On-disk envelope. The snapshot list is encrypted with a per-note key. Only that key is
        /// passed through <see cref="IDataProtectionService"/>. The key stays in this local file
        /// and is not written into the synced note repository.
        /// </summary>
        private sealed class SnapshotFileEnvelope
        {
            public int Version { get; set; }

            public string ProtectedKey { get; set; }

            public string Cipher { get; set; }
        }

        private string GetSnapshotsDirectory()
        {
            if (!string.IsNullOrWhiteSpace(_rootDirectoryOverride))
                return _rootDirectoryOverride;
            return Path.Combine(AnotePaths.GetRootDirectory(), SnapshotsFolderName);
        }

        private string GetSnapshotFilePath(Guid noteId)
        {
            return Path.Combine(GetSnapshotsDirectory(), noteId.ToString("N") + ".json");
        }
    }
}
