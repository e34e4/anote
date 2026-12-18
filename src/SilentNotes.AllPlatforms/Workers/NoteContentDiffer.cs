// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;

namespace SilentNotes.Workers
{
    /// <summary>How a single plain-text line relates to the snapshot being restored.</summary>
    public enum NoteDiffChange
    {
        /// <summary>The line is in the current note and in the snapshot.</summary>
        Unchanged = 0,

        /// <summary>The line is in the snapshot and will appear after restore.</summary>
        Added = 1,

        /// <summary>The line is only in the current note and will disappear after restore.</summary>
        Removed = 2,

        /// <summary>Unchanged lines were skipped between the hunks shown.</summary>
        Gap = 3,
    }

    /// <summary>One line of a snapshot restore preview.</summary>
    public sealed class NoteDiffLine
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="NoteDiffLine"/> class.
        /// </summary>
        public NoteDiffLine(NoteDiffChange change, string text)
        {
            Change = change;
            Text = text ?? string.Empty;
        }

        /// <summary>Gets the kind of change.</summary>
        public NoteDiffChange Change { get; }

        /// <summary>Gets the plain-text line, without a diff prefix.</summary>
        public string Text { get; }
    }

    /// <summary>
    /// Plain-text comparison between the current note and a snapshot that would replace it.
    /// </summary>
    public sealed class NoteContentDiff
    {
        /// <summary>Gets the preview lines. Unchanged stretches are collapsed.</summary>
        public IReadOnlyList<NoteDiffLine> Lines { get; init; }

        /// <summary>Gets how many snapshot lines would be added.</summary>
        public int AddedLines { get; init; }

        /// <summary>Gets how many current lines would be removed.</summary>
        public int RemovedLines { get; init; }

        /// <summary>Gets a value indicating whether the compared plain text has no line changes.</summary>
        public bool ComparedTextMatches { get; init; }

        /// <summary>
        /// Gets a value indicating whether the full plain text matches and was not truncated.
        /// </summary>
        public bool TextIdentical { get; init; }

        /// <summary>Gets a value indicating whether the HTML strings are identical.</summary>
        public bool HtmlIdentical { get; init; }

        /// <summary>Gets a value indicating whether a long note was only partly compared.</summary>
        public bool Truncated { get; init; }
    }

    /// <summary>
    /// Builds a short line diff so a snapshot can be previewed before it replaces a note.
    /// Added lines exist only in the snapshot. Removed lines exist only in the current note.
    /// </summary>
    public static class NoteContentDiffer
    {
        /// <summary>Maximum number of plain-text lines compared on each side.</summary>
        public const int MaxLinesPerSide = 400;

        /// <summary>Unchanged lines kept before and after each change.</summary>
        public const int ContextLines = 2;

        private const int MaxDisplayedLines = 500;

        /// <summary>
        /// Compares the plain text of two note HTML strings.
        /// </summary>
        public static NoteContentDiff DiffHtml(string currentHtml, string snapshotHtml)
        {
            string currentText = NoteHtmlUtils.GetPlainText(currentHtml);
            string snapshotText = NoteHtmlUtils.GetPlainText(snapshotHtml);
            NoteContentDiff diff = DiffPlainText(currentText, snapshotText);
            bool htmlIdentical = string.Equals(currentHtml ?? string.Empty, snapshotHtml ?? string.Empty, StringComparison.Ordinal);
            return new NoteContentDiff
            {
                Lines = diff.Lines,
                AddedLines = diff.AddedLines,
                RemovedLines = diff.RemovedLines,
                ComparedTextMatches = diff.ComparedTextMatches,
                TextIdentical = diff.TextIdentical,
                HtmlIdentical = htmlIdentical,
                Truncated = diff.Truncated,
            };
        }

        /// <summary>
        /// Compares two plain-text notes line by line.
        /// </summary>
        public static NoteContentDiff DiffPlainText(string currentText, string snapshotText)
        {
            string[] current = SplitLines(currentText);
            string[] snapshot = SplitLines(snapshotText);
            bool truncated = false;
            if (current.Length > MaxLinesPerSide || snapshot.Length > MaxLinesPerSide)
            {
                truncated = true;
                if (current.Length > MaxLinesPerSide)
                    current = CopyHead(current, MaxLinesPerSide);
                if (snapshot.Length > MaxLinesPerSide)
                    snapshot = CopyHead(snapshot, MaxLinesPerSide);
            }

            List<NoteDiffLine> raw = BuildRawDiff(current, snapshot);
            int added = 0;
            int removed = 0;
            foreach (NoteDiffLine line in raw)
            {
                if (line.Change == NoteDiffChange.Added)
                    added++;
                else if (line.Change == NoteDiffChange.Removed)
                    removed++;
            }

            bool comparedMatches = added == 0 && removed == 0;
            IReadOnlyList<NoteDiffLine> lines;
            if (comparedMatches)
            {
                lines = Array.Empty<NoteDiffLine>();
            }
            else
            {
                List<NoteDiffLine> collapsed = CollapseContext(raw, ContextLines);
                if (collapsed.Count > MaxDisplayedLines)
                {
                    collapsed.RemoveRange(MaxDisplayedLines, collapsed.Count - MaxDisplayedLines);
                    collapsed.Add(new NoteDiffLine(NoteDiffChange.Gap, "…"));
                    truncated = true;
                }
                lines = collapsed;
            }

            return new NoteContentDiff
            {
                Lines = lines,
                AddedLines = added,
                RemovedLines = removed,
                ComparedTextMatches = comparedMatches,
                TextIdentical = comparedMatches && !truncated,
                HtmlIdentical = false,
                Truncated = truncated,
            };
        }

        private static List<NoteDiffLine> BuildRawDiff(string[] current, string[] snapshot)
        {
            var lines = new List<NoteDiffLine>();
            int n = current.Length;
            int m = snapshot.Length;
            if (n == 0 && m == 0)
                return lines;

            if (n == 0)
            {
                foreach (string line in snapshot)
                    lines.Add(new NoteDiffLine(NoteDiffChange.Added, line));
                return lines;
            }

            if (m == 0)
            {
                foreach (string line in current)
                    lines.Add(new NoteDiffLine(NoteDiffChange.Removed, line));
                return lines;
            }

            int[,] lcs = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    if (string.Equals(current[i], snapshot[j], StringComparison.Ordinal))
                        lcs[i, j] = lcs[i + 1, j + 1] + 1;
                    else
                        lcs[i, j] = Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
                }
            }

            int x = 0;
            int y = 0;
            while (x < n && y < m)
            {
                if (string.Equals(current[x], snapshot[y], StringComparison.Ordinal))
                {
                    lines.Add(new NoteDiffLine(NoteDiffChange.Unchanged, current[x]));
                    x++;
                    y++;
                }
                else if (lcs[x + 1, y] >= lcs[x, y + 1])
                {
                    lines.Add(new NoteDiffLine(NoteDiffChange.Removed, current[x]));
                    x++;
                }
                else
                {
                    lines.Add(new NoteDiffLine(NoteDiffChange.Added, snapshot[y]));
                    y++;
                }
            }

            while (x < n)
            {
                lines.Add(new NoteDiffLine(NoteDiffChange.Removed, current[x]));
                x++;
            }

            while (y < m)
            {
                lines.Add(new NoteDiffLine(NoteDiffChange.Added, snapshot[y]));
                y++;
            }

            return lines;
        }

        private static List<NoteDiffLine> CollapseContext(List<NoteDiffLine> raw, int context)
        {
            var keep = new bool[raw.Count];
            for (int i = 0; i < raw.Count; i++)
            {
                if (raw[i].Change == NoteDiffChange.Unchanged)
                    continue;

                int from = Math.Max(0, i - context);
                int to = Math.Min(raw.Count - 1, i + context);
                for (int j = from; j <= to; j++)
                    keep[j] = true;
            }

            var result = new List<NoteDiffLine>();
            bool inGap = false;
            for (int i = 0; i < raw.Count; i++)
            {
                if (!keep[i])
                {
                    if (!inGap)
                    {
                        result.Add(new NoteDiffLine(NoteDiffChange.Gap, "…"));
                        inGap = true;
                    }
                    continue;
                }

                inGap = false;
                result.Add(raw[i]);
            }

            return result;
        }

        private static string[] SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text))
                return Array.Empty<string>();

            string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            return normalized.Split('\n');
        }

        private static string[] CopyHead(string[] source, int count)
        {
            var copy = new string[count];
            Array.Copy(source, copy, count);
            return copy;
        }
    }
}
