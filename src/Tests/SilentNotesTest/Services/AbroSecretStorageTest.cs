// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace AnoteTest.Services
{
    [TestClass]
    public class AbroSecretStorageTest
    {
        private string _tempRoot;
        private string _secretRoot;
        private string _legacyAbroRoot;
        private string _legacyAnoteRoot;

        [TestInitialize]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "anote_secret_test_" + Guid.NewGuid().ToString("N"));
            _secretRoot = Path.Combine(_tempRoot, "private", "secrets");
            _legacyAnoteRoot = Path.Combine(_tempRoot, "legacy", "anote");
            _legacyAbroRoot = Path.Combine(_legacyAnoteRoot, "abro");
            Directory.CreateDirectory(_tempRoot);
        }

        [TestCleanup]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch (Exception)
            {
            }
        }

        [TestMethod]
        public void SecretFileStore_RoundTripsAndEncryptsAtRest()
        {
            const string plain = "{\"apiKey\":\"sk-PLAINTEXT-MARKER\",\"text\":\"conversation\"}";
            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);

            Assert.IsTrue(store.TryWriteText(AbroSecretMigration.AiStoreRelativePath, plain));

            string stored = File.ReadAllText(store.GetPath(AbroSecretMigration.AiStoreRelativePath), Encoding.UTF8);
            Assert.IsFalse(stored.Contains("sk-PLAINTEXT-MARKER", StringComparison.Ordinal));
            Assert.IsFalse(stored.Contains("conversation", StringComparison.Ordinal));
            StringAssert.Contains(stored, "anote-secret-v1");

            Assert.IsTrue(store.TryReadText(AbroSecretMigration.AiStoreRelativePath, out string roundTrip));
            Assert.AreEqual(plain, roundTrip);

            File.WriteAllText(store.GetPath(AbroSecretMigration.AiStoreRelativePath), "corrupt", Encoding.UTF8);
            Assert.IsFalse(store.TryReadText(AbroSecretMigration.AiStoreRelativePath, out _));
            Assert.IsFalse(store.TryWrite("../../escape.txt", new byte[] { 1 }));
        }

        [TestMethod]
        public void SecretFileStore_VerificationFailureKeepsExistingFile()
        {
            var goodStore = new SecretFileStore(new TestDataProtection(), _secretRoot);
            Assert.IsTrue(goodStore.TryWriteText("abro/ai/store.json", "old"));
            string before = File.ReadAllText(goodStore.GetPath("abro/ai/store.json"), Encoding.UTF8);

            var corruptingStore = new SecretFileStore(new CorruptingDataProtection(), _secretRoot);
            Assert.IsFalse(corruptingStore.TryWriteText("abro/ai/store.json", "new"));

            Assert.AreEqual(before, File.ReadAllText(goodStore.GetPath("abro/ai/store.json"), Encoding.UTF8));
            Assert.IsTrue(goodStore.TryReadText("abro/ai/store.json", out string value));
            Assert.AreEqual("old", value);
            Assert.AreEqual(0, Directory.GetFiles(Path.Combine(_secretRoot, "abro", "ai"), "*.tmp").Length);
        }

        [TestMethod]
        public void SecretFileStore_ProtectExceptionFailsWithoutWritingPlaintext()
        {
            var store = new SecretFileStore(new ThrowingProtectDataProtection(), _secretRoot);

            Assert.IsFalse(store.TryWriteText("abro/browser-settings.json", "{\"socks5Password\":\"secret\"}"));
            Assert.IsFalse(File.Exists(store.GetPath("abro/browser-settings.json")));
            Assert.IsFalse(Directory.Exists(_secretRoot)
                && Directory.EnumerateFiles(_secretRoot, "*", SearchOption.AllDirectories)
                    .Any(f => File.ReadAllText(f).Contains("secret", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void MigrateAbroAiStore_EncryptsVerifiesAndDeletesLegacy()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "ai", "store.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var model = new AbroAiStoreModel();
            var provider = new AbroAiProviderModel
            {
                Name = "Provider",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = "sk-LEGACY-KEY",
            };
            model.Providers.Add(provider);
            var conversation = new AbroAiConversationModel { Title = "Private chat" };
            conversation.Messages.Add(new AbroAiMessageModel { Role = "user", Content = "PRIVATE-CONVERSATION" });
            model.Conversations.Add(conversation);
            File.WriteAllText(legacyPath, AbroAiStoreFormat.Serialize(model), Encoding.UTF8);

            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);
            Assert.IsTrue(AbroSecretMigration.MigrateAbroAiStore(store, new[] { _legacyAbroRoot }));

            Assert.IsFalse(File.Exists(legacyPath));
            Assert.IsTrue(store.Exists(AbroSecretMigration.AiStoreRelativePath));
            string encrypted = File.ReadAllText(store.GetPath(AbroSecretMigration.AiStoreRelativePath), Encoding.UTF8);
            Assert.IsFalse(encrypted.Contains("sk-LEGACY-KEY", StringComparison.Ordinal));
            Assert.IsFalse(encrypted.Contains("PRIVATE-CONVERSATION", StringComparison.Ordinal));

            Assert.IsTrue(store.TryReadText(AbroSecretMigration.AiStoreRelativePath, out string decrypted));
            AbroAiStoreModel parsed = AbroAiStoreFormat.Parse(decrypted);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("sk-LEGACY-KEY", parsed.Providers[0].ApiKey);
            Assert.AreEqual("PRIVATE-CONVERSATION", parsed.Conversations[0].Messages[0].Content);

            // Idempotent second run.
            Assert.IsTrue(AbroSecretMigration.MigrateAbroAiStore(store, new[] { _legacyAbroRoot }));
            Assert.IsTrue(store.TryReadText(AbroSecretMigration.AiStoreRelativePath, out string decryptedAgain));
            Assert.AreEqual(decrypted, decryptedAgain);
        }

        [TestMethod]
        public void MigrateAbroBrowserSettings_PreservesProxyAndDeletesLegacy()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "browser-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var settings = new AbroBrowserSettingsModel
            {
                Socks5Enabled = true,
                Socks5Host = "127.0.0.1",
                Socks5Port = 1080,
                Socks5Username = "proxy-user",
                Socks5Password = "PROXY-SECRET",
                BlackMode = AbroBlackMode.Selectively,
                BlockImagesMode = AbroBlockImagesMode.Enable,
            };
            settings.EnsureDefaultEngines();
            File.WriteAllText(legacyPath, AbroBrowserSettingsFormat.Serialize(settings), Encoding.UTF8);

            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);
            Assert.IsTrue(AbroSecretMigration.MigrateAbroBrowserSettings(store, new[] { _legacyAbroRoot }));

            Assert.IsFalse(File.Exists(legacyPath));
            string encrypted = File.ReadAllText(store.GetPath(AbroSecretMigration.BrowserSettingsRelativePath), Encoding.UTF8);
            Assert.IsFalse(encrypted.Contains("PROXY-SECRET", StringComparison.Ordinal));

            Assert.IsTrue(store.TryReadText(AbroSecretMigration.BrowserSettingsRelativePath, out string decrypted));
            AbroBrowserSettingsModel parsed = AbroBrowserSettingsFormat.Parse(decrypted);
            Assert.IsNotNull(parsed);
            Assert.IsTrue(parsed.Socks5Enabled);
            Assert.AreEqual("proxy-user", parsed.Socks5Username);
            Assert.AreEqual("PROXY-SECRET", parsed.Socks5Password);
            Assert.AreEqual(AbroBlackMode.Selectively, parsed.BlackMode);
            Assert.AreEqual(AbroBlockImagesMode.Enable, parsed.BlockImagesMode);
        }

        [TestMethod]
        public void MigrateAbroCookies_EncryptsAndDeletesLegacyDumps()
        {
            string legacyDir = Path.Combine(_legacyAbroRoot, "cookies");
            Directory.CreateDirectory(legacyDir);
            string legacyFile = Path.Combine(legacyDir, "example.com.txt");
            File.WriteAllText(legacyFile, "session=COOKIE-SECRET", Encoding.UTF8);

            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);
            Assert.IsTrue(AbroSecretMigration.MigrateAbroCookies(store, new[] { _legacyAbroRoot }));

            Assert.IsFalse(File.Exists(legacyFile));
            string relative = AbroSecretMigration.GetCookieRelativePath("example.com.txt");
            Assert.IsTrue(store.Exists(relative));
            Assert.IsFalse(File.ReadAllText(store.GetPath(relative), Encoding.UTF8).Contains("COOKIE-SECRET", StringComparison.Ordinal));
            Assert.IsTrue(store.TryReadText(relative, out string decrypted));
            Assert.AreEqual("session=COOKIE-SECRET", decrypted);
        }

        [TestMethod]
        public void MigrateFileOAuth_EncryptsPendingAndResponsesAndDeletesLegacy()
        {
            string legacyFileDir = Path.Combine(_legacyAnoteRoot, "file");
            string legacyLocationDir = Path.Combine(legacyFileDir, "location-1");
            Directory.CreateDirectory(legacyLocationDir);
            string pendingPath = Path.Combine(legacyFileDir, "oauth_pending.json");
            string responsePath = Path.Combine(legacyLocationDir, "oauth_response.json");
            File.WriteAllText(pendingPath, "{\"state\":\"state-secret\",\"codeVerifier\":\"VERIFIER-SECRET\"}", Encoding.UTF8);
            File.WriteAllText(responsePath, "{\"accessToken\":\"ACCESS-SECRET\",\"refreshToken\":\"REFRESH-SECRET\"}", Encoding.UTF8);

            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);
            Assert.IsTrue(AbroSecretMigration.MigrateFileOAuth(store, new[] { _legacyAnoteRoot }));

            Assert.IsFalse(File.Exists(pendingPath));
            Assert.IsFalse(File.Exists(responsePath));
            Assert.IsTrue(store.Exists(AbroSecretMigration.OAuthPendingRelativePath));
            string responseRelative = AbroSecretMigration.GetOAuthResponseRelativePath("location-1");
            Assert.IsTrue(store.Exists(responseRelative));

            Assert.IsFalse(File.ReadAllText(store.GetPath(AbroSecretMigration.OAuthPendingRelativePath), Encoding.UTF8).Contains("VERIFIER-SECRET", StringComparison.Ordinal));
            Assert.IsFalse(File.ReadAllText(store.GetPath(responseRelative), Encoding.UTF8).Contains("ACCESS-SECRET", StringComparison.Ordinal));

            Assert.IsTrue(store.TryReadText(AbroSecretMigration.OAuthPendingRelativePath, out string pending));
            StringAssert.Contains(pending, "VERIFIER-SECRET");
            Assert.IsTrue(store.TryReadText(responseRelative, out string response));
            StringAssert.Contains(response, "ACCESS-SECRET");
        }

        [TestMethod]
        public void Migration_KeepsLegacyCopyWhenEncryptionFailsAndRecoversLater()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "ai", "store.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            File.WriteAllText(legacyPath, "{\"version\":1,\"providers\":[],\"conversations\":[]}", Encoding.UTF8);

            var failingStore = new SecretFileStore(new ThrowingProtectDataProtection(), _secretRoot);
            Assert.IsFalse(AbroSecretMigration.MigrateAbroAiStore(failingStore, new[] { _legacyAbroRoot }));
            Assert.IsTrue(File.Exists(legacyPath));
            Assert.IsFalse(failingStore.Exists(AbroSecretMigration.AiStoreRelativePath));

            var workingStore = new SecretFileStore(new TestDataProtection(), _secretRoot);
            Assert.IsTrue(AbroSecretMigration.MigrateAbroAiStore(workingStore, new[] { _legacyAbroRoot }));
            Assert.IsFalse(File.Exists(legacyPath));
            Assert.IsTrue(workingStore.Exists(AbroSecretMigration.AiStoreRelativePath));
        }

        [TestMethod]
        public void Migration_KeepsLegacyCopyWhenPrivateDestinationIsCorrupt()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "ai", "store.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            File.WriteAllText(legacyPath, "{\"version\":1,\"providers\":[],\"conversations\":[]}", Encoding.UTF8);

            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);
            string destination = store.GetPath(AbroSecretMigration.AiStoreRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllText(destination, "corrupt-private", Encoding.UTF8);

            Assert.IsFalse(store.TryMigrateLegacyFile(legacyPath, AbroSecretMigration.AiStoreRelativePath, out SecretFileMigrationOutcome outcome));
            Assert.AreEqual(SecretFileMigrationOutcome.Failed, outcome);
            Assert.IsTrue(File.Exists(legacyPath));
            Assert.AreEqual("corrupt-private", File.ReadAllText(destination, Encoding.UTF8));
        }

        [TestMethod]
        public void AbroAiStoreService_MigratesLoadsAndSavesEncrypted()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "ai", "store.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var model = new AbroAiStoreModel();
            model.Providers.Add(new AbroAiProviderModel
            {
                Name = "Provider",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = "sk-LEGACY-KEY",
            });
            File.WriteAllText(legacyPath, AbroAiStoreFormat.Serialize(model), Encoding.UTF8);

            var service = new AbroAiStoreService(
                new TestDataProtection(),
                _secretRoot,
                new[] { _legacyAbroRoot });

            Assert.IsFalse(File.Exists(legacyPath));
            StringAssert.StartsWith(service.StoreFilePath, _secretRoot);

            AbroAiStoreModel loaded = service.LoadOrDefault();
            Assert.AreEqual("sk-LEGACY-KEY", loaded.Providers[0].ApiKey);

            loaded.Providers[0].ApiKey = "sk-NEW-KEY";
            Assert.IsTrue(service.TrySave(loaded));

            string onDisk = File.ReadAllText(service.StoreFilePath, Encoding.UTF8);
            Assert.IsFalse(onDisk.Contains("sk-NEW-KEY", StringComparison.Ordinal));

            var reread = new AbroAiStoreService(new TestDataProtection(), _secretRoot, Array.Empty<string>());
            Assert.AreEqual("sk-NEW-KEY", reread.LoadOrDefault().Providers[0].ApiKey);
        }

        [TestMethod]
        public void AbroAiStoreService_FallsBackToLegacyReadOnlyWhenProtectionUnavailable()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "ai", "store.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var model = new AbroAiStoreModel();
            model.Providers.Add(new AbroAiProviderModel
            {
                Name = "Provider",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = "sk-LEGACY-KEY",
            });
            File.WriteAllText(legacyPath, AbroAiStoreFormat.Serialize(model), Encoding.UTF8);

            var service = new AbroAiStoreService(
                new ThrowingProtectDataProtection(),
                _secretRoot,
                new[] { _legacyAbroRoot });

            Assert.IsTrue(File.Exists(legacyPath));
            AbroAiStoreModel loaded = service.LoadOrDefault();
            Assert.AreEqual("sk-LEGACY-KEY", loaded.Providers[0].ApiKey);
            Assert.IsFalse(service.TrySave(loaded));
            Assert.IsTrue(File.Exists(legacyPath));
        }

        [TestMethod]
        public void AbroBrowserSettingsService_MigratesProxySettingsAndEncryptsAtRest()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "browser-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var settings = new AbroBrowserSettingsModel
            {
                Socks5Enabled = true,
                Socks5Host = "127.0.0.1",
                Socks5Port = 1080,
                Socks5Username = "proxy-user",
                Socks5Password = "PROXY-SECRET",
            };
            settings.EnsureDefaultEngines();
            File.WriteAllText(legacyPath, AbroBrowserSettingsFormat.Serialize(settings), Encoding.UTF8);

            var service = new AbroBrowserSettingsService(
                new TestDataProtection(),
                _secretRoot,
                new[] { _legacyAbroRoot });

            Assert.IsFalse(File.Exists(legacyPath));
            StringAssert.StartsWith(service.StoreFilePath, _secretRoot);

            AbroBrowserSettingsModel loaded = service.LoadOrDefault();
            Assert.AreEqual("PROXY-SECRET", loaded.Socks5Password);
            Assert.AreEqual("127.0.0.1", loaded.Socks5Host);

            loaded.Socks5Password = "PROXY-SECRET-2";
            Assert.IsTrue(service.TrySave(loaded));
            string onDisk = File.ReadAllText(service.StoreFilePath, Encoding.UTF8);
            Assert.IsFalse(onDisk.Contains("PROXY-SECRET-2", StringComparison.Ordinal));

            var reread = new AbroBrowserSettingsService(
                new TestDataProtection(),
                _secretRoot,
                Array.Empty<string>());
            Assert.AreEqual("PROXY-SECRET-2", reread.LoadOrDefault().Socks5Password);
        }

        [TestMethod]
        public void AbroBrowserSettingsService_FallsBackToLegacyReadOnlyWhenProtectionUnavailable()
        {
            string legacyPath = Path.Combine(_legacyAbroRoot, "browser-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));
            var settings = new AbroBrowserSettingsModel { Socks5Password = "PROXY-SECRET" };
            File.WriteAllText(legacyPath, AbroBrowserSettingsFormat.Serialize(settings), Encoding.UTF8);

            var service = new AbroBrowserSettingsService(
                new ThrowingProtectDataProtection(),
                _secretRoot,
                new[] { _legacyAbroRoot });

            Assert.AreEqual("PROXY-SECRET", service.LoadOrDefault().Socks5Password);
            Assert.IsFalse(service.TrySave(service.LoadOrDefault()));
            Assert.IsTrue(File.Exists(legacyPath));
        }

        [TestMethod]
        public void AbroAiStoreFormat_OmitsApiKeysForSyncPayload()
        {
            var model = new AbroAiStoreModel();
            model.Providers.Add(new AbroAiProviderModel
            {
                Name = "Provider",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = "sk-UPLOAD-SECRET",
            });
            var conversation = new AbroAiConversationModel { Title = "Chat" };
            conversation.Messages.Add(new AbroAiMessageModel { Role = "user", Content = "hello" });
            model.Conversations.Add(conversation);

            string localJson = AbroAiStoreFormat.Serialize(model);
            StringAssert.Contains(localJson, "sk-UPLOAD-SECRET");

            string syncJson = AbroAiStoreFormat.Serialize(model, includeSecrets: false);
            Assert.IsFalse(syncJson.Contains("sk-UPLOAD-SECRET", StringComparison.Ordinal));
            Assert.IsFalse(syncJson.Contains("\"apiKey\"", StringComparison.Ordinal));
            StringAssert.Contains(syncJson, "hello");

            AbroAiStoreModel parsed = AbroAiStoreFormat.Parse(syncJson);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("Provider", parsed.Providers[0].Name);
            Assert.AreEqual(string.Empty, parsed.Providers[0].ApiKey);
            Assert.AreEqual("hello", parsed.Conversations[0].Messages[0].Content);
        }

        [TestMethod]
        public void AbroAiStoreService_MergeFromRemoteKeepsLocalApiKey()
        {
            var service = new AbroAiStoreService(
                new TestDataProtection(),
                _secretRoot,
                Array.Empty<string>());
            var provider = new AbroAiProviderModel
            {
                Name = "Provider",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = "sk-LOCAL-KEY",
                ModifiedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            var local = new AbroAiStoreModel();
            local.Providers.Add(provider);
            Assert.IsTrue(service.TrySave(local));

            var remote = new AbroAiStoreModel();
            var remoteProvider = new AbroAiProviderModel
            {
                Id = provider.Id,
                Name = "Provider renamed",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = string.Empty,
                ModifiedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            };
            remote.Providers.Add(remoteProvider);

            Assert.IsTrue(service.MergeFromRemote(remote));

            AbroAiStoreModel merged = service.LoadOrDefault();
            Assert.AreEqual("Provider renamed", merged.Providers[0].Name);
            Assert.AreEqual("sk-LOCAL-KEY", merged.Providers[0].ApiKey);
        }

        [TestMethod]
        public async Task AbroAiSyncService_DoesNotUploadApiKey()
        {
            var service = new AbroAiStoreService(
                new TestDataProtection(),
                _secretRoot,
                Array.Empty<string>());
            var store = new AbroAiStoreModel();
            store.Providers.Add(new AbroAiProviderModel
            {
                Name = "Provider",
                Url = "https://api.example/v1",
                ModelId = "model-1",
                ApiKey = "sk-NEVER-UPLOAD",
            });
            var conversation = new AbroAiConversationModel { Title = "Chat" };
            conversation.Messages.Add(new AbroAiMessageModel { Role = "user", Content = "remote chat" });
            store.Conversations.Add(conversation);
            Assert.IsTrue(service.TrySave(store));

            byte[] uploaded = null;
            var client = new Mock<ICloudStorageClient>();
            client
                .Setup(c => c.ExistsFileAsync(It.IsAny<string>(), It.IsAny<CloudStorageCredentials>()))
                .ReturnsAsync(false);
            client
                .Setup(c => c.UploadFileAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CloudStorageCredentials>()))
                .Callback<string, byte[], CloudStorageCredentials>((_, bytes, __) => uploaded = bytes)
                .Returns(Task.CompletedTask);

            var settings = new SettingsModel
            {
                AbroAiSyncEnabled = true,
                AbroAiSyncRemotePath = "ai.json",
                BookySyncUrl = "https://dav.example/remote/",
                BookySyncUsername = "alice",
                BookySyncPassword = "dav-password",
            };
            ISettingsService settingsService = CommonMocksAndStubs.SettingsService(settings);
            ICloudStorageClientFactory factory = CommonMocksAndStubs.CloudStorageClientFactory(client.Object);

            var syncService = new AbroAiSyncService(settingsService, service, factory);
            AbroAiSyncResult result = await syncService.SyncAsync();

            Assert.AreEqual(AbroAiSyncResult.Success, result);
            Assert.IsNotNull(uploaded);
            string json = Encoding.UTF8.GetString(uploaded);
            Assert.IsFalse(json.Contains("sk-NEVER-UPLOAD", StringComparison.Ordinal));
            Assert.IsFalse(json.Contains("\"apiKey\"", StringComparison.Ordinal));
            StringAssert.Contains(json, "remote chat");
        }

        [TestMethod]
        public void FileOAuthSecretStore_RoundTripsPendingAndResponseEncrypted()
        {
            var store = new SecretFileStore(new TestDataProtection(), _secretRoot);
            var oauthStore = new FileOAuthSecretStore(store);

            Assert.IsTrue(oauthStore.TryWritePending("{\"codeVerifier\":\"PENDING-SECRET\"}"));
            string pendingFile = store.GetPath(AbroSecretMigration.OAuthPendingRelativePath);
            Assert.IsFalse(File.ReadAllText(pendingFile, Encoding.UTF8).Contains("PENDING-SECRET", StringComparison.Ordinal));
            Assert.IsTrue(oauthStore.TryReadPending(out string pending));
            StringAssert.Contains(pending, "PENDING-SECRET");

            Assert.IsTrue(oauthStore.TryWriteResponse("location-1", "{\"accessToken\":\"RESPONSE-SECRET\"}"));
            string responseFile = store.GetPath(AbroSecretMigration.GetOAuthResponseRelativePath("location-1"));
            Assert.IsFalse(File.ReadAllText(responseFile, Encoding.UTF8).Contains("RESPONSE-SECRET", StringComparison.Ordinal));
            Assert.IsTrue(oauthStore.TryReadResponse("location-1", out string response));
            StringAssert.Contains(response, "RESPONSE-SECRET");

            Assert.IsTrue(oauthStore.TryDeletePending());
            Assert.IsFalse(oauthStore.TryReadPending(out _));
            Assert.IsTrue(oauthStore.TryDeleteLocation("location-1"));
            Assert.IsFalse(oauthStore.TryReadResponse("location-1", out _));
        }

        [TestMethod]
        public void SecretMigrationService_MigrateAllMovesKnownLegacySecrets()
        {
            string aiPath = Path.Combine(_legacyAbroRoot, "ai", "store.json");
            string settingsPath = Path.Combine(_legacyAbroRoot, "browser-settings.json");
            string cookiePath = Path.Combine(_legacyAbroRoot, "cookies", "example.com.txt");
            string pendingPath = Path.Combine(_legacyAnoteRoot, "file", "oauth_pending.json");
            string responsePath = Path.Combine(_legacyAnoteRoot, "file", "loc", "oauth_response.json");
            foreach (string path in new[] { aiPath, settingsPath, cookiePath, pendingPath, responsePath })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
            }
            File.WriteAllText(aiPath, "{\"version\":1,\"providers\":[],\"conversations\":[]}", Encoding.UTF8);
            File.WriteAllText(settingsPath, "{\"version\":1,\"engines\":[]}", Encoding.UTF8);
            File.WriteAllText(cookiePath, "sid=COOKIE", Encoding.UTF8);
            File.WriteAllText(pendingPath, "{\"state\":\"s\"}", Encoding.UTF8);
            File.WriteAllText(responsePath, "{\"accessToken\":\"a\"}", Encoding.UTF8);

            var migration = new SecretMigrationService(
                new TestDataProtection(),
                _secretRoot,
                new[] { _legacyAbroRoot },
                new[] { _legacyAnoteRoot });
            migration.MigrateAll();

            foreach (string legacyPath in new[] { aiPath, settingsPath, cookiePath, pendingPath, responsePath })
                Assert.IsFalse(File.Exists(legacyPath), "Legacy file should be removed: " + legacyPath);

            Assert.IsTrue(migration.Store.Exists(AbroSecretMigration.AiStoreRelativePath));
            Assert.IsTrue(migration.Store.Exists(AbroSecretMigration.BrowserSettingsRelativePath));
            Assert.IsTrue(migration.Store.Exists(AbroSecretMigration.GetCookieRelativePath("example.com.txt")));
            Assert.IsTrue(migration.Store.Exists(AbroSecretMigration.OAuthPendingRelativePath));
            Assert.IsTrue(migration.Store.Exists(AbroSecretMigration.GetOAuthResponseRelativePath("loc")));
        }

        private sealed class TestDataProtection : IDataProtectionService
        {
            private const byte Mask = 0x5A;

            public string Protect(byte[] unprotectedData)
            {
                if (unprotectedData == null)
                    return null;
                var masked = new byte[unprotectedData.Length];
                for (int i = 0; i < unprotectedData.Length; i++)
                    masked[i] = (byte)(unprotectedData[i] ^ Mask);
                return Convert.ToBase64String(masked);
            }

            public byte[] Unprotect(string protectedData)
            {
                byte[] masked = Convert.FromBase64String(protectedData);
                var result = new byte[masked.Length];
                for (int i = 0; i < masked.Length; i++)
                    result[i] = (byte)(masked[i] ^ Mask);
                return result;
            }
        }

        private sealed class CorruptingDataProtection : IDataProtectionService
        {
            public string Protect(byte[] unprotectedData)
            {
                return Convert.ToBase64String(unprotectedData ?? Array.Empty<byte>());
            }

            public byte[] Unprotect(string protectedData)
            {
                byte[] bytes = Convert.FromBase64String(protectedData);
                if (bytes.Length > 0)
                    bytes[0] ^= 0xFF;
                return bytes;
            }
        }

        private sealed class ThrowingProtectDataProtection : IDataProtectionService
        {
            public string Protect(byte[] unprotectedData)
            {
                throw new InvalidOperationException("Keystore unavailable");
            }

            public byte[] Unprotect(string protectedData)
            {
                throw new InvalidOperationException("Keystore unavailable");
            }
        }
    }
}
