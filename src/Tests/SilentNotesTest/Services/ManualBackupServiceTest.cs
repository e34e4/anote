using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;

namespace AnoteTest.Services
{
    [TestClass]
    public class ManualBackupServiceTest
    {
        [TestMethod]
        public async Task CreateBackupAsync_WritesRawFilesNotesClipboardContactsAndBookmarks()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-test-" + Guid.NewGuid().ToString("N"));
            string sourceDir = Path.Combine(tempRoot, "source");
            string imagesDir = Path.Combine(sourceDir, "images");
            string targetDir = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(imagesDir);
            Directory.CreateDirectory(targetDir);

            try
            {
                string historyFile = Path.Combine(sourceDir, "clipboard_history.json");
                File.WriteAllText(historyFile, "{\"items\":[]}");
                string imageFile = Path.Combine(imagesDir, "clip1.png");
                File.WriteAllBytes(imageFile, new byte[] { 137, 80, 78, 71 });
                string dbFile = Path.Combine(sourceDir, "rss_cache.db");
                File.WriteAllBytes(dbFile, new byte[] { 1, 2, 3 });
                File.WriteAllBytes(dbFile + "-wal", new byte[] { 4, 5 });

                NoteRepositoryModel repo = new NoteRepositoryModel { Id = Guid.NewGuid() };
                var plainNote = new NoteModel
                {
                    HtmlContent = "<h1>Shopping List</h1><p>Milk and bread</p>",
                    Tags = new List<string> { "home" },
                    IsPinned = true,
                    ModifiedAt = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc),
                };
                var recycledNote = new NoteModel
                {
                    HtmlContent = "<h1>Trashed</h1><p>Should not export</p>",
                    InRecyclingBin = true,
                };
                var lockedNote = new NoteModel
                {
                    HtmlContent = "<h1>Secret Vault</h1><p>Sensitive body</p>",
                    SafeId = Guid.NewGuid(),
                    ModifiedAt = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc),
                };
                repo.Notes.Add(plainNote);
                repo.Notes.Add(recycledNote);
                repo.Notes.Add(lockedNote);

                var contact = new ContactModel
                {
                    Name = "Alice",
                    Phones = new List<string> { "+15550100" },
                    Notes = "Friend",
                    FollowUpIntervalDays = 14,
                    LastInteractionUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
                };
                contact.InteractionLog.Add(new ContactInteractionEntryModel
                {
                    Utc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
                    Summary = "Coffee",
                });
                repo.Contacts.Add(contact);

                repo.Bookmarks.Add(new BookmarkModel
                {
                    Title = "Example",
                    Url = "https://example.com",
                    Quote = "Notable quote",
                    Note = "Read later",
                });

