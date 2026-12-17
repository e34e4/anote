using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.ViewModels;

namespace AnoteTest.ViewModels
{
    [TestClass]
    public class GlobalSearchViewModelTest
    {
        [TestMethod]
        public void ShortOrEmptyQuery_NeedsMoreCharactersAndProducesNoGroups()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Alpha</h1><p>content</p>" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            vm.Query = "a";
            Assert.IsFalse(vm.HasQuery);
            Assert.IsTrue(vm.NeedsMoreCharacters);
            Assert.IsFalse(vm.IsEmpty);

            vm.Search();
            Assert.AreEqual(0, vm.Groups.Count);
            Assert.AreEqual(0, vm.TotalCount);
        }

        [TestMethod]
        public void Search_FindsMatchesAcrossAllSevenSources()
        {
            Guid feedId = Guid.NewGuid();
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Apollo Note</h1><p>Launch checklist</p>" });
            repo.Bookmarks.Add(new BookmarkModel { Title = "Apollo Docs", Url = "https://apollo.example" });
            repo.RssFeeds.Add(new RssFeedModel { Id = feedId, Title = "Space", Url = "https://space.example/rss" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var clipHistory = new ClipboardHistoryModel();
            clipHistory.Items.Add(new ClipboardItemModel { Text = "Apollo clipboard snippet" });
            var clipMock = new Mock<IClipboardHistoryService>();
            clipMock.Setup(s => s.LoadHistoryOrDefault()).Returns(clipHistory);

            var mailStore = new MailStoreModel();
            mailStore.Messages.Add(new MailMessageModel
            {
                Subject = "Apollo Mission Update",
                From = "ops@example.com",
                DateUtc = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            });
            var mailMock = new Mock<IMailService>();
            mailMock.Setup(s => s.LoadStore()).Returns(mailStore);

            var tgMock = new Mock<ITelegramService>();
            tgMock.Setup(s => s.GetChats()).Returns(new List<TelegramChatModel>
            {
                new TelegramChatModel { Title = "Apollo Crew", LastMessagePreview = "Ready" }
            });

            var rssMock = new Mock<IRssArticleCacheService>();
            rssMock.Setup(s => s.LoadArticles(It.IsAny<IEnumerable<Guid>>())).Returns(new List<RssCachedArticleModel>
            {
                new RssCachedArticleModel { FeedId = feedId, Title = "Apollo Telemetry", Summary = "All systems nominal" }
            });

            var vault = new PasswordVaultModel();
            vault.Entries.Add(new PasswordEntryModel
            {
                Name = "Apollo Console",
                Username = "admin",
                Uris = new List<string> { "https://console.apollo.example" },
            });
            var pwMock = new Mock<IPasswordVaultService>();
            pwMock.Setup(s => s.IsUnlocked).Returns(true);
            pwMock.Setup(s => s.Vault).Returns(vault);

            var safeMock = new Mock<ISafeKeyService>();

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                clipMock.Object,
                mailMock.Object,
                tgMock.Object,
                rssMock.Object,
                pwMock.Object,
                safeMock.Object);

            vm.Query = "apollo";
            vm.Search();

            Assert.IsTrue(vm.HasQuery);
            Assert.IsFalse(vm.IsEmpty);
            Assert.AreEqual(7, vm.Groups.Count);
            Assert.AreEqual(7, vm.TotalCount);
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Note && g.TabIndex == 0 && !string.IsNullOrEmpty(g.Hits[0].Route)));
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Clip && g.TabIndex == 1));
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Bookmark && g.TabIndex == 2));
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Mail && g.TabIndex == 13));
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Telegram && g.TabIndex == 17));
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Rss && g.TabIndex == 18));
            Assert.IsTrue(vm.Groups.Any(g => g.Hits[0].Kind == GlobalSearchKind.Password && g.TabIndex == 16));
        }

        [TestMethod]
        public void Search_RespectsRecycledNotesClosedSafesAndLockedPasswordVault()
        {
            Guid closedSafeId = Guid.NewGuid();
            Guid openSafeId = Guid.NewGuid();

            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel
            {
                HtmlContent = "<h1>Secret Body</h1><p>phoenix-hidden</p>",
                SafeId = closedSafeId,
                Tags = new List<string> { "phoenix-tag" },
            });
            repo.Notes.Add(new NoteModel
            {
                HtmlContent = "<h1>Open Safe Note</h1><p>phoenix-open</p>",
                SafeId = openSafeId,
            });
            repo.Notes.Add(new NoteModel
            {
                HtmlContent = "<h1>Recycled</h1><p>phoenix-trash</p>",
                InRecyclingBin = true,
            });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var safeMock = new Mock<ISafeKeyService>();
            safeMock.Setup(s => s.IsSafeOpen(closedSafeId)).Returns(false);
            safeMock.Setup(s => s.IsSafeOpen(openSafeId)).Returns(true);

            var vault = new PasswordVaultModel();
            vault.Entries.Add(new PasswordEntryModel { Name = "phoenix-vault" });
            var pwMock = new Mock<IPasswordVaultService>();
            pwMock.Setup(s => s.IsUnlocked).Returns(false);
            pwMock.Setup(s => s.Vault).Returns(vault);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                pwMock.Object,
                safeMock.Object);

            // Body of closed safe must NOT match
            vm.Query = "phoenix-hidden";
            vm.Search();
            Assert.IsTrue(vm.IsEmpty);

            // Tag of closed safe matches with masked title "Encrypted note"
            vm.Query = "phoenix-tag";
            vm.Search();
            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual("Encrypted note", vm.Groups[0].Hits[0].Title);

            // Open safe body matches normally
            vm.Query = "phoenix-open";
            vm.Search();
            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual("Open Safe Note", vm.Groups[0].Hits[0].Title);

            // Recycled note is ignored
            vm.Query = "phoenix-trash";
            vm.Search();
            Assert.IsTrue(vm.IsEmpty);

            // Locked password vault returns no hits
            vm.Query = "phoenix-vault";
            vm.Search();
            Assert.IsTrue(vm.IsEmpty);
        }

        [TestMethod]
        public void Search_WhenOneSourceThrows_StillReturnsOtherHits()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Resilient</h1><p>still found</p>" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var clipMock = new Mock<IClipboardHistoryService>();
            clipMock.Setup(s => s.LoadHistoryOrDefault()).Throws(new InvalidOperationException("disk error"));

            var mailMock = new Mock<IMailService>();
            mailMock.Setup(s => s.LoadStore()).Throws(new InvalidOperationException("mail error"));

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                clipMock.Object,
                mailMock.Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            vm.Query = "Resilient";
            vm.Search();

            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual(GlobalSearchKind.Note, vm.Groups[0].Hits[0].Kind);
        }

        [TestMethod]
        public void CommandPalette_EmptyQueryShowsAllQuickActionsAndTabs()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            Assert.IsTrue(vm.MatchingActions.Count >= 6);
            Assert.AreEqual(MainViewTabCatalog.TabCount, vm.MatchingTabs.Count);
            Assert.IsTrue(vm.MatchingActions.Any(a => a.Id == CommandPaletteActionId.NewNote));
            Assert.IsTrue(vm.MatchingActions.Any(a => a.Id == CommandPaletteActionId.DailyJournal));
            Assert.IsTrue(vm.MatchingActions.Any(a => a.Id == CommandPaletteActionId.ScanQr));
            Assert.IsTrue(vm.MatchingActions.Any(a => a.Id == CommandPaletteActionId.ToggleLanBridge));
            Assert.IsTrue(vm.MatchingActions.Any(a => a.Id == CommandPaletteActionId.BackupNow));
        }

        [TestMethod]
        public void CommandPalette_FiltersTabsAndActionsAndMarksHiddenTabs()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var settings = new SettingsModel();
            settings.HiddenMainTabs.Add(17); // Telegram
            var settingsMock = new Mock<ISettingsService>();
            settingsMock.Setup(s => s.LoadSettingsOrDefault()).Returns(settings);

            var langMock = new Mock<ILanguageService>();
            langMock.Setup(l => l[It.IsAny<string>()]).Returns((string key) => key == "tab_tg" ? "Telegram" : key);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object,
                langMock.Object,
                settingsMock.Object);

            vm.Query = "telegram";
            vm.Search();

            Assert.AreEqual(1, vm.MatchingTabs.Count);
            Assert.AreEqual(17, vm.MatchingTabs[0].TabIndex);
            Assert.IsTrue(vm.MatchingTabs[0].IsHidden);
        }

        [TestMethod]
        public void CommandPalette_CommandOnlyPrefixSkipsContentSearch()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Backup plan</h1><p>details</p>" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            vm.Query = ">backup";
            vm.Search();

            Assert.IsTrue(vm.IsCommandOnlyMode);
            Assert.AreEqual(0, vm.Groups.Count);
            Assert.IsTrue(vm.MatchingActions.Any(a => a.Id == CommandPaletteActionId.BackupNow));
            Assert.IsTrue(vm.HasAnyMatches);
        }

        [TestMethod]
        public void CommandPalette_ReflectsLanBridgeRunningState()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var lanMock = new Mock<ILanBridgeService>();
            lanMock.Setup(s => s.IsRunning).Returns(true);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object,
                lanBridgeService: lanMock.Object);

            CommandPaletteAction lanAction = vm.MatchingActions.Single(a => a.Id == CommandPaletteActionId.ToggleLanBridge);
            Assert.AreEqual("Stop LAN bridge", lanAction.Title);
        }

        [TestMethod]
        public void CommandPalette_CreateNewNoteAndOpenOrCreateDailyJournal()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);
            repoMock.Setup(s => s.TrySaveRepository(repo)).Returns(true);

            var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            string newNoteRoute = vm.CreateNewNote(NoteType.Text);
            Assert.IsTrue(newNoteRoute.StartsWith("/note/"));
            Assert.AreEqual(1, repo.Notes.Count);

            string dailyRoute1 = vm.OpenOrCreateDailyJournal();
            Assert.IsTrue(dailyRoute1.StartsWith("/note/"));
            Assert.AreEqual(2, repo.Notes.Count);

            // Calling again returns the same daily note without creating a duplicate.
            string dailyRoute2 = vm.OpenOrCreateDailyJournal();
            Assert.AreEqual(dailyRoute1, dailyRoute2);
            Assert.AreEqual(2, repo.Notes.Count);
        }

        [TestMethod]
        public async Task SearchAsync_FindsMatchesAcrossAllTwelveSources()
        {
            Guid feedId = Guid.NewGuid();
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Apollo Note</h1><p>Launch checklist</p>" });
            repo.Bookmarks.Add(new BookmarkModel { Title = "Apollo Docs", Url = "https://apollo.example" });
            repo.RssFeeds.Add(new RssFeedModel { Id = feedId, Title = "Space", Url = "https://space.example/rss" });
            var contact = new ContactModel
            {
                Name = "Alex Mercer",
                Phones = new List<string> { "+1-555-0199" },
                Notes = "Apollo mission lead",
            };
            repo.Contacts.Add(contact);

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var clipHistory = new ClipboardHistoryModel();
            clipHistory.Items.Add(new ClipboardItemModel { Text = "Apollo clipboard snippet" });
            var clipMock = new Mock<IClipboardHistoryService>();
            clipMock.Setup(s => s.LoadHistoryOrDefault()).Returns(clipHistory);

            var mailStore = new MailStoreModel();
            mailStore.Messages.Add(new MailMessageModel
            {
                Subject = "Apollo Mission Update",
                From = "ops@example.com",
                DateUtc = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            });
            var mailMock = new Mock<IMailService>();
            mailMock.Setup(s => s.LoadStore()).Returns(mailStore);

            var tgMock = new Mock<ITelegramService>();
            tgMock.Setup(s => s.GetChats()).Returns(new List<TelegramChatModel>
            {
                new TelegramChatModel { Title = "Apollo Crew", LastMessagePreview = "Ready" }
            });

            var rssMock = new Mock<IRssArticleCacheService>();
            rssMock.Setup(s => s.LoadArticles(It.IsAny<IEnumerable<Guid>>())).Returns(new List<RssCachedArticleModel>
            {
                new RssCachedArticleModel { FeedId = feedId, Title = "Apollo Telemetry", Summary = "All systems nominal" }
            });

            var vault = new PasswordVaultModel();
            vault.Entries.Add(new PasswordEntryModel
            {
                Name = "Apollo Console",
                Username = "admin",
                Uris = new List<string> { "https://console.apollo.example" },
            });
            var pwMock = new Mock<IPasswordVaultService>();
            pwMock.Setup(s => s.IsUnlocked).Returns(true);
            pwMock.Setup(s => s.Vault).Returns(vault);

            var smsMock = new Mock<IDeviceSmsService>();
            smsMock.Setup(s => s.IsSupported).Returns(true);
            smsMock.Setup(s => s.HasReadPermission).Returns(true);
            smsMock.Setup(s => s.GetThreadsAsync()).ReturnsAsync(new List<SmsThreadModel>
            {
                new SmsThreadModel
                {
                    ThreadId = 42,
                    DisplayName = "Flight Control",
                    Address = "+1-555-0100",
                    Snippet = "Apollo launch window confirmed",
                    DateUtc = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc),
                }
            });

            var phoneMock = new Mock<IDevicePhoneService>();
            phoneMock.Setup(s => s.IsSupported).Returns(true);
            phoneMock.Setup(s => s.HasPermissions).Returns(true);
            phoneMock.Setup(s => s.GetCallLogAsync()).ReturnsAsync(new List<CallLogEntryModel>
            {
                new CallLogEntryModel
                {
                    Id = 7,
                    DisplayName = "Apollo Support",
                    Number = "+1-555-0142",
                    Direction = CallDirection.Incoming,
                    DateUtc = new DateTime(2026, 12, 11, 14, 30, 0, DateTimeKind.Utc),
                }
            });

            var calendarMock = new Mock<IDeviceCalendarService>();
            calendarMock.Setup(s => s.IsSupported).Returns(true);
            calendarMock.Setup(s => s.HasPermission).Returns(true);
            calendarMock.Setup(s => s.GetEventsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<DeviceEventModel>
            {
                new DeviceEventModel
                {
                    Id = 99,
                    Title = "Apollo Briefing",
                    Location = "Pad 39A",
                    StartUtc = DateTime.UtcNow.AddDays(2),
                    EndUtc = DateTime.UtcNow.AddDays(2).AddHours(1),
                }
            });

            var aiStore = new AbroAiStoreModel();
            aiStore.Conversations.Add(new AbroAiConversationModel
            {
                Title = "Orbital mechanics Q&A",
                ModifiedAt = new DateTime(2026, 12, 14, 18, 0, 0, DateTimeKind.Utc),
                Messages = new List<AbroAiMessageModel>
                {
                    new AbroAiMessageModel { Role = "user", Content = "Summarize the Apollo guidance computer architecture." }
                }
            });
            var aiMock = new Mock<IAbroAiStoreService>();
            aiMock.Setup(s => s.LoadOrDefault()).Returns(aiStore);

            using var vm = new GlobalSearchViewModel(
                repoMock.Object,
                clipMock.Object,
                mailMock.Object,
                tgMock.Object,
                rssMock.Object,
                pwMock.Object,
                new Mock<ISafeKeyService>().Object,
                deviceSmsService: smsMock.Object,
                devicePhoneService: phoneMock.Object,
                deviceCalendarService: calendarMock.Object,
                abroAiStoreService: aiMock.Object);

            vm.Query = "apollo";
            await vm.SearchAsync();

            Assert.IsFalse(vm.IsSearching);
            Assert.AreEqual(12, vm.Groups.Count);
            Assert.AreEqual(12, vm.TotalCount);
            Assert.AreEqual(12, vm.TotalUnfilteredCount);
            Assert.IsTrue(vm.Groups.Any(g => g.Kind == GlobalSearchKind.Contact && g.TabIndex == 3));
            Assert.IsTrue(vm.Groups.Any(g => g.Kind == GlobalSearchKind.Calendar && g.TabIndex == 5));
            Assert.IsTrue(vm.Groups.Any(g => g.Kind == GlobalSearchKind.Sms && g.TabIndex == 7));
            Assert.IsTrue(vm.Groups.Any(g => g.Kind == GlobalSearchKind.CallHistory && g.TabIndex == 11));
            Assert.IsTrue(vm.Groups.Any(g => g.Kind == GlobalSearchKind.AiHistory && g.TabIndex == 19));
        }

        [TestMethod]
        public async Task SearchAsync_SkipsUnsupportedOrUnpermittedDeviceSources()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var smsMock = new Mock<IDeviceSmsService>();
            smsMock.Setup(s => s.IsSupported).Returns(true);
            smsMock.Setup(s => s.HasReadPermission).Returns(false);

            var phoneMock = new Mock<IDevicePhoneService>();
            phoneMock.Setup(s => s.IsSupported).Returns(false);
            phoneMock.Setup(s => s.HasPermissions).Returns(true);

            var calendarMock = new Mock<IDeviceCalendarService>();
            calendarMock.Setup(s => s.IsSupported).Returns(true);
            calendarMock.Setup(s => s.HasPermission).Returns(false);

            using var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object,
                deviceSmsService: smsMock.Object,
                devicePhoneService: phoneMock.Object,
                deviceCalendarService: calendarMock.Object);

            vm.Query = "hello";
            await vm.SearchAsync();

            Assert.AreEqual(0, vm.TotalCount);
            smsMock.Verify(s => s.GetThreadsAsync(), Times.Never);
            phoneMock.Verify(s => s.GetCallLogAsync(), Times.Never);
            calendarMock.Verify(s => s.GetEventsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
        }

        [TestMethod]
        public async Task SourceFilterChips_FilterGroupsWithoutLosingUnfilteredCounts()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Orion</h1><p>Note 1</p>" });
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Orion</h1><p>Note 2</p>" });
            repo.Contacts.Add(new ContactModel { Name = "Orion Pax", Phones = new List<string> { "555-1234" } });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            using var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            vm.Query = "orion";
            await vm.SearchAsync();

            Assert.AreEqual(2, vm.Groups.Count);
            Assert.AreEqual(3, vm.TotalCount);
            Assert.AreEqual(3, vm.TotalUnfilteredCount);
            Assert.IsFalse(vm.HasActiveSourceFilter);

            // Select only Contact chip
            vm.ToggleSourceFilter(GlobalSearchKind.Contact);
            Assert.IsTrue(vm.HasActiveSourceFilter);
            Assert.IsTrue(vm.IsSourceSelected(GlobalSearchKind.Contact));
            Assert.AreEqual(1, vm.Groups.Count);
            Assert.AreEqual(GlobalSearchKind.Contact, vm.Groups[0].Kind);
            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual(3, vm.TotalUnfilteredCount);
            Assert.AreEqual(2, vm.GetSourceHitCount(GlobalSearchKind.Note));

            // Multi-select Note + Contact
            vm.ToggleSourceFilter(GlobalSearchKind.Note);
            Assert.AreEqual(2, vm.Groups.Count);
            Assert.AreEqual(3, vm.TotalCount);

            // Filter to a source with 0 hits -> IsEmpty becomes true while unfiltered count remains 3
            vm.ClearSourceFilters();
            vm.ToggleSourceFilter(GlobalSearchKind.Sms);
            Assert.AreEqual(0, vm.TotalCount);
            Assert.AreEqual(3, vm.TotalUnfilteredCount);
            Assert.IsTrue(vm.IsEmpty);

            // Clear filters restores all groups
            vm.ClearSourceFilters();
            Assert.IsFalse(vm.HasActiveSourceFilter);
            Assert.AreEqual(3, vm.TotalCount);
            Assert.AreEqual(12, vm.SourceChips.Count);
            Assert.AreEqual(2, vm.SourceChips.Single(c => c.Kind == GlobalSearchKind.Note).HitCount);
        }

        [TestMethod]
        public async Task SearchAsync_WhenCancelled_ThrowsAndPreservesPreviousResults()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>Baseline</h1><p>Initial hit</p>" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            using var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            vm.Query = "Baseline";
            await vm.SearchAsync();
            Assert.AreEqual(1, vm.TotalCount);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            vm.Query = "SomethingElse";
            bool threw = false;
            try
            {
                await vm.SearchAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                threw = true;
            }

            Assert.IsTrue(threw);
            Assert.IsFalse(vm.IsSearching);
            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual("Baseline", vm.Groups[0].Hits[0].Title);
        }

        [TestMethod]
        public async Task SearchDebouncedAsync_SupersedesEarlierQueryAndReturnsLatest()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>AlphaFirst</h1><p>one</p>" });
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>BetaSecond</h1><p>two</p>" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            using var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object);

            vm.Query = "AlphaFirst";
            Task<bool> first = vm.SearchDebouncedAsync(debounceMs: 120);

            vm.Query = "BetaSecond";
            Task<bool> second = vm.SearchDebouncedAsync(debounceMs: 25);

            bool firstCompleted = await first;
            bool secondCompleted = await second;

            Assert.IsFalse(firstCompleted);
            Assert.IsTrue(secondCompleted);
            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual("BetaSecond", vm.Groups[0].Hits[0].Title);
        }

        [TestMethod]
        public async Task SearchAsync_WhenAsyncSourcesThrow_StillReturnsOtherHits()
        {
            NoteRepositoryModel repo = new NoteRepositoryModel();
            repo.Notes.Add(new NoteModel { HtmlContent = "<h1>ResilientAsync</h1><p>body</p>" });

            var repoMock = new Mock<IRepositoryStorageService>();
            repoMock.Setup(s => s.LoadRepositoryOrDefault(out repo))
                .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

            var smsMock = new Mock<IDeviceSmsService>();
            smsMock.Setup(s => s.IsSupported).Returns(true);
            smsMock.Setup(s => s.HasReadPermission).Returns(true);
            smsMock.Setup(s => s.GetThreadsAsync()).ThrowsAsync(new InvalidOperationException("sms provider error"));

            var calendarMock = new Mock<IDeviceCalendarService>();
            calendarMock.Setup(s => s.IsSupported).Returns(true);
            calendarMock.Setup(s => s.HasPermission).Returns(true);
            calendarMock.Setup(s => s.GetEventsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>()))
                .ThrowsAsync(new InvalidOperationException("calendar provider error"));

            var aiMock = new Mock<IAbroAiStoreService>();
            aiMock.Setup(s => s.LoadOrDefault()).Throws(new InvalidOperationException("ai store error"));

            using var vm = new GlobalSearchViewModel(
                repoMock.Object,
                new Mock<IClipboardHistoryService>().Object,
                new Mock<IMailService>().Object,
                new Mock<ITelegramService>().Object,
                new Mock<IRssArticleCacheService>().Object,
                new Mock<IPasswordVaultService>().Object,
                new Mock<ISafeKeyService>().Object,
                deviceSmsService: smsMock.Object,
                deviceCalendarService: calendarMock.Object,
                abroAiStoreService: aiMock.Object);

            vm.Query = "ResilientAsync";
            await vm.SearchAsync();

            Assert.AreEqual(1, vm.TotalCount);
            Assert.AreEqual(GlobalSearchKind.Note, vm.Groups[0].Kind);
        }
    }
}
