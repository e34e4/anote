// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;

namespace AnoteTest.Services
{
    [TestClass]
    public class BackgroundSecondarySyncTest
    {
        [TestMethod]
        public void NewSettings_RefreshSecondaryStoresOnWifi()
        {
            Assert.IsTrue(new SettingsModel().BackgroundSyncSecondaryStores);
        }

        [TestMethod]
        public async Task SyncSecondaryStores_SkipsWhenOffOrMetered()
        {
            var off = new SettingsModel { BackgroundSyncSecondaryStores = false };
            SecondaryStoreSyncResult disabled = await BackgroundSecondarySync.SyncSecondaryStoresAsync(
                off, true, null, null, null, null, null);
            Assert.IsFalse(disabled.Ran);
            Assert.AreEqual(4, disabled.Skipped);

            var on = new SettingsModel { BackgroundSyncSecondaryStores = true };
            SecondaryStoreSyncResult metered = await BackgroundSecondarySync.SyncSecondaryStoresAsync(
                on, false, null, null, null, null, null);
            Assert.IsFalse(metered.Ran);
            Assert.AreEqual(0, metered.Succeeded);
        }

        [TestMethod]
        public async Task SyncSecondaryStores_RunsConfiguredStoresAndRssKeywords()
        {
            var settings = new SettingsModel { BackgroundSyncSecondaryStores = true };
            var booky = new Mock<IBookySyncService>();
            booky.SetupGet(s => s.IsConfigured).Returns(true);
            booky.Setup(s => s.SyncAsync()).ReturnsAsync(BookySyncResult.Success);

            var vault = new Mock<IPasswordVaultSyncService>();
            vault.SetupGet(s => s.IsConfigured).Returns(true);
            vault.Setup(s => s.SyncAsync()).ReturnsAsync(PasswordVaultSyncResult.NothingToSync);

            var tabs = new Mock<IAbroTabsSyncService>();
            tabs.SetupGet(s => s.IsConfigured).Returns(false);

            var hit = new RssKeywordHit { Title = "Ship the code", Keyword = "code", ItemKey = "a" };
            var notifier = new Mock<IRssKeywordNotifier>();

            SecondaryStoreSyncResult result = await BackgroundSecondarySync.SyncSecondaryStoresAsync(
                settings,
                true,
                booky.Object,
                vault.Object,
                tabs.Object,
                () => Task.FromResult(new RssRefreshResult { FeedsFetched = 1, KeywordHits = { hit } }),
                notifier.Object);

            Assert.IsTrue(result.Ran);
            Assert.AreEqual(3, result.Succeeded);
            Assert.AreEqual(1, result.Skipped);
            Assert.AreEqual(0, result.Failed);
            Assert.AreEqual(1, result.KeywordHits.Count);
            notifier.Verify(n => n.Notify(It.Is<IReadOnlyList<RssKeywordHit>>(hits => hits.Count == 1)), Times.Once);
        }

        [TestMethod]
        public async Task RssRefresh_NotifiesOnlyNewKeywordMatches()
        {
            var feedId = Guid.NewGuid();
            var repository = new NoteRepositoryModel();
            repository.RssFeeds.Add(new RssFeedModel
            {
                Id = feedId,
                Title = "Example",
                Url = "https://example.com/rss",
            });

            const string xml = @"<?xml version=""1.0""?>
<rss version=""2.0""><channel><title>Example Feed</title>
<item><title>Ship the code</title><link>https://example.com/a</link><guid>item-1</guid><description>preview</description></item>
<item><title>Weather</title><link>https://example.com/b</link><guid>item-2</guid><description>sun</description></item>
</channel></rss>";

            var rules = new List<AutomationRuleModel>
            {
                new AutomationRuleModel
                {
                    Enabled = true,
                    TriggerType = AutomationTriggerTypes.RssKeywordMatch,
                    MatchKeyword = "code",
                    ActionType = AutomationActionTypes.OpenRssTab,
                },
            };

            var cache = new Mock<IRssArticleCacheService>();
            cache.Setup(c => c.LoadArticles(It.IsAny<IEnumerable<Guid>>()))
                .Returns(new List<RssCachedArticleModel>());
            cache.Setup(c => c.MergeArticles(feedId, It.IsAny<IReadOnlyList<RssCachedArticleModel>>(), It.IsAny<long>()))
                .Returns(2);

            var automation = new Mock<IAutomationRulesEngine>();
            automation.Setup(a => a.EvaluateAsync(It.IsAny<string>(), It.IsAny<AutomationRuleContext>()))
                .Returns(Task.CompletedTask);

            RssRefreshResult first = await RssBackgroundRefresh.RefreshAsync(
                repository,
                cache.Object,
                rules,
                _ => Task.FromResult(xml),
                automation.Object,
                null);

            Assert.AreEqual(1, first.FeedsFetched);
            Assert.AreEqual(2, first.ArticlesMerged);
            Assert.AreEqual(1, first.KeywordHits.Count);
            Assert.AreEqual("code", first.KeywordHits[0].Keyword);
            Assert.AreEqual("Ship the code", first.KeywordHits[0].Title);

            cache.Setup(c => c.LoadArticles(It.IsAny<IEnumerable<Guid>>()))
                .Returns(new List<RssCachedArticleModel>
                {
                    new RssCachedArticleModel { FeedId = feedId, ItemKey = "g:item-1" },
                    new RssCachedArticleModel { FeedId = feedId, ItemKey = "g:item-2" },
                });

            RssRefreshResult second = await RssBackgroundRefresh.RefreshAsync(
                repository,
                cache.Object,
                rules,
                _ => Task.FromResult(xml),
                automation.Object,
                null);

            Assert.AreEqual(0, second.KeywordHits.Count);
        }

        [TestMethod]
        public void TryMatchKeyword_IgnoresEmptyKeywords()
        {
            var rules = new List<AutomationRuleModel>
            {
                new AutomationRuleModel
                {
                    Enabled = true,
                    TriggerType = AutomationTriggerTypes.RssKeywordMatch,
                    MatchKeyword = "   ",
                },
            };

            bool matched = RssBackgroundRefresh.TryMatchKeyword(
                rules,
                new AutomationRuleContext { AppendText = "anything", FeedTitle = "Feed" },
                out string keyword);

            Assert.IsFalse(matched);
            Assert.IsNull(keyword);
        }
    }
}
