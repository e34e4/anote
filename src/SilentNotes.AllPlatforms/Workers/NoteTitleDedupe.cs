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
    /// Finds and consolidates notes that share the same derived title (first heading / first line).
    /// Used to prevent duplicate daily notes and to merge same-name notes during cloud sync.
    /// </summary>
    public static class NoteTitleDedupe
    {
        private static readonly Regex ClosingHeading = new Regex(
            @"</h[1-3]>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Finds the first living (non-recycle-bin) note whose derived title matches
        /// <paramref name="title"/> (ordinal ignore-case). Encrypted/safe notes are ignored.
        /// </summary>
        public static NoteModel FindLivingByTitle(NoteRepositoryModel repository, string title)
        {
            if (repository?.Notes == null || string.IsNullOrWhiteSpace(title))
                return null;

            string needle = title.Trim();
            return repository.Notes.FirstOrDefault(note =>
                note != null
                && !note.InRecyclingBin
                && note.SafeId == null
                && TitlesEqual(NoteHtmlUtils.GetTitle(note.HtmlContent), needle));
        }

        /// <summary>
        /// Collapses living notes that share a non-empty title into a single note.
        /// When contents differ, HTML bodies are concatenated (loser body after an <c>&lt;hr/&gt;</c>).
        /// Duplicate ids are tombstoned in <see cref="NoteRepositoryModel.DeletedNotes"/>.
        /// </summary>
        /// <returns>True when the repository was modified.</returns>
        public static bool ConsolidateDuplicateTitles(NoteRepositoryModel repository)
        {
            if (repository?.Notes == null || repository.Notes.Count < 2)
                return false;

            var groups = new Dictionary<string, List<NoteModel>>(StringComparer.OrdinalIgnoreCase);
            foreach (NoteModel note in repository.Notes)
            {
                if (note == null || note.InRecyclingBin || note.SafeId != null)
                    continue;

                string title = NoteHtmlUtils.GetTitle(note.HtmlContent);
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                if (!groups.TryGetValue(title, out List<NoteModel> list))
                {
                    list = new List<NoteModel>();
                    groups[title] = list;
                }
                list.Add(note);
            }

            bool changed = false;
            foreach (KeyValuePair<string, List<NoteModel>> pair in groups)
            {
                if (pair.Value.Count < 2)
                    continue;
                changed |= CollapseGroup(repository, pair.Value);
            }

            return changed;
        }

        /// <summary>
        /// Appends <paramref name="plainText"/> into an existing note that already has
        /// <paramref name="title"/>, or creates a new note when none exists.
        /// </summary>
        public static NoteModel CreateOrAppendTextNote(NoteRepositoryModel repository, string title, string plainText)
        {
            if (repository == null)
                throw new ArgumentNullException(nameof(repository));

            string normalizedTitle = string.IsNullOrWhiteSpace(title) ? "Captured" : title.Trim();
            NoteModel existing = FindLivingByTitle(repository, normalizedTitle);
            if (existing == null)
                return CaptureNoteHelper.CreateTextNoteUnchecked(repository, normalizedTitle, plainText);

            string bodyHtml = System.Net.WebUtility.HtmlEncode((plainText ?? string.Empty).Trim())
                .Replace("\n", "<br/>");
            if (!string.IsNullOrWhiteSpace(plainText))
            {
                string addition = "<hr/><p>" + bodyHtml + "</p>";
                existing.HtmlContent = (existing.HtmlContent ?? string.Empty) + addition;
                existing.RefreshModifiedAt();
            }
            return existing;
        }

        private static bool CollapseGroup(NoteRepositoryModel repository, List<NoteModel> duplicates)
        {
            // Prefer daily-tagged, then newest ModifiedAt, then earliest list position.
            NoteModel survivor = duplicates
                .OrderByDescending(HasDailyTag)
                .ThenByDescending(n => n.ModifiedAt)
                .First();

            bool changed = false;
            string survivorPlain = NormalizeComparable(survivor.HtmlContent);

            foreach (NoteModel loser in duplicates)
            {
                if (ReferenceEquals(loser, survivor) || loser.Id == survivor.Id)
                    continue;

                string loserPlain = NormalizeComparable(loser.HtmlContent);
                if (!string.Equals(survivorPlain, loserPlain, StringComparison.Ordinal))
                {
                    string body = ExtractBodyAfterTitle(loser.HtmlContent);
                    if (!string.IsNullOrWhiteSpace(NoteHtmlUtils.StripTags(body)))
                    {
                        string separator = string.IsNullOrEmpty(survivor.HtmlContent) ? string.Empty : "<hr/>";
                        survivor.HtmlContent = (survivor.HtmlContent ?? string.Empty) + separator + body;
                        survivor.RefreshModifiedAt();
                        survivorPlain = NormalizeComparable(survivor.HtmlContent);
                        changed = true;
                    }
                }

                // Carry useful tags (e.g. daily) onto the survivor.
                if (loser.Tags != null)
                {
                    foreach (string tag in loser.Tags)
                    {
                        if (string.IsNullOrWhiteSpace(tag))
                            continue;
                        if (survivor.Tags == null)
                            survivor.Tags = new List<string>();
                        if (!survivor.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                        {
                            survivor.Tags.Add(tag);
                            changed = true;
                        }
                    }
                }

                if (loser.IsPinned && !survivor.IsPinned)
                {
                    survivor.IsPinned = true;
                    changed = true;
                }

                repository.Notes.Remove(loser);
                if (repository.DeletedNotes.FindById(loser.Id) == null)
                    repository.DeletedNotes.Add(new DeletedNoteModel(loser.Id));
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// Returns the HTML after the first h1–h3 closing tag, or the full HTML when there is no heading.
        /// </summary>
        internal static string ExtractBodyAfterTitle(string html)
        {
            if (string.IsNullOrEmpty(html))
                return string.Empty;

            Match match = ClosingHeading.Match(html);
            if (!match.Success)
                return html.Trim();
            return html.Substring(match.Index + match.Length).Trim();
        }

        private static string NormalizeComparable(string html)
        {
            return NoteHtmlUtils.GetPlainText(html ?? string.Empty)
                .Replace("\r", string.Empty)
                .Trim();
        }

        private static bool TitlesEqual(string left, string right)
        {
            return string.Equals(
                (left ?? string.Empty).Trim(),
                (right ?? string.Empty).Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasDailyTag(NoteModel note)
        {
            return note?.Tags != null
                && note.Tags.Any(t => string.Equals(t, DailyNoteHelper.DailyTag, StringComparison.OrdinalIgnoreCase));
        }
    }
}
