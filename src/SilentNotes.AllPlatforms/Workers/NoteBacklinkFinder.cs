// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SilentNotes.Models;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Represents a note that references another note via an expanded <c>anote://note/...</c> link
    /// or an inline <c>[[Note title]]</c> shorthand.
    /// </summary>
    public sealed class NoteBacklinkEntry
    {
        /// <summary>Gets or sets the id of the linking note.</summary>
        public Guid NoteId { get; set; }

        /// <summary>Gets or sets the display title of the linking note.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets the note type so navigation opens the matching editor.</summary>
        public NoteType NoteType { get; set; }

        /// <summary>Gets or sets the last modified timestamp of the linking note.</summary>
        public DateTime ModifiedAt { get; set; }
    }

    /// <summary>
    /// Finds all active notes in a repository that link to a given target note.
    /// </summary>
    public static class NoteBacklinkFinder
    {
        private static readonly Regex InlineNoteLinkRegex = new Regex(
            @"\[\[([^\[\]\r\n]{1,200})\]\]",
            RegexOptions.Compiled);

        /// <summary>
        /// Returns all non-recycled, non-encrypted notes (excluding the target note itself) that
        /// reference <paramref name="targetNoteId"/> via <c>anote://note/...</c> or reference
        /// <paramref name="targetNoteTitle"/> via <c>[[Title]]</c>.
        /// </summary>
        public static List<NoteBacklinkEntry> FindBacklinks(
            Guid targetNoteId,
            string targetNoteTitle,
            NoteRepositoryModel repository)
        {
            var result = new List<NoteBacklinkEntry>();
            if (targetNoteId == Guid.Empty || repository?.Notes == null)
                return result;

            string needleCompact = NoteLinkExpander.NoteLinkPrefix + targetNoteId.ToString("N");
            string needleDashed = NoteLinkExpander.NoteLinkPrefix + targetNoteId.ToString("D");
            string normalizedTitle = string.IsNullOrWhiteSpace(targetNoteTitle) ? null : targetNoteTitle.Trim();

            foreach (NoteModel note in repository.Notes)
            {
                if (note == null || note.InRecyclingBin || note.Id == targetNoteId)
                    continue;

                // Encrypted notes hold ciphertext in HtmlContent and cannot be scanned directly.
                if (note.SafeId.HasValue && note.SafeId.Value != Guid.Empty)
                    continue;

                string html = note.HtmlContent;
                if (string.IsNullOrEmpty(html))
                    continue;

                if (!LinksToTarget(html, needleCompact, needleDashed, normalizedTitle))
                    continue;

                string title = NoteHtmlUtils.GetTitle(html);
                if (string.IsNullOrWhiteSpace(title))
                    title = "Untitled note";

                result.Add(new NoteBacklinkEntry
                {
                    NoteId = note.Id,
                    Title = title,
                    NoteType = note.NoteType,
                    ModifiedAt = note.ModifiedAt,
                });
            }

            return result
                .OrderByDescending(entry => entry.ModifiedAt)
                .ThenBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool LinksToTarget(
            string html,
            string needleCompact,
            string needleDashed,
            string normalizedTitle)
        {
            if (html.IndexOf(needleCompact, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (html.IndexOf(needleDashed, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (normalizedTitle == null || html.IndexOf("[[", StringComparison.Ordinal) < 0)
                return false;

            foreach (Match match in InlineNoteLinkRegex.Matches(html))
            {
                string candidate = match.Groups[1].Value.Trim();
                if (candidate.StartsWith("bookmark:", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("b:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(candidate, normalizedTitle, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
