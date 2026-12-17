using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class NoteBacklinkFinderTest
    {
        [TestMethod]
        public void FindBacklinks_FindsExpandedAndInlineLinks_AndSkipsSelfRecycledAndEncrypted()
        {
            Guid targetId = Guid.NewGuid();
            var repo = new NoteRepositoryModel();

            // Target note itself (should be skipped even if self-referencing)
            repo.Notes.Add(new NoteModel
            {
                Id = targetId,
                HtmlContent = "<h1>Project Alpha</h1><p>[[Project Alpha]]</p>",
                ModifiedAt = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc),
            });

            // Expanded link (N format)
            Guid linkingExpandedId = Guid.NewGuid();
            repo.Notes.Add(new NoteModel
            {
                Id = linkingExpandedId,
                HtmlContent = $"<h1>Meeting Notes</h1><p>See <a href=\"anote://note/{targetId:N}\">Project Alpha</a></p>",
                ModifiedAt = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc),
            });

            // Inline shorthand link (case-insensitive)
            Guid linkingInlineId = Guid.NewGuid();
            repo.Notes.Add(new NoteModel
            {
                Id = linkingInlineId,
                HtmlContent = "<h1>Daily Journal</h1><p>Worked on [[project alpha]] today.</p>",
                ModifiedAt = new DateTime(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc),
            });

            // Bookmark link with same title should NOT match as a note backlink
            repo.Notes.Add(new NoteModel
            {
                Id = Guid.NewGuid(),
                HtmlContent = "<h1>Bookmarks</h1><p>[[bookmark:Project Alpha]]</p>",
                ModifiedAt = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc),
            });

            // Recycled note should be skipped
            repo.Notes.Add(new NoteModel
            {
                Id = Guid.NewGuid(),
                InRecyclingBin = true,
                HtmlContent = "<h1>Deleted</h1><p>[[Project Alpha]]</p>",
                ModifiedAt = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc),
            });

            // Encrypted note should be skipped
            repo.Notes.Add(new NoteModel
            {
                Id = Guid.NewGuid(),
                SafeId = Guid.NewGuid(),
                HtmlContent = "<h1>Secret</h1><p>[[Project Alpha]]</p>",
                ModifiedAt = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc),
            });

            List<NoteBacklinkEntry> backlinks = NoteBacklinkFinder.FindBacklinks(targetId, "Project Alpha", repo);

            Assert.AreEqual(2, backlinks.Count);
            // Sorted newest ModifiedAt first
            Assert.AreEqual(linkingInlineId, backlinks[0].NoteId);
            Assert.AreEqual("Daily Journal", backlinks[0].Title);
            Assert.AreEqual(linkingExpandedId, backlinks[1].NoteId);
            Assert.AreEqual("Meeting Notes", backlinks[1].Title);
        }
    }
}
