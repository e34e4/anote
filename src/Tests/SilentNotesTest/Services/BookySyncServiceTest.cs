using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace AnoteTest.Services
{
    [TestClass]
    public class BookySyncServiceTest
    {
        [TestMethod]
        public async Task Sync_DisabledAndUnconfiguredDoNotTouchTheServer()
        {
            var cloud = new MemoryCloud();
            var settings = ConfiguredSettings();
            settings.BookySyncEnabled = false;
            var service = Create(settings, new NoteRepositoryModel(), cloud, out _);

            Assert.AreEqual(BookySyncResult.Disabled, await service.SyncAsync());
            Assert.AreEqual(0, cloud.Uploads);

            settings.BookySyncEnabled = true;
            settings.BookySyncUrl = "  ";
            Assert.AreEqual(BookySyncResult.NotConfigured, await service.SyncAsync());
            Assert.AreEqual(0, cloud.Uploads);
        }

        [TestMethod]
        public async Task Sync_MergesByIdAndKeepsTheNewerCopy()
        {
            Guid sharedId = Guid.NewGuid();
            Guid remoteOnlyId = Guid.NewGuid();
            Guid localOnlyId = Guid.NewGuid();
            DateTime older = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            DateTime newer = older.AddDays(2);

            var repository = new NoteRepositoryModel();
            repository.Bookmarks.Add(Bookmark(sharedId, "Local title", "https://example.com/shared", newer));
            repository.Bookmarks.Add(Bookmark(localOnlyId, "Local only", "https://example.com/local", older));

            var remote = new BookmarkListModel
            {
                Bookmark(sharedId, "Remote title", "https://example.com/shared", older),
                Bookmark(remoteOnlyId, "Remote only", "https://example.com/remote", newer),
            };

            var cloud = new MemoryCloud();
            cloud.Files["bookmarks.json"] = Encoding.UTF8.GetBytes(BookyJsonFormat.Serialize(remote));
            var messenger = new CountingMessenger();
            var service = Create(ConfiguredSettings(), repository, cloud, out MemoryRepository storage, messenger);

            Assert.AreEqual(BookySyncResult.Success, await service.SyncAsync());
            Assert.IsNull(service.LastError);
            Assert.AreEqual(1, storage.SaveCount);
            Assert.AreEqual(1, messenger.BookyChanges);
            Assert.AreEqual(1, cloud.Downloads);
            Assert.AreEqual(1, cloud.Uploads);

            Assert.AreEqual("Local title", repository.Bookmarks.FindById(sharedId).Title);
            Assert.AreEqual("Remote only", repository.Bookmarks.FindById(remoteOnlyId).Title);
            Assert.IsNotNull(repository.Bookmarks.FindById(localOnlyId));

            BookmarkListModel uploaded = BookyJsonFormat.Parse(Encoding.UTF8.GetString(cloud.Files["bookmarks.json"]));
            CollectionAssert.AreEquivalent(
                new[] { sharedId, remoteOnlyId, localOnlyId },
                uploaded.Select(item => item.Id).ToArray());

            repository.Bookmarks.FindById(sharedId).Title = "Edited locally";
            repository.Bookmarks.FindById(sharedId).ModifiedAt = newer.AddDays(1);
            remote.FindById(sharedId).Title = "Stale remote";
            remote.FindById(sharedId).ModifiedAt = newer;
            cloud.Files["bookmarks.json"] = Encoding.UTF8.GetBytes(BookyJsonFormat.Serialize(remote));

            Assert.AreEqual(BookySyncResult.Success, await service.SyncAsync());
            Assert.AreEqual("Edited locally", repository.Bookmarks.FindById(sharedId).Title);
        }

        [TestMethod]
        public async Task Sync_EqualTimestampKeepsLocalAndInvalidJsonFails()
        {
            Guid id = Guid.NewGuid();
            DateTime stamp = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
            var repository = new NoteRepositoryModel();
            repository.Bookmarks.Add(Bookmark(id, "Local", "https://example.com/a", stamp));

            var remote = new BookmarkListModel
            {
                Bookmark(id, "Remote", "https://example.com/a", stamp),
            };
            var cloud = new MemoryCloud();
            cloud.Files["bookmarks.json"] = Encoding.UTF8.GetBytes(BookyJsonFormat.Serialize(remote));
            var service = Create(ConfiguredSettings(), repository, cloud, out MemoryRepository storage);

            Assert.AreEqual(BookySyncResult.Success, await service.SyncAsync());
            Assert.AreEqual("Local", repository.Bookmarks.FindById(id).Title);
            Assert.AreEqual(0, storage.SaveCount);

            cloud.Files["bookmarks.json"] = Encoding.UTF8.GetBytes("{not json");
            Assert.AreEqual(BookySyncResult.Failed, await service.SyncAsync());
            StringAssert.Contains(service.LastError, "unexpected format");
            Assert.AreEqual("Local", repository.Bookmarks.FindById(id).Title);
            Assert.AreEqual(0, storage.SaveCount);
        }

        [TestMethod]
        public async Task SyncAfterDelete_DoesNotResurrectAndOverwritePushesLocal()
        {
            Guid deletedId = Guid.NewGuid();
            Guid localId = Guid.NewGuid();
            var repository = new NoteRepositoryModel();
            repository.Bookmarks.Add(Bookmark(localId, "Keep", "https://example.com/keep", DateTime.UtcNow));

            var remote = new BookmarkListModel
            {
                Bookmark(deletedId, "Gone", "https://example.com/gone", DateTime.UtcNow),
                Bookmark(localId, "Remote keep", "https://example.com/keep", DateTime.UtcNow.AddDays(-1)),
            };
            var cloud = new MemoryCloud();
            cloud.Files["bookmarks.json"] = Encoding.UTF8.GetBytes(BookyJsonFormat.Serialize(remote));
            var service = Create(ConfiguredSettings(), repository, cloud, out _);

            Assert.AreEqual(BookySyncResult.Success, await service.SyncAfterDeleteAsync(deletedId));
            Assert.IsNull(repository.Bookmarks.FindById(deletedId));
            Assert.IsFalse(Encoding.UTF8.GetString(cloud.Files["bookmarks.json"]).Contains(deletedId.ToString()));

            cloud.Files["bookmarks.json"] = Encoding.UTF8.GetBytes(BookyJsonFormat.Serialize(remote));
            cloud.Downloads = 0;
            Assert.AreEqual(BookySyncResult.Success, await service.OverwriteRemoteAsync());
            Assert.AreEqual(0, cloud.Downloads);
            BookmarkListModel uploaded = BookyJsonFormat.Parse(Encoding.UTF8.GetString(cloud.Files["bookmarks.json"]));
            Assert.AreEqual(1, uploaded.Count);
            Assert.AreEqual("Keep", uploaded[0].Title);
        }

        [TestMethod]
        public async Task Sync_MissingRemoteFileUploadsLocalWithoutAChangeMessage()
        {
            var repository = new NoteRepositoryModel();
            repository.Bookmarks.Add(Bookmark(Guid.NewGuid(), "Only local", "https://example.com", DateTime.UtcNow));
            var cloud = new MemoryCloud();
            var messenger = new CountingMessenger();
            var service = Create(ConfiguredSettings(), repository, cloud, out MemoryRepository storage, messenger);

            Assert.AreEqual(BookySyncResult.Success, await service.SyncAsync());
            Assert.AreEqual(0, storage.SaveCount);
            Assert.AreEqual(0, messenger.BookyChanges);
            Assert.AreEqual(1, cloud.Uploads);
            StringAssert.Contains(Encoding.UTF8.GetString(cloud.Files["bookmarks.json"]), "Only local");
        }

        private static BookySyncService Create(
            SettingsModel settings,
            NoteRepositoryModel repository,
            MemoryCloud cloud,
            out MemoryRepository storage,
            CountingMessenger messenger = null)
        {
            storage = new MemoryRepository(repository);
            return new BookySyncService(new MemorySettings(settings), storage, new SingleFactory(cloud), messenger ?? new CountingMessenger());
        }

        private static SettingsModel ConfiguredSettings()
        {
            return new SettingsModel
            {
                BookySyncEnabled = true,
                BookySyncUrl = "https://dav.example/files/me",
                BookySyncRemotePath = "booky/bookmarks.json",
                BookySyncUsername = "ada",
                BookySyncPassword = "secret",
            };
        }

        private static BookmarkModel Bookmark(Guid id, string title, string url, DateTime modified)
        {
            return new BookmarkModel
            {
                Id = id,
                Title = title,
                Url = url,
                CreatedAt = modified,
                ModifiedAt = modified,
            };
        }

        private sealed class MemorySettings : ISettingsService
        {
            public MemorySettings(SettingsModel model)
            {
                Model = model;
            }

            public SettingsModel Model { get; }

            public SettingsModel LoadSettingsOrDefault()
            {
                return Model;
            }

            public bool TrySaveSettingsToLocalDevice(SettingsModel model)
            {
                return true;
            }

            public byte[] TryReadSettingsFile()
            {
                return null;
            }

            public bool TryReplaceSettingsFile(byte[] content)
            {
                return false;
            }

            public void ClearCache()
            {
            }
        }

        private sealed class MemoryRepository : IRepositoryStorageService
        {
            public MemoryRepository(NoteRepositoryModel repository)
            {
                Repository = repository;
            }

            public NoteRepositoryModel Repository { get; }

            public int SaveCount { get; private set; }

            public RepositoryStorageLoadResult LoadRepositoryOrDefault(out NoteRepositoryModel repositoryModel)
            {
                repositoryModel = Repository;
                return RepositoryStorageLoadResult.SuccessfullyLoaded;
            }

            public bool TrySaveRepository(NoteRepositoryModel repositoryModel)
            {
                SaveCount++;
                return true;
            }

            public void ClearCache()
            {
            }

            public byte[] LoadRepositoryFile()
            {
                return null;
            }

            public bool TryReplaceRepositoryFile(byte[] content)
            {
                return false;
            }

            public bool TryLoadRepositoryFromFile(byte[] fileContent, out NoteRepositoryModel repository)
            {
                repository = null;
                return false;
            }

            public string GetLocation()
            {
                return string.Empty;
            }
        }

        private sealed class MemoryCloud : ICloudStorageClient
        {
            public Dictionary<string, byte[]> Files { get; } = new Dictionary<string, byte[]>();

            public int Uploads { get; set; }

            public int Downloads { get; set; }

            public CloudStorageCredentialsRequirements CredentialsRequirements
            {
                get { return CloudStorageCredentialsRequirements.None; }
            }

            public Task UploadFileAsync(string filename, byte[] fileContent, CloudStorageCredentials credentials)
            {
                Files[filename] = fileContent;
                Uploads++;
                return Task.CompletedTask;
            }

            public Task<byte[]> DownloadFileAsync(string filename, CloudStorageCredentials credentials)
            {
                Downloads++;
                return Task.FromResult(Files[filename]);
            }

            public Task DeleteFileAsync(string filename, CloudStorageCredentials credentials)
            {
                Files.Remove(filename);
                return Task.CompletedTask;
            }

            public Task<List<string>> ListFileNamesAsync(CloudStorageCredentials credentials)
            {
                return Task.FromResult(Files.Keys.ToList());
            }

            public Task<bool> ExistsFileAsync(string filename, CloudStorageCredentials credentials)
            {
                return Task.FromResult(Files.ContainsKey(filename));
            }
        }

        private sealed class SingleFactory : ICloudStorageClientFactory
        {
            private readonly ICloudStorageClient _client;

            public SingleFactory(ICloudStorageClient client)
            {
                _client = client;
            }

            public ICloudStorageClient GetByKey(string cloudStorageId)
            {
                return _client;
            }

            public IEnumerable<string> EnumerateCloudStorageIds()
            {
                return new[] { CloudStorageClientFactory.CloudStorageIdWebdav };
            }

            public CloudStorageMetadata GetCloudStorageMetadata(string cloudStorageId)
            {
                return null;
            }

            public IOAuth2CloudStorageClient CreateGoogleOAuthClient(string scope)
            {
                throw new NotSupportedException();
            }
        }

        private sealed class CountingMessenger : IMessengerService
        {
            public int BookyChanges { get; private set; }

            public void Register<TMessage>(object recipient, MessageHandler<object, TMessage> handler)
                where TMessage : class
            {
            }

            public void Unregister<TMessage>(object recipient)
                where TMessage : class
            {
            }

            public TMessage Send<TMessage>()
                where TMessage : class, new()
            {
                return Send(new TMessage());
            }

            public TMessage Send<TMessage>(TMessage message)
                where TMessage : class
            {
                if (message is BookyChangedMessage)
                    BookyChanges++;
                return message;
            }
        }
    }
}
