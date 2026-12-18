using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Services;

namespace AnoteTest.Services
{
    [TestClass]
    public class NoteSnapshotServiceTest
    {
        private const string PlaintextMarker = "SNAPSHOT_PLAINTEXT_MARKER";

        private string _tempDir;
        private NoteSnapshotService _service;

        [TestInitialize]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "anote_snap_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _service = new NoteSnapshotService(new ReversibleDataProtection(), CommonMocksAndStubs.CryptoRandomService(), _tempDir);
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
            Assert.IsFalse(File.Exists(SnapshotPath(noteId)));
        }

        [TestMethod]
        public void TrySaveSnapshot_EncryptsFileAndRoundTrips()
        {
            Guid noteId = Guid.NewGuid();
            string html = "<h1>café</h1><p>" + PlaintextMarker + " &amp; \"quotes\"</p>";

            Assert.IsTrue(_service.TrySaveSnapshot(noteId, html));

            string stored = File.ReadAllText(SnapshotPath(noteId), Encoding.UTF8);
            StringAssert.Contains(stored, "\"cipher\"");
            Assert.IsFalse(stored.Contains(PlaintextMarker));
            Assert.IsFalse(stored.TrimStart().StartsWith("["));

            var snapshots = _service.ListSnapshots(noteId);
            Assert.AreEqual(1, snapshots.Count);
            Assert.AreEqual(html, snapshots[0].HtmlContent);

            var reread = new NoteSnapshotService(new ReversibleDataProtection(), CommonMocksAndStubs.CryptoRandomService(), _tempDir);
            Assert.AreEqual(html, reread.ListSnapshots(noteId)[0].HtmlContent);
        }

        [TestMethod]
        public void TrySaveSnapshot_ReusesPerNoteKey()
        {
            var protection = new Mock<IDataProtectionService>();
            protection
                .Setup(m => m.Protect(It.IsAny<byte[]>()))
                .Returns((byte[] data) =>
                {
                    Assert.AreEqual(32, data.Length);
                    return Convert.ToBase64String(data);
                });
            protection
                .Setup(m => m.Unprotect(It.IsAny<string>()))
                .Returns((string data) => Convert.FromBase64String(data));

            var service = new NoteSnapshotService(protection.Object, CommonMocksAndStubs.CryptoRandomService(), _tempDir);
            Guid noteId = Guid.NewGuid();

            Assert.IsTrue(service.TrySaveSnapshot(noteId, "<p>" + PlaintextMarker + " one</p>"));
            Assert.IsTrue(service.TrySaveSnapshot(noteId, "<p>" + PlaintextMarker + " two</p>"));

            protection.Verify(m => m.Protect(It.IsAny<byte[]>()), Times.Once);
            Assert.AreEqual(2, service.ListSnapshots(noteId).Count);
            Assert.IsFalse(File.ReadAllText(SnapshotPath(noteId)).Contains(PlaintextMarker));
        }

        [TestMethod]
        public void ListSnapshots_RewritesLegacyPlaintext()
        {
            Guid noteId = Guid.NewGuid();
            string html = "<p>" + PlaintextMarker + "</p>";
            var legacy = new[]
            {
                new NoteSnapshotEntry
                {
                    Id = Guid.NewGuid(),
                    CreatedUtc = DateTime.UtcNow,
                    HtmlContent = html,
                    TitlePreview = PlaintextMarker,
                    LengthChars = html.Length,
                },
            };
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            File.WriteAllText(SnapshotPath(noteId), JsonSerializer.Serialize(legacy, options), Encoding.UTF8);

            var snapshots = _service.ListSnapshots(noteId);

            Assert.AreEqual(1, snapshots.Count);
            Assert.AreEqual(html, snapshots[0].HtmlContent);
            string stored = File.ReadAllText(SnapshotPath(noteId), Encoding.UTF8);
            Assert.IsFalse(stored.Contains(PlaintextMarker));
            Assert.AreEqual(html, _service.ListSnapshots(noteId)[0].HtmlContent);
        }

        [TestMethod]
        public void ClearSnapshots_RemovesCipherAndTempForThatNoteOnly()
        {
            Guid cleared = Guid.NewGuid();
            Guid kept = Guid.NewGuid();
            Assert.IsTrue(_service.TrySaveSnapshot(cleared, "<p>" + PlaintextMarker + " clear</p>"));
            Assert.IsTrue(_service.TrySaveSnapshot(kept, "<p>" + PlaintextMarker + " keep</p>"));
            File.WriteAllText(SnapshotPath(cleared) + ".tmp", PlaintextMarker);

            _service.ClearSnapshots(Guid.Empty);
            Assert.IsTrue(File.Exists(SnapshotPath(cleared)));

            _service.ClearSnapshots(cleared);

            Assert.IsFalse(File.Exists(SnapshotPath(cleared)));
            Assert.IsFalse(File.Exists(SnapshotPath(cleared) + ".tmp"));
            Assert.AreEqual(0, _service.ListSnapshots(cleared).Count);
            Assert.AreEqual("<p>" + PlaintextMarker + " keep</p>", _service.ListSnapshots(kept)[0].HtmlContent);
            Assert.IsFalse(File.ReadAllText(SnapshotPath(kept)).Contains(PlaintextMarker));

            Assert.IsTrue(_service.TrySaveSnapshot(cleared, "<p>fresh</p>"));
            Assert.AreEqual("<p>fresh</p>", _service.ListSnapshots(cleared)[0].HtmlContent);
        }

        [TestMethod]
        public void ListSnapshots_CorruptEnvelopeReturnsEmpty()
        {
            Guid noteId = Guid.NewGuid();
            File.WriteAllText(
                SnapshotPath(noteId),
                "{\"version\":1,\"protectedKey\":\"d:not-valid\",\"cipher\":\"AAAA\"}",
                Encoding.UTF8);

            Assert.AreEqual(0, _service.ListSnapshots(noteId).Count);
        }

        private string SnapshotPath(Guid noteId)
        {
            return Path.Combine(_tempDir, noteId.ToString("N") + ".json");
        }

        /// <summary>
        /// Test double that wraps a key without embedding snapshot HTML. Production uses the OS keystore.
        /// </summary>
        private sealed class ReversibleDataProtection : IDataProtectionService
        {
            public string Protect(byte[] unprotectedData)
            {
                return Convert.ToBase64String(unprotectedData);
            }

            public byte[] Unprotect(string protectedData)
            {
                return Convert.FromBase64String(protectedData);
            }
        }
    }
}
