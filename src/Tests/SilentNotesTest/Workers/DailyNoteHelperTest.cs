using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class DailyNoteHelperTest
    {
        [TestMethod]
        public void ExtractUncheckedItems_SkipsDoneDisabledAndCheckedMarkdown()
        {
            var note = new NoteModel
            {
                HtmlContent =
                    "<h1>Journal</h1>" +
                    "<p>open task</p>" +
                    "<p class=\"done\">finished</p>" +
                    "<p class=\"disabled\">parked</p>" +
                    "<p>open task</p>" +
                    "<p></p>" +
                    "<p>milk &amp; bread</p>" +
                    "<pre>\n- [ ] from markdown\n- [] tight markdown\n- [x] checked markdown\n- [X] also checked\n</pre>",
            };

            var items = DailyNoteHelper.ExtractUncheckedItems(note);

            CollectionAssert.AreEqual(
                new[] { "open task", "milk & bread", "from markdown", "tight markdown" },
                items);
        }

        [TestMethod]
        public void EnsureToday_CarriesUncheckedItemsAndIgnoresRecycleBin()
        {
            string yesterday = DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd");
            var repository = new NoteRepositoryModel();
            repository.Notes.Add(new NoteModel
            {
                InRecyclingBin = true,
                HtmlContent = "<h1>" + yesterday + "</h1><p>recycled task</p>",
            });
            repository.Notes.Add(new NoteModel
            {
                HtmlContent = "<h1>" + yesterday + "</h1><p>pay rent</p><p class=\"done\">sent mail</p><pre>\n- [ ] call ada\n</pre>",
                Tags = { DailyNoteHelper.DailyTag },
            });

            NoteModel today = DailyNoteHelper.EnsureToday(repository, new[] { "  ", "Standup <room>" }, out bool changed);

            Assert.IsTrue(changed);
            Assert.AreEqual(NoteType.Checklist, today.NoteType);
            Assert.IsTrue(today.Tags.Contains(DailyNoteHelper.DailyTag));
            Assert.AreEqual(DailyNoteHelper.GetTodayTitle(), NoteHtmlUtils.GetTitle(today.HtmlContent));
            StringAssert.Contains(today.HtmlContent, "pay rent");
            StringAssert.Contains(today.HtmlContent, "call ada");
            Assert.IsFalse(today.HtmlContent.Contains("sent mail"));
            Assert.IsFalse(today.HtmlContent.Contains("recycled task"));
            StringAssert.Contains(today.HtmlContent, "Standup &lt;room&gt;");
            Assert.AreEqual(1, CountOf(today.HtmlContent, DailyNoteHelper.CalendarMarker));

            string snapshot = today.HtmlContent;
            NoteModel again = DailyNoteHelper.EnsureToday(repository, new[] { "Another event" }, out bool secondChange);
            Assert.AreSame(today, again);
            Assert.IsFalse(secondChange);
            Assert.AreEqual(snapshot, again.HtmlContent);
            Assert.AreEqual(1, CountOf(again.HtmlContent, DailyNoteHelper.CalendarMarker));
        }

        [TestMethod]
        public void EnsureToday_WithoutOpenItemsCreatesAnEmptyTextNote()
        {
            string yesterday = DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd");
            var repository = new NoteRepositoryModel();
            repository.Notes.Add(new NoteModel
            {
                HtmlContent = "<h1>" + yesterday + "</h1><p class=\"done\">only done</p>",
            });

            NoteModel today = DailyNoteHelper.EnsureToday(repository);

            Assert.AreEqual(NoteType.Text, today.NoteType);
            Assert.IsFalse(today.HtmlContent.Contains("Carried forward"));
            Assert.IsFalse(today.HtmlContent.Contains("only done"));
            StringAssert.Contains(today.HtmlContent, "<p></p>");
        }

        [TestMethod]
        public void AppendLine_ReplacesTrailingEmptyParagraphAndEncodesHtml()
        {
            var note = new NoteModel
            {
                HtmlContent = "<h1>2026-12-31</h1><p></p>",
            };

            bool appended = DailyNoteHelper.AppendLine(note, "  buy <milk> & eggs\nsecond line  ");

            Assert.IsTrue(appended);
            Assert.AreEqual("<h1>2026-12-31</h1><p>buy &lt;milk&gt; &amp; eggs<br/>second line</p>", note.HtmlContent);
        }

        [TestMethod]
        public void AppendLine_AppendsAfterExistingLines()
        {
            var note = new NoteModel
            {
                HtmlContent = "<h1>2026-12-31</h1><p>first</p>",
            };

            bool appended = DailyNoteHelper.AppendLine(note, "second");

            Assert.IsTrue(appended);
            Assert.AreEqual("<h1>2026-12-31</h1><p>first</p><p>second</p>", note.HtmlContent);
            Assert.IsFalse(DailyNoteHelper.AppendLine(note, "   "));
        }

        private static int CountOf(string text, string value)
        {
            int count = 0;
            int index = 0;
            while (index >= 0 && index < text.Length)
            {
                index = text.IndexOf(value, index, StringComparison.Ordinal);
                if (index < 0)
                    break;
                count++;
                index += value.Length;
            }

            return count;
        }
    }
}