                var repoStorage = new Mock<IRepositoryStorageService>();
                repoStorage
                    .Setup(s => s.LoadRepositoryOrDefault(out repo))
                    .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);
                repoStorage
                    .Setup(s => s.LoadRepositoryFile())
                    .Returns(Encoding.UTF8.GetBytes("<silentnotes />"));

                var clipboardHistory = new ClipboardHistoryModel();
                clipboardHistory.Items.Add(new ClipboardItemModel
                {
                    Kind = ClipboardItemKind.Text,
                    Text = "copied text",
                    IsFavorite = true,
                    IsDeleted = false,
                });
                clipboardHistory.Items.Add(new ClipboardItemModel
                {
                    Kind = ClipboardItemKind.Text,
                    Text = "deleted text",
                    IsDeleted = true,
                });
                clipboardHistory.Items.Add(new ClipboardItemModel
                {
                    Kind = ClipboardItemKind.Image,
                    ImageFileName = "clip1.png",
                    IsDeleted = false,
                });

                var clipboardService = new Mock<IClipboardHistoryService>();
                clipboardService.Setup(s => s.GetHistoryFilePath()).Returns(historyFile);
                clipboardService.Setup(s => s.GetImagesDirectoryPath()).Returns(imagesDir);
                clipboardService.Setup(s => s.LoadHistoryOrDefault()).Returns(clipboardHistory);

                var rssCache = new Mock<IRssArticleCacheService>();
                rssCache.Setup(s => s.GetDatabaseFilePath()).Returns(dbFile);

                var backupService = new ManualBackupService(
                    repoStorage.Object,
                    clipboardService.Object,
                    rssCache.Object);

                ManualBackupResult result = await backupService.CreateBackupAsync(targetDir);

                Assert.IsTrue(result.Success, result.Error);
                Assert.IsNull(result.Error);
                Assert.IsTrue(Directory.Exists(result.Folder));

                // Raw files copied
                Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "raw", NoteRepositoryModel.RepositoryFileName)));
                Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "raw", "clipboard_history.json")));
                Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "raw", "clipboard_images", "clip1.png")));
                Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "raw", "rss_cache.db")));
                Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "raw", "rss_cache.db-wal")));

                // Notes JSON & Markdown exclude recycled and mask locked notes
                string notesJson = File.ReadAllText(Path.Combine(result.Folder, "notes.json"));
                using (JsonDocument doc = JsonDocument.Parse(notesJson))
                {
                    Assert.AreEqual(2, doc.RootElement.GetProperty("noteCount").GetInt32());
                }
                StringAssert.Contains(notesJson, "Shopping List");
                StringAssert.Contains(notesJson, "Encrypted note");
                Assert.IsFalse(notesJson.Contains("Should not export", StringComparison.Ordinal));
                Assert.IsFalse(notesJson.Contains("Sensitive body", StringComparison.Ordinal));

                string notesMd = File.ReadAllText(Path.Combine(result.Folder, "notes.md"));
                StringAssert.Contains(notesMd, "## Shopping List");
                StringAssert.Contains(notesMd, "protected by a safe");
                Assert.IsFalse(notesMd.Contains("Sensitive body", StringComparison.Ordinal));

                // Only unlocked living note gets an individual markdown file
                string[] perNoteFiles = Directory.GetFiles(Path.Combine(result.Folder, "notes"), "*.md");
                Assert.AreEqual(1, perNoteFiles.Length);
                StringAssert.Contains(perNoteFiles[0], plainNote.Id.ToString("N"));

                // Clipboard JSON excludes deleted items
                string clipJson = File.ReadAllText(Path.Combine(result.Folder, "clipboard.json"));
                using (JsonDocument doc = JsonDocument.Parse(clipJson))
                {
                    Assert.AreEqual(2, doc.RootElement.GetProperty("itemCount").GetInt32());
                }
                StringAssert.Contains(clipJson, "copied text");
                StringAssert.Contains(clipJson, "clip1.png");
                Assert.IsFalse(clipJson.Contains("deleted text", StringComparison.Ordinal));

                // Contacts & Bookmarks
                string contactsJson = File.ReadAllText(Path.Combine(result.Folder, "contacts.json"));
                using (JsonDocument doc = JsonDocument.Parse(contactsJson))
                {
                    JsonElement firstContact = doc.RootElement.GetProperty("contacts")[0];
                    Assert.AreEqual("Alice", firstContact.GetProperty("name").GetString());
                    Assert.AreEqual("+15550100", firstContact.GetProperty("phones")[0].GetString());
                    Assert.AreEqual("Coffee", firstContact.GetProperty("interactionLog")[0].GetProperty("summary").GetString());
                }

                string bookmarksJson = File.ReadAllText(Path.Combine(result.Folder, "bookmarks.json"));
                StringAssert.Contains(bookmarksJson, "https://example.com");
                StringAssert.Contains(bookmarksJson, "Notable quote");
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task CreateBackupAsync_InvalidRepository_ReturnsFailure()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-invalid-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                NoteRepositoryModel invalid = NoteRepositoryModel.InvalidRepository;
                var repoStorage = new Mock<IRepositoryStorageService>();
                repoStorage
                    .Setup(s => s.LoadRepositoryOrDefault(out invalid))
                    .Returns(RepositoryStorageLoadResult.InvalidRepository);

                var clipboardService = new Mock<IClipboardHistoryService>();
                var rssCache = new Mock<IRssArticleCacheService>();

                var backupService = new ManualBackupService(
                    repoStorage.Object,
                    clipboardService.Object,
                    rssCache.Object);

                ManualBackupResult result = await backupService.CreateBackupAsync(tempRoot);

                Assert.IsFalse(result.Success);
                Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }
    }
}
