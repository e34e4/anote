// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SilentNotes.Models;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Describes a built-in note template that can create or populate a note.
    /// </summary>
    public sealed class NoteTemplateDefinition
    {
        /// <summary>Gets or sets the stable template identifier.</summary>
        public string Id { get; set; }

        /// <summary>Gets or sets the localization key for the template title.</summary>
        public string NameKey { get; set; }

        /// <summary>Gets or sets the localization key for the short template description.</summary>
        public string DescriptionKey { get; set; }

        /// <summary>Gets or sets the note type created by this template.</summary>
        public NoteType NoteType { get; set; }

        /// <summary>Gets or sets an optional default tag applied to new notes created from this template.</summary>
        public string DefaultTag { get; set; }

        /// <summary>Gets or sets the HTML builder invoked with the current local timestamp.</summary>
        public Func<DateTime, string> BuildHtml { get; set; }
    }

    /// <summary>
    /// Provides built-in note templates for daily journals, checklists, meeting notes, and project briefs.
    /// </summary>
    public static class NoteTemplateCatalog
    {
        public const string DailyJournalId = "daily_journal";
        public const string ChecklistId = "checklist";
        public const string MeetingNotesId = "meeting_notes";
        public const string ProjectBriefId = "project_brief";

        private static readonly IReadOnlyList<NoteTemplateDefinition> Templates = new[]
        {
            new NoteTemplateDefinition
            {
                Id = DailyJournalId,
                NameKey = "note_template_daily_journal",
                DescriptionKey = "note_template_daily_journal_desc",
                NoteType = NoteType.Text,
                DefaultTag = "journal",
                BuildHtml = now =>
                {
                    string date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    string day = now.ToString("dddd", CultureInfo.InvariantCulture);
                    return $"<h1>{date} ({day})</h1>"
                        + "<h2>Highlights</h2><ul><li><p></p></li></ul>"
                        + "<h2>Tasks</h2><ul><li><p></p></li></ul>"
                        + "<h2>Notes</h2><p></p>";
                },
            },
            new NoteTemplateDefinition
            {
                Id = ChecklistId,
                NameKey = "note_template_checklist",
                DescriptionKey = "note_template_checklist_desc",
                NoteType = NoteType.Checklist,
                DefaultTag = "checklist",
                BuildHtml = now =>
                {
                    string date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    return $"<h1>Checklist — {date}</h1>"
                        + "<ul><li><p>First item</p></li><li><p>Second item</p></li><li><p>Third item</p></li></ul>";
                },
            },
            new NoteTemplateDefinition
            {
                Id = MeetingNotesId,
                NameKey = "note_template_meeting",
                DescriptionKey = "note_template_meeting_desc",
                NoteType = NoteType.Text,
                DefaultTag = "meeting",
                BuildHtml = now =>
                {
                    string date = now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    return $"<h1>Meeting — {date}</h1>"
                        + "<h2>Attendees</h2><ul><li><p></p></li></ul>"
                        + "<h2>Agenda</h2><ul><li><p></p></li></ul>"
                        + "<h2>Notes</h2><p></p>"
                        + "<h2>Action items</h2><ul><li><p></p></li></ul>";
                },
            },
            new NoteTemplateDefinition
            {
                Id = ProjectBriefId,
                NameKey = "note_template_project",
                DescriptionKey = "note_template_project_desc",
                NoteType = NoteType.Text,
                DefaultTag = "project",
                BuildHtml = _ =>
                    "<h1>Project brief</h1>"
                    + "<h2>Goal</h2><p></p>"
                    + "<h2>Milestones</h2><ul><li><p></p></li></ul>"
                    + "<h2>Open questions</h2><ul><li><p></p></li></ul>",
            },
        };

        /// <summary>Returns all built-in templates.</summary>
        public static IReadOnlyList<NoteTemplateDefinition> GetAll() => Templates;

        /// <summary>Finds a built-in template by its id, or null if not found.</summary>
        public static NoteTemplateDefinition GetById(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;
            return Templates.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Applies a template to a newly created <see cref="NoteModel"/>, setting its type,
        /// HTML content, and default tag.
        /// </summary>
        public static bool ApplyToNewNote(NoteModel note, string templateId, DateTime localNow)
        {
            if (note == null)
                return false;

            NoteTemplateDefinition template = GetById(templateId);
            if (template == null)
                return false;

            note.NoteType = template.NoteType;
            note.HtmlContent = template.BuildHtml(localNow);
            if (!string.IsNullOrWhiteSpace(template.DefaultTag)
                && !note.Tags.Contains(template.DefaultTag, StringComparer.OrdinalIgnoreCase))
            {
                note.Tags.Add(template.DefaultTag);
                note.Tags.Sort(StringComparer.InvariantCultureIgnoreCase);
            }
            note.RefreshModifiedAt();
            return true;
        }
    }
}
