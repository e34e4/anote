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
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <inheritdoc/>
    public class NoteSnapshotService : INoteSnapshotService
    {
        /// <summary>Maximum number of snapshots retained per note.</summary>
        public const int MaxSnapshotsPerNote = 20;

        private const string SnapshotsFolderName = "note_snapshots";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };

        private readonly string _rootDirectoryOverride;
        private readonly object _syncRoot = new object();

        /// <summary>
        /// Initializes a new instance of the <see cref="NoteSnapshotService"/> class using the
        /// default anote storage root.
        /// </summary>
        public NoteSnapshotService()
            : this(null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="NoteSnapshotService"/> class with a custom
        /// directory (primarily for unit tests).
        /// </summary>
        public NoteSnapshotService(string rootDirectoryOverride)
        {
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

                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                    return new List<NoteSnapshotEntry>();

                List<NoteSnapshotEntry> parsed = JsonSerializer.Deserialize<List<NoteSnapshotEntry>>(json, JsonOptions);
                return parsed?
                    .Where(e => e != null && !string.IsNullOrEmpty(e.HtmlContent))
                    .OrderByDescending(e => e.CreatedUtc)
                    .ToList() ?? new List<NoteSnapshotEntry>();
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
                string dir = GetSnapshotsDirectory();
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, noteId.ToString("N") + ".json");
                string tempPath = path + ".tmp";
                string json = JsonSerializer.Serialize(entries, JsonOptions);
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, path, overwrite: true);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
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
