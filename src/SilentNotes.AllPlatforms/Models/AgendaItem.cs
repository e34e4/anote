// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Globalization;

namespace SilentNotes.Models
{
    /// <summary>Where an <see cref="AgendaItem"/> came from.</summary>
    public enum AgendaItemKind
    {
        /// <summary>A device calendar event that overlaps today.</summary>
        Calendar,

        /// <summary>A note whose due date is today or earlier.</summary>
        Note,

        /// <summary>A contact whose follow-up is today or earlier.</summary>
        FollowUp,
    }

    /// <summary>
    /// One row in the agenda: a calendar event, a due note, or a contact follow-up.
    /// </summary>
    public sealed class AgendaItem
    {
        /// <summary>Gets or sets the source of this row.</summary>
        public AgendaItemKind Kind { get; set; }

        /// <summary>Gets or sets the primary label.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets an optional second line (location, due date).</summary>
        public string Detail { get; set; }

        /// <summary>Gets or sets the local time used to order rows after overdue items.</summary>
        public DateTime SortUtc { get; set; }

        /// <summary>Gets or sets the event start, when <see cref="Kind"/> is <see cref="AgendaItemKind.Calendar"/>.</summary>
        public DateTime? StartUtc { get; set; }

        /// <summary>Gets or sets a value indicating whether the calendar event lasts all day.</summary>
        public bool AllDay { get; set; }

        /// <summary>Gets or sets a value indicating whether the note or follow-up is before today.</summary>
        public bool IsOverdue { get; set; }

        /// <summary>Gets or sets the note id when <see cref="Kind"/> is <see cref="AgendaItemKind.Note"/>.</summary>
        public Guid? NoteId { get; set; }

        /// <summary>Gets or sets the note type used to open the note.</summary>
        public NoteType NoteType { get; set; }

        /// <summary>Gets or sets the contact id when <see cref="Kind"/> is <see cref="AgendaItemKind.FollowUp"/>.</summary>
        public Guid? ContactId { get; set; }

        /// <summary>Gets or sets the device calendar event id.</summary>
        public long EventId { get; set; }

        /// <summary>Gets a single-line label for the home-screen widget.</summary>
        public string FormatLine()
        {
            string title = string.IsNullOrWhiteSpace(Title) ? "Untitled" : Title.Trim();
            if (Kind == AgendaItemKind.Calendar)
            {
                if (AllDay || !StartUtc.HasValue)
                    return "All day  " + title;
                DateTime local = StartUtc.Value.Kind == DateTimeKind.Utc
                    ? StartUtc.Value.ToLocalTime()
                    : StartUtc.Value;
                return local.ToString("HH:mm", CultureInfo.InvariantCulture) + "  " + title;
            }

            if (Kind == AgendaItemKind.Note)
                return (IsOverdue ? "Overdue  " : "Due  ") + title;
            return (IsOverdue ? "Overdue  " : "Follow up  ") + title;
        }
    }
}
