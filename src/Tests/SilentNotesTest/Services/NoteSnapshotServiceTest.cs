using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Services;

namespace AnoteTest.Services
{
    [TestClass]
    public class NoteSnapshotServiceTest
    {
        private string _tempDir;
        private NoteSnapshotService _service;

        [TestInitialize]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "anote_snap_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _service = new NoteSnapshotService(_tempDir);
        }

        [TestCleanup]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch
            {
            }
        }

        [TestMethod]
        public void TrySaveSnapshot_SavesDeduplicatesAndCapsRetention()
        {
            Guid noteId = Guid.NewGuid();

            Assert.IsFalse(_service.TrySaveSnapshot(noteId, ""));
            Assert.IsTrue(_service.TrySaveSnapshot(noteId, "<h1>V1</h1><p>Hello</p>"));
            // Duplicate skipped by default
            Assert.IsFalse(_service.TrySaveSnapshot(noteId, "<h1>V1</h1><p>Hello</p>", skipIfDuplicate: true));
            // Explicit save allowed when skipIfDuplicate is false
            Assert.IsTrue(_service.TrySaveSnapshot(noteId, "<h1>V1</h1><p>Hello</p>", skipIfDuplicate: false));

            for (int i = 2; i <= NoteSnapshotService.MaxSnapshotsPerNote + 5; i++)
            {
                Assert.IsTrue(_service.TrySaveSnapshot(noteId, $"<h1>V{i}</h1><p>Body {i}</p>"));
            }

            var snapshots = _service.ListSnapshots(noteId);
            Assert.AreEqual(NoteSnapshotService.MaxSnapshotsPerNote, snapshots.Count);
            StringAssert.Contains(snapshots[0].TitlePreview, $"V{NoteSnapshotService.MaxSnapshotsPerNote + 5}");

            // Delete single snapshot
            Guid toDelete = snapshots[0].Id;
            Assert.IsTrue(_service.TryDeleteSnapshot(noteId, toDelete));
            Assert.AreEqual(NoteSnapshotService.MaxSnapshotsPerNote - 1, _service.ListSnapshots(noteId).Count);

            // Clear all
            _service.ClearSnapshots(noteId);
            Assert.AreEqual(0, _service.ListSnapshots(noteId).Count);
        }
    }
}
