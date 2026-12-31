// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SilentNotes.Models;

namespace SilentNotes.Services
{
    /// <summary>
    /// Cross-platform implementation of <see cref="IPhoneSpamService"/> providing:
    /// 1. Wildcard/mask blocklist (<c>+7903*</c>, <c>8903*</c>, <c>*1234</c>, <c>?</c>).
    /// 2. AGContacts / Чей номер+ (<c>callerid.mbagc.ru</c>) offline database sync (LZMA + Protobuf
    ///    shards and accumulative deltas) plus Russian spam feeds (<c>zvonili.me</c>, <c>whocalls.ru</c>,
    ///    community Russian lists, and custom URL / file imports).
    /// 3. Live Russian AON &amp; MNP lookup (<c>callerid.mbagc.ru</c>, <c>zvonili.me</c>, <c>whocalls.ru</c>,
    ///    <c>voprosoff.net</c>, <c>zvonili.com</c>, <c>callfilter.app</c>, <c>num.voxlink.ru</c>, <c>htmlweb.ru</c>).
    /// </summary>
    internal partial class PhoneSpamService : IPhoneSpamService
    {
        private const string BlocklistFileName = "phone_blocklist.json";
        private const string SpamDbFileName = "phone_spam_db.json";
        private const string SpamMetaFileName = "phone_spam_meta.json";
        private const string OcidbShardFolderName = "ocidb_shards";

        private const string MbagcBaseUrl = "https://callerid.mbagc.ru/reviews";
        private const string CommunityRuSpamGistUrl =
            "https://gist.githubusercontent.com/SergeyDjam/35f6c82980ee35b7eb00e3133d02486b/raw/c9d14fc78c6b142fd36208efb13f42b787d8a739/phone-spam.txt";

        // Key Russian prefixes to prefetch during bulk update so offline coverage works immediately
        private static readonly string[] DefaultRussianShards = new[]
        {
            "+70", "+71", "+72", "+74950", "+749510", "+74952", "+74957", "+74990", "+74995", "+74999",
            "+780", "+7812", "+790", "+791", "+792", "+793", "+795", "+7960", "+7963", "+7965", "+7968", "+798", "+7999"
        };

        private readonly ISettingsService _settingsService;
        private readonly string _dataDirectory;
        private readonly object _syncRoot = new object();
        private readonly HttpClient _httpClient;

        private List<PhoneBlockRuleModel> _blockRules;
        private Dictionary<string, PhoneSpamEntryModel> _spamEntries;
        private List<string> _knownShardPrefixes = new List<string>();
        private PhoneSpamDatabaseStatus _status;

        public PhoneSpamService(ISettingsService settingsService)
            : this(settingsService, null)
        {
        }

        internal PhoneSpamService(ISettingsService settingsService, string dataDirectory)
        {
            _settingsService = settingsService;
            _dataDirectory = dataDirectory;
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5),
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Mobile Safari/537.36");

            EnsureLoaded();
        }

