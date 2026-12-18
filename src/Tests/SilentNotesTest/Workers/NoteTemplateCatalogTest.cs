using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class NoteTemplateCatalogTest
    {
        [TestMethod]
        public void GetAll_ContainsExpectedBuiltInTemplates()
        {
            var templates = NoteTemplateCatalog.GetAll();
            Assert.IsTrue(templates.Count >= 4);
            Assert.IsNotNull(NoteTemplateCatalog.GetById(NoteTemplateCatalog.DailyJournalId));
            Assert.IsNotNull(NoteTemplateCatalog.GetById(NoteTemplateCatalog.ChecklistId));
            Assert.IsNotNull(NoteTemplateCatalog.GetById(NoteTemplateCatalog.MeetingNotesId));
            Assert.IsNotNull(NoteTemplateCatalog.GetById(NoteTemplateCatalog.ProjectBriefId));
        }

        [TestMethod]
        public void ApplyToNewNote_PopulatesTypeHtmlAndDefaultTag()
        {
            var note = new NoteModel();
            var now = new DateTime(2026, 12, 17, 14, 30, 0);

            bool applied = NoteTemplateCatalog.ApplyToNewNote(note, NoteTemplateCatalog.MeetingNotesId, now);

            Assert.IsTrue(applied);
            Assert.AreEqual(NoteType.Text, note.NoteType);
            StringAssert.Contains(note.HtmlContent, "2026-12-17 14:30");
            StringAssert.Contains(note.HtmlContent, "Attendees");
            CollectionAssert.Contains(note.Tags, "meeting");
        }

        [TestMethod]
        public void ApplyToNewNote_ChecklistTemplateSetsChecklistNoteType()
        {
            var note = new NoteModel();
            bool applied = NoteTemplateCatalog.ApplyToNewNote(note, NoteTemplateCatalog.ChecklistId, new DateTime(2026, 12, 17));

            Assert.IsTrue(applied);
            Assert.AreEqual(NoteType.Checklist, note.NoteType);
            CollectionAssert.Contains(note.Tags, "checklist");
        }

        [TestMethod]
        public void ApplyToNewNote_UnknownTemplateReturnsFalse()
        {
            var note = new NoteModel();
            Assert.IsFalse(NoteTemplateCatalog.ApplyToNewNote(note, "does_not_exist", DateTime.Now));
        }

        [TestMethod]
        public void GetAll_AppendsCustomTemplatesAfterBuiltIns()
        {
            var custom = new CustomNoteTemplateModel
            {
                Id = "custom_standup",
                Name = "Standup",
                Description = "Daily standup",
                NoteType = NoteType.Checklist,
                DefaultTag = "standup",
                HtmlPattern = "<h1>{date}</h1><p>Yesterday</p>",
            };

            IReadOnlyList<NoteTemplateDefinition> templates = NoteTemplateCatalog.GetAll(new[] { custom, null, custom });

            Assert.AreEqual(NoteTemplateCatalog.GetAll().Count + 1, templates.Count);
            Assert.IsTrue(templates.Take(NoteTemplateCatalog.GetAll().Count).All(template => !template.IsCustom));
            NoteTemplateDefinition last = templates[templates.Count - 1];
            Assert.IsTrue(last.IsCustom);
            Assert.AreEqual("Standup", last.ResolveName(null));
            Assert.AreEqual("Daily standup", last.ResolveDescription(null));
            Assert.IsNull(NoteTemplateCatalog.GetById(custom.Id));
            Assert.AreEqual("Standup", NoteTemplateCatalog.GetById(custom.Id, new[] { custom }).Name);
        }

        [TestMethod]
        public void ApplyToNewNote_CustomTemplateExpandsPlaceholdersAndTag()
        {
            var now = new DateTime(2026, 12, 17, 14, 30, 0);
            var custom = new CustomNoteTemplateModel
            {
                Id = "custom_standup",
                Name = "Standup",
                NoteType = NoteType.Checklist,
                DefaultTag = "standup",
                HtmlPattern = "<h1>{date} ({day})</h1><p>{datetime}</p><p>{unknown}</p>",
            };
            var note = new NoteModel();

            bool applied = NoteTemplateCatalog.ApplyToNewNote(note, custom.Id, now, new[] { custom });

            Assert.IsTrue(applied);
            Assert.AreEqual(NoteType.Checklist, note.NoteType);
            StringAssert.Contains(note.HtmlContent, "2026-12-17");
            StringAssert.Contains(note.HtmlContent, now.ToString("dddd", CultureInfo.InvariantCulture));
            StringAssert.Contains(note.HtmlContent, "2026-12-17 14:30");
            StringAssert.Contains(note.HtmlContent, "{unknown}");
            CollectionAssert.Contains(note.Tags, "standup");
            Assert.IsFalse(NoteTemplateCatalog.ApplyToNewNote(new NoteModel(), custom.Id, now));
        }

        [TestMethod]
        public void TryUpsert_ValidatesAndUpdatesWithoutGrowingPastTheLimit()
        {
            var templates = new List<CustomNoteTemplateModel>();

            Assert.AreEqual(NoteTemplateSaveStatus.NameMissing, NoteTemplateCatalog.TryUpsert(templates, new CustomNoteTemplateModel
            {
                Name = "   ",
                HtmlPattern = "<p>Hi</p>",
            }));
            Assert.AreEqual(NoteTemplateSaveStatus.ContentMissing, NoteTemplateCatalog.TryUpsert(templates, new CustomNoteTemplateModel
            {
                Name = "Named",
                HtmlPattern = "  ",
            }));
            Assert.AreEqual(NoteTemplateSaveStatus.ContentTooLong, NoteTemplateCatalog.TryUpsert(templates, new CustomNoteTemplateModel
            {
                Name = "Named",
                HtmlPattern = new string('x', NoteTemplateCatalog.MaxHtmlLength + 1),
            }));
            Assert.AreEqual(NoteTemplateSaveStatus.Rejected, NoteTemplateCatalog.TryUpsert(templates, new CustomNoteTemplateModel
            {
                Id = NoteTemplateCatalog.DailyJournalId,
                Name = "Hijack",
                HtmlPattern = "<p>Hi</p>",
            }));
            Assert.AreEqual(0, templates.Count);

            var draft = new CustomNoteTemplateModel
            {
                Name = "  Weekly review  ",
                Description = "  Keep a log  ",
                DefaultTag = " team, notes ",
                NoteType = NoteType.Text,
                HtmlPattern = "  <p>{date}</p>  ",
            };
            Assert.AreEqual(NoteTemplateSaveStatus.Saved, NoteTemplateCatalog.TryUpsert(templates, draft));
            Assert.AreEqual(1, templates.Count);
            StringAssert.StartsWith(draft.Id, NoteTemplateCatalog.CustomIdPrefix);
            Assert.AreEqual("Weekly review", templates[0].Name);
            Assert.AreEqual("Keep a log", templates[0].Description);
            Assert.AreEqual("team notes", templates[0].DefaultTag);
            Assert.AreEqual("<p>{date}</p>", templates[0].HtmlPattern);

            draft.Name = "Weekly review updated";
            draft.HtmlPattern = "<p>Updated</p>";
            Assert.AreEqual(NoteTemplateSaveStatus.Saved, NoteTemplateCatalog.TryUpsert(templates, draft));
            Assert.AreEqual(1, templates.Count);
            Assert.AreEqual("Weekly review updated", templates[0].Name);

            while (templates.Count < NoteTemplateCatalog.MaxCustomTemplates)
            {
                Assert.AreEqual(NoteTemplateSaveStatus.Saved, NoteTemplateCatalog.TryUpsert(templates, new CustomNoteTemplateModel
                {
                    Name = "Extra " + templates.Count,
                    HtmlPattern = "<p>x</p>",
                }));
            }

            Assert.AreEqual(NoteTemplateSaveStatus.TooManyTemplates, NoteTemplateCatalog.TryUpsert(templates, new CustomNoteTemplateModel
            {
                Name = "One too many",
                HtmlPattern = "<p>x</p>",
            }));
            Assert.AreEqual(NoteTemplateSaveStatus.Saved, NoteTemplateCatalog.TryUpsert(templates, draft));
            Assert.AreEqual(NoteTemplateCatalog.MaxCustomTemplates, templates.Count);

            Assert.IsTrue(NoteTemplateCatalog.TryRemove(templates, draft.Id));
            Assert.IsFalse(NoteTemplateCatalog.TryRemove(templates, draft.Id));
            Assert.IsFalse(NoteTemplateCatalog.TryRemove(templates, NoteTemplateCatalog.ChecklistId));
        }

        [TestMethod]
        public void CustomTemplate_RoundTripsThroughSettingsXml()
        {
            var settings = new SettingsModel();
            settings.CustomNoteTemplates.Add(new CustomNoteTemplateModel
            {
                Id = "custom_abc",
                Name = "Standup",
                Description = "A & B",
                NoteType = NoteType.Checklist,
                DefaultTag = "team",
                HtmlPattern = "<h1>{date}</h1><p>Tom &amp; Jerry</p>",
            });

            var serializer = new XmlSerializer(typeof(SettingsModel));
            using var writer = new StringWriter();
            serializer.Serialize(writer, settings);
            string xml = writer.ToString();
            StringAssert.Contains(xml, "custom_note_templates");

            using var reader = new StringReader(xml);
            var clone = (SettingsModel)serializer.Deserialize(reader);
            Assert.AreEqual(1, clone.CustomNoteTemplates.Count);
            Assert.AreEqual(NoteType.Checklist, clone.CustomNoteTemplates[0].NoteType);
            Assert.AreEqual("<h1>{date}</h1><p>Tom &amp; Jerry</p>", clone.CustomNoteTemplates[0].HtmlPattern);
            Assert.AreEqual("A & B", clone.CustomNoteTemplates[0].Description);
        }
    }
}
