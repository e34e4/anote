// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// A newly cached RSS article that matched an enabled keyword rule.
    /// </summary>
    public sealed class RssKeywordHit
    {
        /// <summary>Gets or sets the feed title.</summary>
        public string FeedTitle { get; set; }

        /// <summary>Gets or sets the article title.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets the article link.</summary>
        public string Link { get; set; }

        /// <summary>Gets or sets the keyword or expression that matched.</summary>
        public string Keyword { get; set; }

        /// <summary>Gets or sets the stable article key.</summary>
        public string ItemKey { get; set; }
    }

    /// <summary>
    /// Outcome of a background RSS refresh.
    /// </summary>
    public sealed class RssRefreshResult
    {
        /// <summary>Gets or sets how many feeds were fetched.</summary>
        public int FeedsFetched { get; set; }

        /// <summary>Gets or sets how many feeds failed.</summary>
        public int FeedsFailed { get; set; }

        /// <summary>Gets or sets how many articles were inserted or updated in the cache.</summary>
        public int ArticlesMerged { get; set; }

        /// <summary>Gets the keyword matches that should raise a notification.</summary>
        public List<RssKeywordHit> KeywordHits { get; } = new List<RssKeywordHit>();
    }

    /// <summary>
    /// Posts a notification when a background RSS refresh finds a keyword match.
    /// </summary>
    public interface IRssKeywordNotifier
    {
        /// <summary>Shows one notification per hit. Implementations cap the count.</summary>
        void Notify(IReadOnlyList<RssKeywordHit> hits);
    }

    /// <summary>
    /// Fetches subscribed RSS feeds into the local cache and reports keyword matches.
    /// The RSS tab uses the same parser; this path is for background refresh without UI.
    /// </summary>
    public static class RssBackgroundRefresh
    {
        /// <summary>How many new articles may run automation and notifications in one pass.</summary>
        public const int MaxAutomationItems = 40;

        /// <summary>
        /// Downloads each subscribed feed, merges articles, and evaluates RSS keyword rules
        /// for items that were not already cached.
        /// </summary>
        public static async Task<RssRefreshResult> RefreshAsync(
            NoteRepositoryModel repository,
            IRssArticleCacheService cache,
            IEnumerable<AutomationRuleModel> rules,
            Func<string, Task<string>> downloadXml,
            IAutomationRulesEngine automation,
            IRepositoryStorageService storage)
        {
            var result = new RssRefreshResult();
            if (repository?.RssFeeds == null || repository.RssFeeds.Count == 0 || cache == null || downloadXml == null)
                return result;

            bool repositoryTouched = false;
            var pendingAutomation = new List<(RssFeedModel Feed, RssCachedArticleModel Article)>();

            foreach (RssFeedModel feed in repository.RssFeeds.ToList())
            {
                if (feed == null || string.IsNullOrWhiteSpace(feed.Url))
                    continue;

                try
                {
                    string xml = await downloadXml(feed.Url).ConfigureAwait(false);
                    RssFeedParser.ParsedFeed parsed = RssFeedParser.Parse(xml);
                    if (parsed == null)
                    {
                        result.FeedsFailed++;
                        continue;
                    }

                    result.FeedsFetched++;
                    if (!string.IsNullOrWhiteSpace(parsed.Title) &&
                        !string.Equals(feed.Title, parsed.Title, StringComparison.Ordinal))
                    {
                        feed.Title = parsed.Title;
                        feed.RefreshModifiedAt();
                        repositoryTouched = true;
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.SiteUrl) &&
                        !string.Equals(feed.SiteUrl, parsed.SiteUrl, StringComparison.Ordinal))
                    {
                        feed.SiteUrl = parsed.SiteUrl;
                        feed.RefreshModifiedAt();
                        repositoryTouched = true;
                    }

                    List<RssCachedArticleModel> fetched = parsed.Items
                        .Where(item => item != null && !string.IsNullOrWhiteSpace(item.ItemKey))
                        .Select(item => ToCachedArticle(feed.Id, item))
                        .ToList();

                    var knownKeys = new HashSet<string>(
                        cache.LoadArticles(new[] { feed.Id }).Select(article => article.ItemKey),
                        StringComparer.Ordinal);

                    result.ArticlesMerged += cache.MergeArticles(feed.Id, fetched);
                    foreach (RssCachedArticleModel article in fetched)
                    {
                        if (article == null || knownKeys.Contains(article.ItemKey))
                            continue;
                        pendingAutomation.Add((feed, article));
                    }
                }
                catch (Exception)
                {
                    result.FeedsFailed++;
                }
            }

            if (repositoryTouched)
                storage?.TrySaveRepository(repository);

            foreach ((RssFeedModel feed, RssCachedArticleModel article) in pendingAutomation
                .OrderByDescending(pair => pair.Article.PublishedAt ?? DateTime.MinValue)
                .Take(MaxAutomationItems))
            {
                string text = BuildArticleText(article);
                string feedTitle = feed?.Title ?? feed?.Url ?? string.Empty;
                var context = new AutomationRuleContext
                {
                    FeedTitle = feedTitle,
                    AppendText = text,
                };

                try
                {
                    if (automation != null)
                        await automation.EvaluateAsync(AutomationTriggerTypes.RssKeywordMatch, context).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }

                if (TryMatchKeyword(rules, context, out string keyword))
                {
                    result.KeywordHits.Add(new RssKeywordHit
                    {
                        FeedTitle = feedTitle,
                        Title = string.IsNullOrWhiteSpace(article.Title) ? feedTitle : article.Title,
                        Link = article.Link,
                        Keyword = keyword,
                        ItemKey = article.ItemKey,
                    });
                }
            }

            return result;
        }

        /// <summary>
        /// Returns true when an enabled RSS rule with a non-empty keyword matches.
        /// Empty keywords match every article and would notify on each new item, so they stay automation-only.
        /// </summary>
        public static bool TryMatchKeyword(
            IEnumerable<AutomationRuleModel> rules,
            AutomationRuleContext context,
            out string keyword)
        {
            keyword = null;
            if (rules == null)
                return false;

            foreach (AutomationRuleModel rule in rules)
            {
                if (rule == null || !rule.Enabled)
                    continue;
                if (string.IsNullOrWhiteSpace(rule.MatchKeyword))
                    continue;
                if (!AutomationRuleMatcher.TryMatch(
                    rule,
                    AutomationTriggerTypes.RssKeywordMatch,
                    context,
                    requireEnabled: true,
                    out _))
                {
                    continue;
                }

                keyword = rule.MatchKeyword.Trim();
                return true;
            }

            return false;
        }

        /// <summary>Downloads one feed the same way the RSS tab does.</summary>
        public static async Task<string> DownloadFeedXmlAsync(string url)
        {
            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) })
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation(
                    "User-Agent",
                    "aNote/1.0 (RSS Reader; +https://github.com/stommis/anote)");
                client.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Accept",
                    "application/rss+xml, application/atom+xml, application/xml, text/xml, */*");
                using (HttpResponseMessage response = await client.GetAsync(url).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        private static string BuildArticleText(RssCachedArticleModel article)
        {
            string text = (article?.Title ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(article?.Summary))
                text = text + "\n" + article.Summary.Trim();
            return text;
        }

        private static RssCachedArticleModel ToCachedArticle(Guid feedId, RssFeedParser.ParsedItem item)
        {
            return new RssCachedArticleModel
            {
                FeedId = feedId,
                ItemKey = item.ItemKey,
                Title = item.Title,
                Link = item.Link,
                Summary = item.Summary,
                ContentHtml = item.ContentHtml ?? string.Empty,
                PublishedAt = item.PublishedAt,
                CachedAt = DateTime.UtcNow,
            };
        }
    }
}