        /// <inheritdoc/>
        public bool IsBlocklistEnabled
        {
            get => _settingsService?.LoadSettingsOrDefault()?.PhoneBlocklistEnabled ?? true;
            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings != null && settings.PhoneBlocklistEnabled != value)
                {
                    settings.PhoneBlocklistEnabled = value;
                    _settingsService.TrySaveSettingsToLocalDevice(settings);
                }
            }
        }

        /// <inheritdoc/>
        public bool AutoBlockSpam
        {
            get => _settingsService?.LoadSettingsOrDefault()?.PhoneAutoBlockSpam ?? false;
            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings != null && settings.PhoneAutoBlockSpam != value)
                {
                    settings.PhoneAutoBlockSpam = value;
                    _settingsService.TrySaveSettingsToLocalDevice(settings);
                }
            }
        }

        /// <inheritdoc/>
        public bool SkipContactsWhenBlocking
        {
            get => _settingsService?.LoadSettingsOrDefault()?.PhoneSkipContactsWhenBlocking ?? true;
            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings != null && settings.PhoneSkipContactsWhenBlocking != value)
                {
                    settings.PhoneSkipContactsWhenBlocking = value;
                    _settingsService.TrySaveSettingsToLocalDevice(settings);
                }
            }
        }

        /// <inheritdoc/>
        public string CustomSpamSourceUrl
        {
            get => _settingsService?.LoadSettingsOrDefault()?.PhoneCustomSpamUrl ?? string.Empty;
            set
            {
                SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                if (settings != null)
                {
                    settings.PhoneCustomSpamUrl = value?.Trim() ?? string.Empty;
                    _settingsService.TrySaveSettingsToLocalDevice(settings);
                }
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<PhoneBlockRuleModel> GetBlockRules()
        {
            EnsureLoaded();
            lock (_syncRoot)
            {
                return _blockRules
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .ToList();
            }
        }

        /// <inheritdoc/>
        public PhoneBlockRuleModel AddBlockRule(string pattern, string label = null)
        {
            string normalized = PhoneBlockRuleModel.NormalizeMask(pattern);
            if (string.IsNullOrEmpty(normalized))
                return null;

            EnsureLoaded();
            lock (_syncRoot)
            {
                PhoneBlockRuleModel existing = _blockRules.FirstOrDefault(
                    r => string.Equals(PhoneBlockRuleModel.NormalizeMask(r.Pattern), normalized, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Pattern = pattern.Trim();
                    if (!string.IsNullOrWhiteSpace(label))
                        existing.Label = label.Trim();
                    existing.IsEnabled = true;
                    SaveBlockRulesUnsafe();
                    return existing;
                }

                var rule = new PhoneBlockRuleModel
                {
                    Id = Guid.NewGuid(),
                    Pattern = pattern.Trim(),
                    Label = label?.Trim() ?? string.Empty,
                    IsEnabled = true,
                    CreatedAtUtc = DateTime.UtcNow,
                };
                _blockRules.Insert(0, rule);
                SaveBlockRulesUnsafe();
                return rule;
            }
        }

        /// <inheritdoc/>
        public void SetBlockRuleEnabled(Guid id, bool isEnabled)
        {
            EnsureLoaded();
            lock (_syncRoot)
            {
                PhoneBlockRuleModel rule = _blockRules.FirstOrDefault(r => r.Id == id);
                if (rule != null)
                {
                    rule.IsEnabled = isEnabled;
                    SaveBlockRulesUnsafe();
                }
            }
        }

        /// <inheritdoc/>
        public void DeleteBlockRule(Guid id)
        {
            EnsureLoaded();
            lock (_syncRoot)
            {
                if (_blockRules.RemoveAll(r => r.Id == id) > 0)
                    SaveBlockRulesUnsafe();
            }
        }

        /// <inheritdoc/>
        public PhoneBlockRuleModel FindMatchingBlockRule(string phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber))
                return null;

            EnsureLoaded();
            lock (_syncRoot)
            {
                return _blockRules.FirstOrDefault(r => r.IsEnabled && r.Matches(phoneNumber));
            }
        }

        /// <inheritdoc/>
        public PhoneSpamDatabaseStatus GetDatabaseStatus()
        {
            EnsureLoaded();
            lock (_syncRoot)
            {
                _status.LocalRecordCount = _spamEntries.Count;
                _status.CachedShardCount = CountCachedShardFiles();
                return new PhoneSpamDatabaseStatus
                {
                    StableVersion = _status.StableVersion,
                    AccumulativeVersion = _status.AccumulativeVersion,
                    RemoteTotalRecords = _status.RemoteTotalRecords,
                    LocalRecordCount = _status.LocalRecordCount,
                    CachedShardCount = _status.CachedShardCount,
                    LastUpdatedUtc = _status.LastUpdatedUtc,
                };
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<PhoneSpamEntryModel> SearchLocalSpamEntries(string query = null, int maxResults = 150)
        {
            EnsureLoaded();
            string trimmed = query?.Trim();
            string digitsQuery = PhoneBlockRuleModel.NormalizeCanonicalDigits(trimmed);

            lock (_syncRoot)
            {
                IEnumerable<PhoneSpamEntryModel> items = _spamEntries.Values;
                if (!string.IsNullOrEmpty(trimmed))
                {
                    bool hasWildcard = trimmed.Contains('*') || trimmed.Contains('?');
                    items = items.Where(e =>
                        (hasWildcard && PhoneBlockRuleModel.MatchesPattern(trimmed, e.Number)) ||
                        (!string.IsNullOrEmpty(digitsQuery) && e.Number.Contains(digitsQuery, StringComparison.Ordinal)) ||
                        e.Number.Contains(trimmed.TrimStart('+'), StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(e.Category) && e.Category.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(e.Title) && e.Title.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(e.Comment) && e.Comment.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(e.Source) && e.Source.Contains(trimmed, StringComparison.OrdinalIgnoreCase)));
                }

                return items
                    .OrderByDescending(e => e.UpdatedAtUtc)
                    .ThenByDescending(e => e.NegativeCount)
                    .Take(maxResults)
                    .ToList();
            }
        }

        /// <inheritdoc/>
        public PhoneSpamEntryModel LookupLocal(string phoneNumber)
        {
            string canonical = PhoneBlockRuleModel.NormalizeCanonicalDigits(phoneNumber);
            if (string.IsNullOrEmpty(canonical))
                return null;

            EnsureLoaded();
            lock (_syncRoot)
            {
                if (_spamEntries.TryGetValue(canonical, out PhoneSpamEntryModel found))
                    return found;
            }

            // Also check cached AGContacts ocidb shard file on disk if present
            PhoneSpamEntryModel shardHit = TryLookupInCachedShard(canonical);
            if (shardHit != null)
            {
                UpsertSpamEntry(shardHit);
                return shardHit;
            }

            return null;
        }

        /// <inheritdoc/>
        public async Task<PhoneSpamEntryModel> LookupOnlineAsync(string phoneNumber)
        {
            string canonical = PhoneBlockRuleModel.NormalizeCanonicalDigits(phoneNumber);
            if (string.IsNullOrEmpty(canonical) || canonical.Length < 5)
                return null;

            PhoneSpamEntryModel local = LookupLocal(canonical);

            // Query Russian AON & MNP services concurrently
            Task<PhoneSpamEntryModel> mbagcTask = QueryMbagcInfo2Async(canonical);
            Task<PhoneSpamEntryModel> mbagcShardTask = QueryOrFetchMbagcShardAsync(canonical);
            Task<PhoneSpamEntryModel> mbagcPageTask = QueryMbagcWebPageAsync(canonical);
            Task<PhoneSpamEntryModel> zvoniliMeTask = QueryZvoniliMeAsync(canonical);
            Task<PhoneSpamEntryModel> whoCallsTask = QueryWhoCallsRuAsync(canonical);
            Task<PhoneSpamEntryModel> voprosoffTask = QueryVoprosoffAsync(canonical);
            Task<PhoneSpamEntryModel> zvoniliComTask = QueryZvoniliComAsync(canonical);
            Task<PhoneSpamEntryModel> callFilterTask = QueryCallFilterAppAsync(canonical);
            Task<(string oper, string region)> mnpTask = QueryRussianMnpAsync(canonical);

            try
            {
                await Task.WhenAll(
                    mbagcTask,
                    mbagcShardTask,
                    mbagcPageTask,
                    zvoniliMeTask,
                    whoCallsTask,
                    voprosoffTask,
                    zvoniliComTask,
                    callFilterTask,
                    mnpTask);
            }
            catch (Exception)
            {
            }

            var onlineCandidates = new List<PhoneSpamEntryModel>();
            if (mbagcTask.Status == TaskStatus.RanToCompletion && mbagcTask.Result != null) onlineCandidates.Add(mbagcTask.Result);
            if (mbagcShardTask.Status == TaskStatus.RanToCompletion && mbagcShardTask.Result != null) onlineCandidates.Add(mbagcShardTask.Result);
            if (mbagcPageTask.Status == TaskStatus.RanToCompletion && mbagcPageTask.Result != null) onlineCandidates.Add(mbagcPageTask.Result);
            if (zvoniliMeTask.Status == TaskStatus.RanToCompletion && zvoniliMeTask.Result != null) onlineCandidates.Add(zvoniliMeTask.Result);
            if (whoCallsTask.Status == TaskStatus.RanToCompletion && whoCallsTask.Result != null) onlineCandidates.Add(whoCallsTask.Result);
            if (voprosoffTask.Status == TaskStatus.RanToCompletion && voprosoffTask.Result != null) onlineCandidates.Add(voprosoffTask.Result);
            if (zvoniliComTask.Status == TaskStatus.RanToCompletion && zvoniliComTask.Result != null) onlineCandidates.Add(zvoniliComTask.Result);
            if (callFilterTask.Status == TaskStatus.RanToCompletion && callFilterTask.Result != null) onlineCandidates.Add(callFilterTask.Result);

            (string mnpOperator, string mnpRegion) = mnpTask.Status == TaskStatus.RanToCompletion
                ? mnpTask.Result
                : (null, null);

            if (local == null && onlineCandidates.Count == 0 && string.IsNullOrEmpty(mnpOperator) && string.IsNullOrEmpty(mnpRegion))
                return null;

            PhoneSpamEntryModel merged = MergeLookupCandidates(canonical, local, onlineCandidates, mnpOperator, mnpRegion);

            // Cache into local database if it has meaningful category/title/reviews
            if (merged.IsSpam || !string.IsNullOrWhiteSpace(merged.Category) || !string.IsNullOrWhiteSpace(merged.Title))
                UpsertSpamEntry(merged);

            return merged;
        }

        internal static PhoneSpamEntryModel MergeLookupCandidates(
            string canonical,
            PhoneSpamEntryModel local,
            IReadOnlyList<PhoneSpamEntryModel> onlineCandidates,
            string mnpOperator = null,
            string mnpRegion = null)
        {
            var merged = new PhoneSpamEntryModel
            {
                Number = canonical,
                Rating = PhoneSpamRating.Neutral,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            var metadataCandidates = new List<PhoneSpamEntryModel>();
            if (onlineCandidates != null)
                metadataCandidates.AddRange(onlineCandidates.Where(c => c != null));
            if (local != null)
                metadataCandidates.Add(local);

            var ratingCandidates = onlineCandidates != null && onlineCandidates.Any(c => c != null)
                ? onlineCandidates.Where(c => c != null).ToList()
                : (local != null ? new List<PhoneSpamEntryModel> { local } : new List<PhoneSpamEntryModel>());

            foreach (PhoneSpamEntryModel c in ratingCandidates)
            {
                merged.PositiveCount = Math.Max(merged.PositiveCount, c.PositiveCount);
                merged.NegativeCount = Math.Max(merged.NegativeCount, c.NegativeCount);
                merged.NeutralCount = Math.Max(merged.NeutralCount, c.NeutralCount);
            }

            if (merged.PositiveCount > merged.NegativeCount)
            {
                merged.Rating = PhoneSpamRating.Positive;
            }
            else if (merged.NegativeCount > merged.PositiveCount)
            {
                merged.Rating = PhoneSpamRating.Negative;
            }
            else
            {
                bool hasPositive = ratingCandidates.Any(c => c.Rating == PhoneSpamRating.Positive);
                bool hasNegative = ratingCandidates.Any(c => c.Rating == PhoneSpamRating.Negative);
                if (hasNegative && !hasPositive)
                    merged.Rating = PhoneSpamRating.Negative;
                else if (hasPositive && !hasNegative)
                    merged.Rating = PhoneSpamRating.Positive;
                else
                    merged.Rating = PhoneSpamRating.Neutral;
            }

            var sourceSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sources = new List<string>();
            void AddSources(string raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                foreach (string part in raw.Split(','))
                {
                    string trimmed = part.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && sourceSeen.Add(trimmed))
                        sources.Add(trimmed);
                }
            }

            foreach (PhoneSpamEntryModel c in metadataCandidates)
            {
                if (string.IsNullOrWhiteSpace(merged.Category) &&
                    !string.IsNullOrWhiteSpace(c.Category) &&
                    !string.Equals(c.Category, "Без категории", StringComparison.OrdinalIgnoreCase))
                {
                    // Avoid attaching a spam label (like "Мошенники") to a number with a positive consensus.
                    if (merged.Rating != PhoneSpamRating.Positive || !IsSpamCategoryText(c.Category))
                        merged.Category = c.Category;
                }
                if (string.IsNullOrWhiteSpace(merged.Title) && !string.IsNullOrWhiteSpace(c.Title))
                    merged.Title = c.Title;
                if (string.IsNullOrWhiteSpace(merged.Comment) && !string.IsNullOrWhiteSpace(c.Comment))
                    merged.Comment = c.Comment;
                if (string.IsNullOrWhiteSpace(merged.Operator) && !string.IsNullOrWhiteSpace(c.Operator))
                    merged.Operator = c.Operator;
                if (string.IsNullOrWhiteSpace(merged.Region) && !string.IsNullOrWhiteSpace(c.Region))
                    merged.Region = c.Region;

                AddSources(c.Source);
            }

            if (string.IsNullOrWhiteSpace(merged.Operator) && !string.IsNullOrWhiteSpace(mnpOperator))
            {
                merged.Operator = mnpOperator;
                AddSources("voxlink/htmlweb");
            }
            if (string.IsNullOrWhiteSpace(merged.Region) && !string.IsNullOrWhiteSpace(mnpRegion))
                merged.Region = mnpRegion;

            merged.Source = string.Join(", ", sources);
            return merged;
        }

        /// <inheritdoc/>
        public async Task<(int totalRecords, int updatedRecords, string statusText)> UpdateSpamDatabaseAsync(IProgress<string> progress = null)
        {
            EnsureLoaded();
            int updated = 0;
            var sourcesReached = new List<string>();

            // 1. AGContacts / Чей номер+ (callerid.mbagc.ru) version & index check
            progress?.Report("callerid.mbagc.ru: checking version…");
            string stableVer = null;
            int remoteTotal = 0;
            try
            {
                byte[] stVerBytes = await _httpClient.GetByteArrayAsync($"{MbagcBaseUrl}/getstableversion");
                ParseMbagcVersionProtobuf(stVerBytes, out stableVer, out int stableNumbers);
                remoteTotal += stableNumbers;

                byte[] accVerBytes = await _httpClient.GetByteArrayAsync($"{MbagcBaseUrl}/getaccumulativeversion");
                ParseMbagcVersionProtobuf(accVerBytes, out string accVer, out int accNumbers);
                remoteTotal = Math.Max(remoteTotal, accNumbers);

                lock (_syncRoot)
                {
                    if (!string.IsNullOrEmpty(stableVer))
                        _status.StableVersion = stableVer;
                    if (!string.IsNullOrEmpty(accVer))
                        _status.AccumulativeVersion = accVer;
                    if (remoteTotal > 0)
                        _status.RemoteTotalRecords = remoteTotal;
                }

                // Fetch accumulative index and download latest 25 Russian delta batches
                progress?.Report($"callerid.mbagc.ru: fetching deltas ({accVer})…");
                byte[] accIdxBytes = await _httpClient.GetByteArrayAsync($"{MbagcBaseUrl}/getaccumulativeindex");
                List<string> deltas = ParseMbagcIndexProtobuf(accIdxBytes);
                int deltaTake = Math.Min(25, deltas.Count);
                for (int i = deltas.Count - deltaTake; i < deltas.Count; i++)
                {
                    string deltaId = deltas[i];
                    try
                    {
                        byte[] lzmaData = await _httpClient.GetByteArrayAsync(
                            $"{MbagcBaseUrl}/getaccumulativefile?file={Uri.EscapeDataString(deltaId)}");
                        if (lzmaData != null && lzmaData.Length >= 13)
                        {
                            byte[] rawPb = LzmaDecoder.Decompress(lzmaData);
                            List<PhoneSpamEntryModel> parsed = ParseMbagcRecordsProtobuf(rawPb, "callerid.mbagc.ru");
                            updated += MergeEntriesBatch(parsed);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }

                // Fetch stable index & download key Russian shards (+ cache shard files on disk)
                if (!string.IsNullOrEmpty(stableVer))
                {
                    byte[] stIdxBytes = await _httpClient.GetByteArrayAsync($"{MbagcBaseUrl}/getstableindex");
                    List<string> shards = ParseMbagcIndexProtobuf(stIdxBytes);
                    lock (_syncRoot)
                    {
                        _knownShardPrefixes = shards;
                    }

                    string shardDir = GetShardDirectoryPath();
                    Directory.CreateDirectory(shardDir);

                    int shardIdx = 0;
                    foreach (string prefix in DefaultRussianShards)
                    {
                        shardIdx++;
                        progress?.Report($"callerid.mbagc.ru: shard {prefix} ({shardIdx}/{DefaultRussianShards.Length})…");
                        try
                        {
                            string url = $"{MbagcBaseUrl}/getstablefile?file={Uri.EscapeDataString(prefix)}&version={Uri.EscapeDataString(stableVer)}";
                            byte[] lzmaShard = await _httpClient.GetByteArrayAsync(url);
                            if (lzmaShard != null && lzmaShard.Length >= 13)
                            {
                                string shardFile = Path.Combine(shardDir, SanitizeShardFileName(prefix) + ".lzma");
                                File.WriteAllBytes(shardFile, lzmaShard);

                                byte[] rawPb = LzmaDecoder.Decompress(lzmaShard);
                                List<PhoneSpamEntryModel> parsed = ParseMbagcRecordsProtobuf(rawPb, "callerid.mbagc.ru");
                                // Store entries with negative rating or title in main fast dictionary
                                updated += MergeEntriesBatch(parsed.Where(e => e.IsSpam || !string.IsNullOrEmpty(e.Title)), maxPerShard: 400);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }

                sourcesReached.Add("callerid.mbagc.ru");
            }
            catch (Exception)
            {
            }

            // 2. Also import from local AGContacts installation on Android if available via readable path
            updated += TryImportDeviceAgcShards();

            // 3. Harvest recent Russian spam numbers from zvonili.me
            progress?.Report("zvonili.me: fetching recent spam reports…");
            try
            {
                int zvoniliCount = await FetchRecentFromZvoniliMeAsync();
                if (zvoniliCount > 0)
                {
                    updated += zvoniliCount;
                    sourcesReached.Add("zvonili.me");
                }
            }
            catch (Exception)
            {
            }

            // 4. Harvest recent Russian spam numbers from whocalls.ru
            progress?.Report("whocalls.ru: fetching recent spam reports…");
            try
            {
                int whoCallsCount = await FetchRecentFromWhoCallsRuAsync();
                if (whoCallsCount > 0)
                {
                    updated += whoCallsCount;
                    sourcesReached.Add("whocalls.ru");
                }
            }
            catch (Exception)
            {
            }

            // 5. Community Russian spam list (phone-spam.txt)
            progress?.Report("Russian spam list: downloading…");
            try
            {
                string txt = await _httpClient.GetStringAsync(CommunityRuSpamGistUrl);
                int gistCount = ImportSpamData(txt, "ru-community-list");
                if (gistCount > 0)
                {
                    updated += gistCount;
                    sourcesReached.Add("ru-community");
                }
            }
            catch (Exception)
            {
            }

            // 6. Optional user-configured custom spam database URL
            string customUrl = CustomSpamSourceUrl;
            if (!string.IsNullOrWhiteSpace(customUrl))
            {
                progress?.Report("Custom URL: downloading…");
                try
                {
                    string customContent = await _httpClient.GetStringAsync(customUrl);
                    int customCount = ImportSpamData(customContent, "custom-url");
                    if (customCount > 0)
                    {
                        updated += customCount;
                        sourcesReached.Add("custom-url");
                    }
                }
                catch (Exception)
                {
                }
            }

            int total;
            lock (_syncRoot)
            {
                _status.LastUpdatedUtc = DateTime.UtcNow;
                _status.LocalRecordCount = _spamEntries.Count;
                _status.CachedShardCount = CountCachedShardFiles();
                total = _spamEntries.Count;
                SaveSpamDatabaseUnsafe();
            }

            string summary = sourcesReached.Count > 0
                ? string.Join(", ", sourcesReached)
                : "offline";
            return (total, updated, summary);
        }
    }
}
