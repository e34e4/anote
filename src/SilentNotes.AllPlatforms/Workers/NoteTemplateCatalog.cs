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
    /// Describes a note template that can create or populate a note.
    /// Built-in templates use localization keys. Custom templates use <see cref="Name"/> and <see cref="HtmlPattern"/>.
    /// </summary>
    public sealed class NoteTemplateDefinition
    {
        /// <summary>Gets or sets the stable template identifier.</summary>
        public string Id { get; set; }

        /// <summary>Gets or sets the localization key for the template title.</summary>
        public string NameKey { get; set; }

        /// <summary>Gets or sets the display name of a custom template.</summary>
        public string Name { get; set; }

        /// <summary>Gets or sets the localization key for the short template description.</summary>
        public string DescriptionKey { get; set; }

        /// <summary>Gets or sets the description of a custom template.</summary>
        public string Description { get; set; }

        /// <summary>Gets or sets the note type created by this template.</summary>
        public NoteType NoteType { get; set; }

        /// <summary>Gets or sets an optional default tag applied to new notes created from this template.</summary>
        public string DefaultTag { get; set; }

        /// <summary>Gets or sets the HTML builder invoked with the current local timestamp.</summary>
        public Func<DateTime, string> BuildHtml { get; set; }

        /// <summary>Gets or sets a value indicating whether this template was defined by the user.</summary>
        public bool IsCustom { get; set; }

        /// <summary>Gets or sets the stored HTML pattern of a custom template.</summary>
        public string HtmlPattern { get; set; }

        /// <summary>Resolves the title, using <paramref name="localize"/> for built-in templates.</summary>
        public string ResolveName(Func<string, string> localize)
        {
            if (!string.IsNullOrEmpty(NameKey))
            {
                if (localize == null)
                    return NameKey;
                return localize(NameKey) ?? NameKey;
            }

            return string.IsNullOrWhiteSpace(Name) ? (Id ?? string.Empty) : Name;
        }

        /// <summary>Resolves the description, using <paramref name="localize"/> for built-in templates.</summary>
        public string ResolveDescription(Func<string, string> localize)
        {
            if (!string.IsNullOrEmpty(DescriptionKey))
            {
                if (localize == null)
                    return DescriptionKey;
                return localize(DescriptionKey) ?? string.Empty;
            }

            return Description ?? string.Empty;
        }
    }

    /// <summary>Result of saving a user-defined note template.</summary>
    public enum NoteTemplateSaveStatus
    {
        /// <summary>The template was stored in the list.</summary>
        Saved,

        /// <summary>The name is empty.</summary>
        NameMissing,

        /// <summary>The HTML pattern is empty.</summary>
        ContentMissing,

        /// <summary>The HTML pattern is longer than <see cref="NoteTemplateCatalog.MaxHtmlLength"/>.</summary>
        ContentTooLong,

        /// <summary>The custom template list is already full.</summary>
        TooManyTemplates,

        /// <summary>The template was rejected.</summary>
        Rejected,
    }

    /// <summary>
    /// Provides the built-in note templates and merges user-defined templates stored in settings.
    /// </summary>
    public static class NoteTemplateCatalog
    {
        public const string DailyJournalId = "daily_journal";
        public const string ChecklistId = "checklist";
        public const string MeetingNotesId = "meeting_notes";
        public const string ProjectBriefId = "project_brief";
        public const string CustomIdPrefix = "custom_";
        public const int MaxCustomTemplates = 40;
        public const int MaxNameLength = 80;
        public const int MaxDescriptionLength = 200;
        public const int MaxTagLength = 40;
        public const int MaxHtmlLength = 65536;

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

        /// <summary>Returns the built-in templates, then any valid custom templates.</summary>
        public static IReadOnlyList<NoteTemplateDefinition> GetAll(IEnumerable<CustomNoteTemplateModel> customTemplates = null)
        {
            if (customTemplates == null)
                return Templates;

            var list = new List<NoteTemplateDefinition>(Templates);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NoteTemplateDefinition builtIn in Templates)
                seen.Add(builtIn.Id);

            foreach (CustomNoteTemplateModel model in customTemplates)
            {
                if (!TryReadCustom(model, out NoteTemplateDefinition definition))
                    continue;
                if (!seen.Add(definition.Id))
                    continue;
                list.Add(definition);
            }

            return list;
        }

        /// <summary>Finds a built-in or custom template by its id, or null if not found.</summary>
        public static NoteTemplateDefinition GetById(string id, IEnumerable<CustomNoteTemplateModel> customTemplates = null)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            NoteTemplateDefinition builtIn = Templates.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            if (builtIn != null)
                return builtIn;

            if (customTemplates == null)
                return null;

            foreach (CustomNoteTemplateModel model in customTemplates)
            {
                if (model == null || !string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryReadCustom(model, out NoteTemplateDefinition definition))
                    return definition;
            }

            return null;
        }

        /// <summary>
        /// Applies a template to a newly created <see cref="NoteModel"/>, setting its type,
        /// HTML content, and default tag. Custom templates are read from <paramref name="customTemplates"/>.
        /// </summary>
        public static bool ApplyToNewNote(
            NoteModel note,
            string templateId,
            DateTime localNow,
            IEnumerable<CustomNoteTemplateModel> customTemplates = null)
        {
            if (note == null)
                return false;

            NoteTemplateDefinition template = GetById(templateId, customTemplates);
            if (template?.BuildHtml == null)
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

        /// <summary>
        /// Replaces <c>{date}</c>, <c>{datetime}</c>, and <c>{day}</c> in a template pattern.
        /// </summary>
        public static string ExpandPlaceholders(string pattern, DateTime localNow)
        {
            if (string.IsNullOrEmpty(pattern))
                return string.Empty;

            string date = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dateTime = localNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            string day = localNow.ToString("dddd", CultureInfo.InvariantCulture);
            return pattern
                .Replace("{datetime}", dateTime, StringComparison.Ordinal)
                .Replace("{date}", date, StringComparison.Ordinal)
                .Replace("{day}", day, StringComparison.Ordinal);
        }

        /// <summary>
        /// Adds or updates a custom template in <paramref name="templates"/>.
        /// The caller persists the settings after a <see cref="NoteTemplateSaveStatus.Saved"/> result.
        /// </summary>
        public static NoteTemplateSaveStatus TryUpsert(IList<CustomNoteTemplateModel> templates, CustomNoteTemplateModel draft)
        {
            if (templates == null || draft == null)
                return NoteTemplateSaveStatus.Rejected;

            string name = (draft.Name ?? string.Empty).Trim();
            if (name.Length > MaxNameLength)
                name = name.Substring(0, MaxNameLength).Trim();
            if (name.Length == 0)
                return NoteTemplateSaveStatus.NameMissing;

            string description = (draft.Description ?? string.Empty).Trim();
            if (description.Length > MaxDescriptionLength)
                description = description.Substring(0, MaxDescriptionLength).Trim();
            if (description.Length == 0)
                description = null;

            string tag = NormalizeTag(draft.DefaultTag);
            string html = (draft.HtmlPattern ?? string.Empty).Trim();
            if (html.Length == 0)
                return NoteTemplateSaveStatus.ContentMissing;
            if (html.Length > MaxHtmlLength)
                return NoteTemplateSaveStatus.ContentTooLong;

            NoteType noteType = draft.NoteType == NoteType.Checklist ? NoteType.Checklist : NoteType.Text;
            string id = (draft.Id ?? string.Empty).Trim();
            int existing = string.IsNullOrEmpty(id) ? -1 : FindIndex(templates, id);
            if (existing < 0)
            {
                if (templates.Count >= MaxCustomTemplates)
                    return NoteTemplateSaveStatus.TooManyTemplates;
                if (string.IsNullOrEmpty(id))
                    id = CustomIdPrefix + Guid.NewGuid().ToString("N");
                else if (!IsCustomId(id))
                    return NoteTemplateSaveStatus.Rejected;

                templates.Add(new CustomNoteTemplateModel
                {
                    Id = id,
                    Name = name,
                    Description = description,
                    NoteType = noteType,
                    DefaultTag = tag,
                    HtmlPattern = html,
                });
                draft.Id = id;
                return NoteTemplateSaveStatus.Saved;
            }

            CustomNoteTemplateModel current = templates[existing];
            current.Name = name;
            current.Description = description;
            current.NoteType = noteType;
            current.DefaultTag = tag;
            current.HtmlPattern = html;
            draft.Id = current.Id;
            return NoteTemplateSaveStatus.Saved;
        }

        /// <summary>Removes a custom template. Built-in ids are left unchanged.</summary>
        public static bool TryRemove(IList<CustomNoteTemplateModel> templates, string id)
        {
            if (templates == null || !IsCustomId(id))
                return false;

            int index = FindIndex(templates, id);
            if (index < 0)
                return false;

            templates.RemoveAt(index);
            return true;
        }

        /// <summary>Gets a value indicating whether <paramref name="id"/> belongs to a custom template.</summary>
        public static bool IsCustomId(string id)
        {
            return !string.IsNullOrWhiteSpace(id)
                && id.StartsWith(CustomIdPrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryReadCustom(CustomNoteTemplateModel model, out NoteTemplateDefinition definition)
        {
            definition = null;
            if (model == null || !IsCustomId(model.Id))
                return false;
            if (string.IsNullOrWhiteSpace(model.Name) || string.IsNullOrWhiteSpace(model.HtmlPattern))
                return false;
            if (Templates.Any(t => string.Equals(t.Id, model.Id, StringComparison.OrdinalIgnoreCase)))
                return false;

            string pattern = model.HtmlPattern;
            definition = new NoteTemplateDefinition
            {
                Id = model.Id,
                Name = model.Name.Trim(),
                Description = model.Description,
                NoteType = model.NoteType == NoteType.Checklist ? NoteType.Checklist : NoteType.Text,
                DefaultTag = model.DefaultTag,
                IsCustom = true,
                HtmlPattern = pattern,
                BuildHtml = now => ExpandPlaceholders(pattern, now),
            };
            return true;
        }

        private static string NormalizeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return null;

            tag = tag.Trim().Replace(",", string.Empty, StringComparison.Ordinal)
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal)
                .Trim();
            if (tag.Length > MaxTagLength)
                tag = tag.Substring(0, MaxTagLength).Trim();
            return tag.Length == 0 ? null : tag;
        }

        private static int FindIndex(IList<CustomNoteTemplateModel> templates, string id)
        {
            for (int i = 0; i < templates.Count; i++)
            {
                CustomNoteTemplateModel item = templates[i];
                if (item != null && string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }
    }
}
