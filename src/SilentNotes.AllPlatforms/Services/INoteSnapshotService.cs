// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;

namespace SilentNotes.Services
{
    /// <summary>
    /// A lightweight local point-in-time snapshot of a note's HTML content.
    /// </summary>
    public sealed class NoteSnapshotEntry
    {
        /// <summary>Gets or sets the unique id of this snapshot.</summary>
        public Guid Id { get; set; }

        /// <summary>Gets or sets the UTC timestamp when the snapshot was captured.</summary>
        public DateTime CreatedUtc { get; set; }

        /// <summary>Gets or sets the note HTML captured in this snapshot.</summary>
        public string HtmlContent { get; set; }

        /// <summary>Gets or sets a short plain-text title preview for display.</summary>
        public string TitlePreview { get; set; }

        /// <summary>Gets or sets the character length of the captured HTML.</summary>
        public int LengthChars { get; set; }
    }

    /// <summary>
    /// Stores lightweight local version snapshots per note so accidental edits can be recovered.
    /// Snapshot files are encrypted at rest with a per-note key. That key is protected with
    /// <see cref="IDataProtectionService"/>, the same way attachment keys are protected for notes
    /// that are not inside a safe.
    /// </summary>
    public interface INoteSnapshotService
    {
        /// <summary>Lists all local snapshots for <paramref name="noteId"/>, newest first.</summary>
        IReadOnlyList<NoteSnapshotEntry> ListSnapshots(Guid noteId);

        /// <summary>
        /// Saves a new snapshot for <paramref name="noteId"/>. When <paramref name="skipIfDuplicate"/>
        /// is true, skips saving if the latest snapshot already has identical HTML content.
        /// </summary>
        bool TrySaveSnapshot(Guid noteId, string htmlContent, bool skipIfDuplicate = true);

        /// <summary>Deletes a single snapshot for <paramref name="noteId"/>.</summary>
        bool TryDeleteSnapshot(Guid noteId, Guid snapshotId);

        /// <summary>Removes all local snapshots for <paramref name="noteId"/>.</summary>
        void ClearSnapshots(Guid noteId);
    }
}
