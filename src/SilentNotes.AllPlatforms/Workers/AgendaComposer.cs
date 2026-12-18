// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using SilentNotes.Models;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Builds today's agenda from calendar events, due notes, and contact follow-ups.
    /// </summary>
    public static class AgendaComposer
    {
        /// <summary>
        /// Combines the three sources into one list. Overdue notes and follow-ups come first,
        /// then everything else by local time.
        /// </summary>
        /// <param name="today">The local day to show. The time of day is ignored.</param>
        /// <param name="events">Device events. Null is treated as none. Times of kind Utc are converted to local.</param>
        /// <param name="repository">The note repository. Null is treated as empty.</param>
        /// <param name="includeOpenSafeNotes">When false, notes inside a safe are left out (home screen and notifications).</param>
        /// <param name="isSafeOpen">Returns whether a safe is currently unlocked. Used only when <paramref name="includeOpenSafeNotes"/> is true.</param>
        public static IReadOnlyList<AgendaItem> Compose(
            DateTime today,
            IEnumerable<DeviceEventModel> events,
            NoteRepositoryModel repository,
            bool includeOpenSafeNotes,
            Func<Guid, bool> isSafeOpen)
        {
            DateTime day = today.Date;
            var items = new List<AgendaItem>();
            AddEvents(items, events, day);
            AddNotes(items, repository, day, includeOpenSafeNotes, isSafeOpen);
            AddFollowUps(items, repository, day);
            items.Sort(Compare);
            return items;
        }

        /// <summary>Gets a multi-line widget body. Returns a short empty state when there is nothing due.</summary>
        public static string FormatWidgetText(IReadOnlyList<AgendaItem> items, int maxLines = 12)
        {
            if (items == null || items.Count == 0)
                return "Nothing due today";

            int shown = Math.Min(Math.Max(1, maxLines), items.Count);
            var lines = new List<string>(shown + 1);
            for (int i = 0; i < shown; i++)
                lines.Add(items[i].FormatLine());
            if (items.Count > shown)
                lines.Add("+" + (items.Count - shown) + " more");
            return string.Join("\n", lines);
        }

        /// <summary>Gets the notification summary, or an empty string when there is nothing to show.</summary>
        public static string FormatNotificationSummary(IReadOnlyList<AgendaItem> items)
        {
            if (items == null || items.Count == 0)
                return string.Empty;

            int events = 0;
            int notes = 0;
            int follows = 0;
            foreach (AgendaItem item in items)
            {
                if (item.Kind == AgendaItemKind.Calendar)
                    events++;
                else if (item.Kind == AgendaItemKind.Note)
                    notes++;
                else
                    follows++;
            }

            var parts = new List<string>(3);
            if (events > 0)
                parts.Add(events + (events == 1 ? " event" : " events"));
            if (notes > 0)
                parts.Add(notes + (notes == 1 ? " note due" : " notes due"));
            if (follows > 0)
                parts.Add(follows + (follows == 1 ? " follow-up" : " follow-ups"));
            return string.Join(" · ", parts);
        }

        /// <summary>Converts a UTC value to local. Unspecified values are left as-is so tests stay stable.</summary>
        public static DateTime AsLocal(DateTime value)
        {
            return value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        }

        private static void AddEvents(List<AgendaItem> items, IEnumerable<DeviceEventModel> events, DateTime day)
        {
            if (events == null)
                return;

            DateTime dayEnd = day.AddDays(1);
            foreach (DeviceEventModel ev in events)
            {
                if (ev == null || string.IsNullOrWhiteSpace(ev.Title) && string.IsNullOrWhiteSpace(ev.Location))
                    continue;

                DateTime startLocal = AsLocal(ev.StartUtc);
                DateTime endLocal = AsLocal(ev.EndUtc);
                if (endLocal <= startLocal)
                    endLocal = startLocal.AddMinutes(ev.AllDay ? 24 * 60 : 30);
                if (startLocal >= dayEnd || endLocal <= day)
                    continue;

                items.Add(new AgendaItem
                {
                    Kind = AgendaItemKind.Calendar,
                    Title = string.IsNullOrWhiteSpace(ev.Title) ? "Event" : ev.Title.Trim(),
                    Detail = ev.Location?.Trim(),
                    StartUtc = ev.StartUtc,
                    AllDay = ev.AllDay,
                    EventId = ev.Id,
                    SortUtc = DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified),
                });
            }
        }

        private static void AddNotes(
            List<AgendaItem> items,
            NoteRepositoryModel repository,
            DateTime day,
            bool includeOpenSafeNotes,
            Func<Guid, bool> isSafeOpen)
        {
            if (repository?.Notes == null)
                return;

            foreach (NoteModel note in repository.Notes)
            {
                if (note == null || note.InRecyclingBin || !note.DueAt.HasValue)
                    continue;
                if (string.Equals(NoteMetadata.NormalizeStatus(note.Status), NoteMetadata.StatusDone, StringComparison.Ordinal))
                    continue;
                if (note.SafeId.HasValue)
                {
                    if (!includeOpenSafeNotes || isSafeOpen == null || !isSafeOpen(note.SafeId.Value))
                        continue;
                }

                DateTime due = note.DueAt.Value.Date;
                if (due > day)
                    continue;

                string title = NoteHtmlUtils.GetTitle(note.HtmlContent);
                items.Add(new AgendaItem
                {
                    Kind = AgendaItemKind.Note,
                    Title = string.IsNullOrWhiteSpace(title) ? "Note" : title,
                    Detail = NoteMetadata.FormatDueDate(note.DueAt),
                    IsOverdue = due < day,
                    NoteId = note.Id,
                    NoteType = note.NoteType,
                    SortUtc = due,
                });
            }
        }

        private static void AddFollowUps(List<AgendaItem> items, NoteRepositoryModel repository, DateTime day)
        {
            if (repository?.Contacts == null)
                return;

            foreach (ContactModel contact in repository.Contacts)
            {
                if (contact == null || !contact.NextFollowUpUtc.HasValue)
                    continue;

                DateTime when = AsLocal(contact.NextFollowUpUtc.Value);
                if (when.Date > day)
                    continue;

                string name = string.IsNullOrWhiteSpace(contact.Name) ? "Contact" : contact.Name.Trim();
                items.Add(new AgendaItem
                {
                    Kind = AgendaItemKind.FollowUp,
                    Title = name,
                    Detail = when.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    IsOverdue = when.Date < day,
                    ContactId = contact.Id,
                    SortUtc = DateTime.SpecifyKind(when, DateTimeKind.Unspecified),
                });
            }
        }

        private static int Compare(AgendaItem left, AgendaItem right)
        {
            if (left.IsOverdue != right.IsOverdue)
                return left.IsOverdue ? -1 : 1;
            return left.SortUtc.CompareTo(right.SortUtc);
        }
    }
}
