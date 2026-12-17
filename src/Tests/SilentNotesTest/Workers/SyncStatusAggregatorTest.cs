using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace AnoteTest.Workers
{
    [TestClass]
    public class SyncStatusAggregatorTest
    {
        [TestMethod]
        public void Collect_ReturnsAllTargetsWithTimestampsAndErrors()
        {
            var settings = new SettingsModel
            {
                Credentials = new SerializeableCloudStorageCredentials { CloudStorageId = "webdav" },
                BookySyncRemotePath = "bookmarks.json",
                PasswordVaultSyncRemotePath = "vault.anote",
                AbroTabsSyncRemotePath = "abro/tabs.json",
            };

            var syncState = new SynchronizationState(null);
            syncState.UpdateLastFinishedSynchronization();

            var booky = new Mock<IBookySyncService>();
            booky.SetupGet(s => s.IsConfigured).Returns(true);
            booky.SetupGet(s => s.LastError).Returns("401 Unauthorized");

            var clipboard = new Mock<IClipboardWebdavSyncService>();
            clipboard.SetupGet(s => s.IsConfigured).Returns(false);

            var vault = new Mock<IPasswordVaultSyncService>();
            vault.SetupGet(s => s.IsConfigured).Returns(true);
            vault.SetupGet(s => s.LastSyncUtc).Returns(new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc));

            var tabs = new Mock<IAbroTabsSyncService>();
            tabs.SetupGet(s => s.IsConfigured).Returns(true);

            var lan = new Mock<ILanBridgeService>();
            lan.SetupGet(s => s.IsRunning).Returns(true);
            lan.Setup(s => s.GetLanUrls()).Returns(new[] { "http://192.168.1.5:8765" });

            List<SyncTargetStatus> rows = SyncStatusAggregator.Collect(
                settings, syncState, booky.Object, clipboard.Object, vault.Object, tabs.Object, lan.Object);

            Assert.AreEqual(6, rows.Count);
            Assert.AreEqual("notes", rows[0].Key);
            Assert.IsTrue(rows[0].IsConfigured);
            Assert.IsNotNull(rows[0].LastSyncUtc);

            Assert.AreEqual("booky", rows[1].Key);
            Assert.IsTrue(rows[1].HasError);
            Assert.AreEqual("401 Unauthorized", rows[1].LastError);

            Assert.AreEqual("lan_bridge", rows[5].Key);
            Assert.IsTrue(rows[5].IsActive);
            Assert.AreEqual("http://192.168.1.5:8765", rows[5].Detail);
        }

        [TestMethod]
        public async Task SyncAllAsync_RunsConfiguredTargetsAndSummarizesResults()
        {
            var settings = new SettingsModel
            {
                Credentials = new SerializeableCloudStorageCredentials { CloudStorageId = "webdav" },
            };
            var syncState = new SynchronizationState(null);

            var booky = new Mock<IBookySyncService>();
            booky.SetupGet(s => s.IsConfigured).Returns(true);
            booky.Setup(s => s.SyncAsync()).ReturnsAsync(BookySyncResult.Success);

            var clipboard = new Mock<IClipboardWebdavSyncService>();
            clipboard.SetupGet(s => s.IsConfigured).Returns(true);
            clipboard.Setup(s => s.SyncNowAsync()).ReturnsAsync(false);
            clipboard.SetupGet(s => s.LastError).Returns("Timeout");

            var vault = new Mock<IPasswordVaultSyncService>();
            vault.SetupGet(s => s.IsConfigured).Returns(false);

            var tabs = new Mock<IAbroTabsSyncService>();
            tabs.SetupGet(s => s.IsConfigured).Returns(true);
            tabs.Setup(s => s.SyncAsync()).ReturnsAsync(AbroBrowserSyncResult.Success);

            bool notesRan = false;
            SyncAllResult result = await SyncStatusAggregator.SyncAllAsync(
                settings,
                () =>
                {
                    notesRan = true;
                    syncState.UpdateLastFinishedSynchronization();
                    return Task.CompletedTask;
                },
                syncState,
                booky.Object,
                clipboard.Object,
                vault.Object,
                tabs.Object);

            Assert.IsTrue(notesRan);
            Assert.AreEqual(3, result.Succeeded); // Notes + Booky + Abro Tabs
            Assert.AreEqual(1, result.Failed);    // Clipboard
            Assert.AreEqual(1, result.Skipped);   // Password Vault
            Assert.AreEqual(1, result.Errors.Count);
            StringAssert.Contains(result.Errors[0], "Timeout");
        }
    }
}
