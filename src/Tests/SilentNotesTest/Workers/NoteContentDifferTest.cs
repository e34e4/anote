using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class NoteContentDifferTest
    {
        [TestMethod]
        public void DiffHtml_IdenticalContentMatches()
        {
            NoteContentDiff diff = NoteContentDiffer.DiffHtml("<p>Hello</p>", "<p>Hello</p>");

            Assert.IsTrue(diff.HtmlIdentical);
            Assert.IsTrue(diff.TextIdentical);
            Assert.AreEqual(0, diff.AddedLines);
            Assert.AreEqual(0, diff.RemovedLines);
            Assert.AreEqual(0, diff.Lines.Count);
        }

        [TestMethod]
        public void DiffHtml_FormattingOnlyKeepsTheTextMatch()
        {
            NoteContentDiff diff = NoteContentDiffer.DiffHtml("<p>Hello</p>", "<p><b>Hello</b></p>");

            Assert.IsFalse(diff.HtmlIdentical);
            Assert.IsTrue(diff.TextIdentical);
            Assert.AreEqual(0, diff.Lines.Count);
        }

        [TestMethod]
        public void DiffHtml_ShowsAddedAndRemovedLines()
        {
            NoteContentDiff diff = NoteContentDiffer.DiffHtml(
                "<p>Alpha</p><p>Beta</p><p>Gamma</p>",
                "<p>Alpha</p><p>Changed</p><p>Gamma</p>");

            Assert.AreEqual(1, diff.AddedLines);
            Assert.AreEqual(1, diff.RemovedLines);
            Assert.IsTrue(diff.Lines.Any(line => line.Change == NoteDiffChange.Removed && line.Text == "Beta"));
            Assert.IsTrue(diff.Lines.Any(line => line.Change == NoteDiffChange.Added && line.Text == "Changed"));
            int removedAt = IndexOf(diff, NoteDiffChange.Removed, "Beta");
            int addedAt = IndexOf(diff, NoteDiffChange.Added, "Changed");
            Assert.IsTrue(removedAt >= 0 && addedAt == removedAt + 1);
        }

        [TestMethod]
        public void DiffPlainText_CollapsesUnchangedContext()
        {
            string current = string.Join("\n", Enumerable.Range(1, 30).Select(i => "line " + i));
            string snapshot = string.Join("\n", Enumerable.Range(1, 30).Select(i => i == 15 ? "changed" : "line " + i));

            NoteContentDiff diff = NoteContentDiffer.DiffPlainText(current, snapshot);

            Assert.AreEqual(1, diff.AddedLines);
            Assert.AreEqual(1, diff.RemovedLines);
            Assert.IsTrue(diff.Lines.Any(line => line.Change == NoteDiffChange.Gap));
            Assert.IsTrue(diff.Lines.Any(line => line.Change == NoteDiffChange.Unchanged && line.Text == "line 13"));
            Assert.IsTrue(diff.Lines.Any(line => line.Change == NoteDiffChange.Unchanged && line.Text == "line 17"));
            Assert.IsFalse(diff.Lines.Any(line => line.Text == "line 1"));
            Assert.IsFalse(diff.Lines.Any(line => line.Text == "line 30"));
        }

        [TestMethod]
        public void DiffPlainText_TruncatesLongNotesBeforeTheDifference()
        {
            string[] lines = Enumerable.Range(1, NoteContentDiffer.MaxLinesPerSide + 1).Select(i => "l" + i).ToArray();
            string[] changed = (string[])lines.Clone();
            changed[changed.Length - 1] = "changed";

            NoteContentDiff hidden = NoteContentDiffer.DiffPlainText(string.Join("\n", lines), string.Join("\n", changed));
            Assert.IsTrue(hidden.Truncated);
            Assert.IsTrue(hidden.ComparedTextMatches);
            Assert.IsFalse(hidden.TextIdentical);

            changed[0] = "changed";
            NoteContentDiff visible = NoteContentDiffer.DiffPlainText(string.Join("\n", lines), string.Join("\n", changed));
            Assert.IsTrue(visible.Truncated);
            Assert.AreEqual(1, visible.AddedLines);
            Assert.AreEqual(1, visible.RemovedLines);
        }

        [TestMethod]
        public void DiffHtml_EmptySnapshotRemovesCurrentLines()
        {
            NoteContentDiff diff = NoteContentDiffer.DiffHtml("<p>Keep</p>", null);

            Assert.IsFalse(diff.TextIdentical);
            Assert.AreEqual(0, diff.AddedLines);
            Assert.IsTrue(diff.RemovedLines >= 1);
            Assert.IsTrue(diff.Lines.Any(line => line.Change == NoteDiffChange.Removed && line.Text == "Keep"));
        }

        private static int IndexOf(NoteContentDiff diff, NoteDiffChange change, string text)
        {
            for (int i = 0; i < diff.Lines.Count; i++)
            {
                if (diff.Lines[i].Change == change && diff.Lines[i].Text == text)
                    return i;
            }

            return -1;
        }
    }
}
