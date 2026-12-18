using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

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

        [TestMethod]
        public async Task CreateBackup_IncludesVaultSettingsAndAttachments_AndReplaceRestoresThem()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-full-" + Guid.NewGuid().ToString("N"));
            string location = Path.Combine(tempRoot, "live");
            string historyFile = Path.Combine(tempRoot, "history", "anote_clipboard_history.config");
            string imagesDir = Path.Combine(tempRoot, "history", "images");
            string dbFile = Path.Combine(tempRoot, "rss", "rss_articles.sqlite");
            string targetDir = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(imagesDir);
            Directory.CreateDirectory(Path.GetDirectoryName(dbFile));
            Directory.CreateDirectory(targetDir);

            byte[] attachmentBytes = Encoding.UTF8.GetBytes("attachment-cipher");
            string attachmentDir = Path.Combine(location, "attachments", "note1");
            Directory.CreateDirectory(attachmentDir);
            string attachmentPath = Path.Combine(attachmentDir, "file.enc");
            File.WriteAllBytes(attachmentPath, attachmentBytes);
            byte[] historyBytes = Encoding.UTF8.GetBytes("history-v1");
            File.WriteAllBytes(historyFile, historyBytes);
            byte[] imageBytes = new byte[] { 9, 8, 7 };
            File.WriteAllBytes(Path.Combine(imagesDir, "clip.png"), imageBytes);
            byte[] dbBytes = new byte[] { 1, 2, 3, 4 };
            File.WriteAllBytes(dbFile, dbBytes);
            File.WriteAllBytes(dbFile + "-wal", new byte[] { 5 });

            var repository = new MemoryRepositoryStorage { Location = location };
            repository.Current = new NoteRepositoryModel();
            repository.Current.Notes.Add(new NoteModel { HtmlContent = "<h1>Keep</h1><p>original-note</p>" });

            byte[] vaultBytes = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
            byte[] writtenVault = null;
            var vault = new Mock<IPasswordVaultService>();
            vault.Setup(s => s.TryReadEncryptedBytes()).Returns(vaultBytes);
            vault.Setup(s => s.VaultExists).Returns(true);
            vault.Setup(s => s.WriteEncryptedBytesAndLock(It.IsAny<byte[]>()))
                .Callback<byte[]>(bytes => writtenVault = bytes)
                .Returns(true);

            byte[] settingsBytes = Encoding.UTF8.GetBytes("<silentnotes_settings revision=\"3\" />");
            byte[] writtenSettings = null;
            var settings = new Mock<ISettingsService>();
            settings.Setup(s => s.TryReadSettingsFile()).Returns(settingsBytes);
            settings.Setup(s => s.TryReplaceSettingsFile(It.IsAny<byte[]>()))
                .Callback<byte[]>(bytes => writtenSettings = bytes)
                .Returns(true);

            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.GetHistoryFilePath()).Returns(historyFile);
            clipboard.Setup(s => s.GetImagesDirectoryPath()).Returns(imagesDir);
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(new ClipboardHistoryModel());

            var rss = new Mock<IRssArticleCacheService>();
            rss.Setup(s => s.GetDatabaseFilePath()).Returns(dbFile);

            var backupService = new ManualBackupService(
                repository,
                clipboard.Object,
                rss.Object,
                vault.Object,
                settings.Object);

            try
            {
                ManualBackupResult created = await backupService.CreateBackupAsync(targetDir);
                Assert.IsTrue(created.Success, created.Error);
                Assert.IsTrue(File.Exists(Path.Combine(created.Folder, "raw", PasswordVaultService.VaultFileName)));
                Assert.IsTrue(File.Exists(Path.Combine(created.Folder, "raw", SettingsModel.UserSettingsFileName)));
                Assert.IsTrue(File.Exists(Path.Combine(created.Folder, "raw", "attachments", "note1", "file.enc")));
                CollectionAssert.AreEqual(vaultBytes, File.ReadAllBytes(Path.Combine(created.Folder, "raw", PasswordVaultService.VaultFileName)));

                repository.Current.Notes[0].HtmlContent = "<h1>Keep</h1><p>mutated</p>";
                File.Delete(attachmentPath);
                File.WriteAllBytes(historyFile, Encoding.UTF8.GetBytes("history-mutated"));
                File.Delete(Path.Combine(imagesDir, "clip.png"));
                File.WriteAllBytes(dbFile, new byte[] { 9, 9, 9 });
                File.WriteAllBytes(dbFile + "-wal", new byte[] { 8, 8 });

                ManualBackupRestoreResult restored = await backupService.RestoreAsync(new ManualBackupRestoreRequest
                {
                    SourcePath = created.Folder,
                    Mode = ManualBackupRestoreMode.Replace,
                });

                Assert.IsTrue(restored.Success, restored.Error);
                Assert.IsTrue(restored.RepositoryRestored);
                Assert.IsTrue(restored.ClipboardRestored);
                Assert.IsTrue(restored.RssRestored);
                Assert.IsTrue(restored.VaultRestored);
                Assert.IsTrue(restored.SettingsRestored);
                Assert.IsTrue(restored.AttachmentsRestored);
                StringAssert.Contains(repository.Current.Notes[0].HtmlContent, "original-note");
                CollectionAssert.AreEqual(attachmentBytes, File.ReadAllBytes(attachmentPath));
                CollectionAssert.AreEqual(historyBytes, File.ReadAllBytes(historyFile));
                CollectionAssert.AreEqual(imageBytes, File.ReadAllBytes(Path.Combine(imagesDir, "clip.png")));
                CollectionAssert.AreEqual(dbBytes, File.ReadAllBytes(dbFile));
                CollectionAssert.AreEqual(new byte[] { 5 }, File.ReadAllBytes(dbFile + "-wal"));
                CollectionAssert.AreEqual(vaultBytes, writtenVault);
                CollectionAssert.AreEqual(settingsBytes, writtenSettings);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task EncryptedBackup_MergeKeepsNewerNote_AndWrongPasswordDoesNothing()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-crypt-" + Guid.NewGuid().ToString("N"));
            string targetDir = Path.Combine(tempRoot, "backups");
            Directory.CreateDirectory(targetDir);

            var shared = new NoteModel
            {
                HtmlContent = "<h1>Shared</h1><p>BACKUP-MARKER-9f3c2a</p>",
                ModifiedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            var backupOnly = new NoteModel
            {
                HtmlContent = "<h1>Backup only</h1><p>ONLY-BACKUP</p>",
                ModifiedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            };
            var repository = new MemoryRepositoryStorage { Location = Path.Combine(tempRoot, "live") };
            Directory.CreateDirectory(repository.Location);
            repository.Current = new NoteRepositoryModel();
            repository.Current.OrderModifiedAt = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);
            repository.Current.Notes.Add(shared);
            repository.Current.Notes.Add(backupOnly);

            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.GetHistoryFilePath()).Returns(Path.Combine(tempRoot, "missing-history"));
            clipboard.Setup(s => s.GetImagesDirectoryPath()).Returns(Path.Combine(tempRoot, "missing-images"));
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(new ClipboardHistoryModel());
            var rss = new Mock<IRssArticleCacheService>();
            rss.Setup(s => s.GetDatabaseFilePath()).Returns(Path.Combine(tempRoot, "missing.sqlite"));

            var backupService = new ManualBackupService(
                repository,
                clipboard.Object,
                rss.Object,
                randomService: CommonMocksAndStubs.CryptoRandomService());

            try
            {
                ManualBackupResult created = await backupService.CreateBackupAsync(new ManualBackupRequest
                {
                    Folder = targetDir,
                    Encrypt = true,
                    Password = "correct-horse",
                    CostType = KeyDerivationCostType.Low,
                    EncryptorName = BouncyCastleXChaCha20.CryptoAlgorithmName,
                    KdfName = Pbkdf2.CryptoKdfName,
                });

                Assert.IsTrue(created.Success, created.Error);
                Assert.IsTrue(created.Encrypted);
                Assert.IsTrue(File.Exists(created.ArchivePath));
                Assert.IsFalse(Directory.EnumerateFiles(targetDir, "notes.md", SearchOption.AllDirectories).Any());
                Assert.IsFalse(Encoding.UTF8.GetString(File.ReadAllBytes(created.ArchivePath)).Contains("BACKUP-MARKER-9f3c2a"));

                ManualBackupRestoreResult wrong = await backupService.RestoreAsync(new ManualBackupRestoreRequest
                {
                    SourcePath = created.ArchivePath,
                    Password = "wrong-password",
                    Mode = ManualBackupRestoreMode.Merge,
                });
                Assert.IsFalse(wrong.Success);
                StringAssert.Contains(repository.Current.Notes[0].HtmlContent, "BACKUP-MARKER-9f3c2a");

                shared.HtmlContent = "<h1>Shared</h1><p>LOCAL-NEWER-MARKER</p>";
                shared.ModifiedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
                repository.Current.OrderModifiedAt = new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc);
                repository.Current.Notes.Add(new NoteModel
                {
                    HtmlContent = "<h1>Local only</h1><p>ONLY-LOCAL</p>",
                    ModifiedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                });

                ManualBackupRestoreResult merged = await backupService.RestoreAsync(new ManualBackupRestoreRequest
                {
                    SourcePath = created.ArchivePath,
                    Password = "correct-horse",
                    Mode = ManualBackupRestoreMode.Merge,
                });

                Assert.IsTrue(merged.Success, merged.Error);
                Assert.IsTrue(merged.RepositoryRestored);
                string combined = string.Join("\n", repository.Current.Notes.Select(note => note.HtmlContent));
                StringAssert.Contains(combined, "LOCAL-NEWER-MARKER");
                StringAssert.Contains(combined, "ONLY-BACKUP");
                StringAssert.Contains(combined, "ONLY-LOCAL");
                Assert.IsFalse(combined.Contains("BACKUP-MARKER-9f3c2a", StringComparison.Ordinal));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task ApplyRetention_KeepsNewestBackup()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-keep-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            MemoryRepositoryStorage repository = EmptyRepository(tempRoot);
            ManualBackupService backupService = PlainService(tempRoot, repository);
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    ManualBackupResult created = await backupService.CreateBackupAsync(new ManualBackupRequest
                    {
                        Folder = tempRoot,
                        RetentionCount = 1,
                    });
                    Assert.IsTrue(created.Success, created.Error);
                }

                Assert.AreEqual(1, backupService.ListBackups(tempRoot).Count);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task RunScheduledBackup_RunsWhenDue_SkipsWhenRecent_AndKeepsLast()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-sched-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            var settings = new SettingsModel
            {
                ManualBackupFolder = tempRoot,
                ManualBackupScheduleEnabled = true,
                ManualBackupIntervalHours = 24,
                ManualBackupRetentionCount = 1,
                ManualBackupEncrypt = true,
            };
            var settingsService = new Mock<ISettingsService>();
            settingsService.Setup(s => s.LoadSettingsOrDefault()).Returns(settings);

            MemoryRepositoryStorage repository = EmptyRepository(tempRoot);
            ManualBackupService backupService = PlainService(tempRoot, repository, settingsService.Object);

            try
            {
                ManualBackupResult missingPassword = await backupService.RunScheduledBackupIfDueAsync(new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
                Assert.IsFalse(missingPassword.Success);
                Assert.AreEqual(0, backupService.ListBackups(tempRoot).Count);

                settings.ManualBackupEncrypt = false;
                DateTime firstClock = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
                ManualBackupResult first = await backupService.RunScheduledBackupIfDueAsync(firstClock);
                Assert.IsTrue(first.Success, first.Error);
                Assert.IsFalse(first.Skipped);

                ManualBackupResult skipped = await backupService.RunScheduledBackupIfDueAsync(firstClock.AddHours(1));
                Assert.IsTrue(skipped.Success);
                Assert.IsTrue(skipped.Skipped);

                ManualBackupResult second = await backupService.RunScheduledBackupIfDueAsync(firstClock.AddHours(25));
                Assert.IsTrue(second.Success, second.Error);
                Assert.IsFalse(second.Skipped);
                Assert.AreEqual(1, backupService.ListBackups(tempRoot).Count);
                Assert.AreEqual(firstClock.AddHours(25), backupService.GetLastScheduledRunUtc(tempRoot));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task Restore_MergeClipboard_KeepsTheNewerItem()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-clip-" + Guid.NewGuid().ToString("N"));
            string historyFile = Path.Combine(tempRoot, "anote_clipboard_history.config");
            Directory.CreateDirectory(tempRoot);

            Guid sharedId = Guid.NewGuid();
            Guid backupOnlyId = Guid.NewGuid();
            Guid localOnlyId = Guid.NewGuid();
            var backupHistory = new ClipboardHistoryModel();
            backupHistory.Items.Add(new ClipboardItemModel
            {
                Id = sharedId,
                Kind = ClipboardItemKind.Text,
                Text = "old-text",
                CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            backupHistory.Items.Add(new ClipboardItemModel
            {
                Id = backupOnlyId,
                Kind = ClipboardItemKind.Text,
                Text = "from-backup",
                CreatedUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            });
            File.WriteAllBytes(historyFile, XmlUtils.SerializeToXmlBytes(backupHistory));

            var localHistory = new ClipboardHistoryModel();
            localHistory.Items.Add(new ClipboardItemModel
            {
                Id = sharedId,
                Kind = ClipboardItemKind.Text,
                Text = "newer-text",
                CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            localHistory.Items.Add(new ClipboardItemModel
            {
                Id = localOnlyId,
                Kind = ClipboardItemKind.Text,
                Text = "local-only",
                CreatedUtc = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc),
            });
            ClipboardHistoryModel saved = null;
            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.GetHistoryFilePath()).Returns(historyFile);
            clipboard.Setup(s => s.GetImagesDirectoryPath()).Returns(Path.Combine(tempRoot, "missing-images"));
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(localHistory);
            clipboard.Setup(s => s.TrySaveHistory(It.IsAny<ClipboardHistoryModel>()))
                .Callback<ClipboardHistoryModel>(model => saved = model)
                .Returns(true);

            MemoryRepositoryStorage repository = EmptyRepository(tempRoot);
            var rss = new Mock<IRssArticleCacheService>();
            rss.Setup(s => s.GetDatabaseFilePath()).Returns(Path.Combine(tempRoot, "missing.sqlite"));
            var backupService = new ManualBackupService(repository, clipboard.Object, rss.Object);

            try
            {
                ManualBackupResult created = await backupService.CreateBackupAsync(tempRoot);
                Assert.IsTrue(created.Success, created.Error);

                ManualBackupRestoreResult restored = await backupService.RestoreAsync(new ManualBackupRestoreRequest
                {
                    SourcePath = created.Folder,
                    Mode = ManualBackupRestoreMode.Merge,
                });

                Assert.IsTrue(restored.Success, restored.Error);
                Assert.IsTrue(restored.ClipboardRestored);
                Assert.IsNotNull(saved);
                Assert.AreEqual(3, saved.Items.Count);
                Assert.AreEqual("newer-text", saved.Items.Single(item => item.Id == sharedId).Text);
                Assert.IsTrue(saved.Items.Any(item => item.Text == "from-backup"));
                Assert.IsTrue(saved.Items.Any(item => item.Text == "local-only"));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task Restore_RejectsZipSlip()
        {
            string marker = "anote-zipslip-" + Guid.NewGuid().ToString("N") + ".txt";
            string escapedPath = Path.Combine(Path.GetTempPath(), marker);
            if (File.Exists(escapedPath))
                File.Delete(escapedPath);

            byte[] zip;
            using (var stream = new MemoryStream())
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
                {
                    ZipArchiveEntry entry = archive.CreateEntry("../" + marker);
                    using (Stream entryStream = entry.Open())
                    {
                        byte[] payload = Encoding.UTF8.GetBytes("escaped");
                        entryStream.Write(payload, 0, payload.Length);
                    }
                }
                zip = stream.ToArray();
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "anote-backup-slip-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            ManualBackupService backupService = PlainService(tempRoot, EmptyRepository(tempRoot));
            try
            {
                ManualBackupRestoreResult result = await backupService.RestoreAsync(new ManualBackupRestoreRequest
                {
                    ArchiveContent = zip,
                    Mode = ManualBackupRestoreMode.Merge,
                });
                Assert.IsFalse(result.Success);
                Assert.IsFalse(File.Exists(escapedPath));
            }
            finally
            {
                if (File.Exists(escapedPath))
                    File.Delete(escapedPath);
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        private static MemoryRepositoryStorage EmptyRepository(string tempRoot)
        {
            var repository = new MemoryRepositoryStorage { Location = Path.Combine(tempRoot, "live") };
            Directory.CreateDirectory(repository.Location);
            repository.Current = new NoteRepositoryModel();
            repository.Current.Notes.Add(new NoteModel { HtmlContent = "<h1>Note</h1><p>body</p>" });
            return repository;
        }

        private static ManualBackupService PlainService(
            string tempRoot,
            MemoryRepositoryStorage repository,
            ISettingsService settings = null)
        {
            var clipboard = new Mock<IClipboardHistoryService>();
            clipboard.Setup(s => s.GetHistoryFilePath()).Returns(Path.Combine(tempRoot, "missing-history"));
            clipboard.Setup(s => s.GetImagesDirectoryPath()).Returns(Path.Combine(tempRoot, "missing-images"));
            clipboard.Setup(s => s.LoadHistoryOrDefault()).Returns(new ClipboardHistoryModel());
            var rss = new Mock<IRssArticleCacheService>();
            rss.Setup(s => s.GetDatabaseFilePath()).Returns(Path.Combine(tempRoot, "missing.sqlite"));
            return new ManualBackupService(repository, clipboard.Object, rss.Object, settingsService: settings);
        }

        private sealed class MemoryRepositoryStorage : IRepositoryStorageService
        {
            public NoteRepositoryModel Current { get; set; }

            public string Location { get; set; }

            public RepositoryStorageLoadResult LoadRepositoryOrDefault(out NoteRepositoryModel repositoryModel)
            {
                repositoryModel = Current;
                return RepositoryStorageLoadResult.SuccessfullyLoaded;
            }

            public bool TrySaveRepository(NoteRepositoryModel repositoryModel)
            {
                Current = repositoryModel;
                return true;
            }

            public void ClearCache()
            {
            }

            public byte[] LoadRepositoryFile()
            {
                return XmlUtils.SerializeToXmlBytes(Current);
            }

            public bool TryLoadRepositoryFromFile(byte[] fileContent, out NoteRepositoryModel repository)
            {
                try
                {
                    using (var stream = new MemoryStream(fileContent))
                    {
                        XDocument xml = XDocument.Load(stream);
                        repository = XmlUtils.DeserializeFromXmlDocument<NoteRepositoryModel>(xml);
                        return repository != null;
                    }
                }
                catch (Exception)
                {
                    repository = null;
                    return false;
                }
            }

            public bool TryReplaceRepositoryFile(byte[] content)
            {
                if (!TryLoadRepositoryFromFile(content, out NoteRepositoryModel loaded))
                    return false;
                Current = loaded;
                return true;
            }

            public string GetLocation()
            {
                return Location;
            }
        }
    }
}
