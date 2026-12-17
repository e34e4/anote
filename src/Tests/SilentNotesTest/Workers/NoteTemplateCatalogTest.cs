using System;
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
    }
}
