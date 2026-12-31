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
    internal partial class PhoneSpamService
    {

        /// <inheritdoc/>
        public int ImportSpamData(string content, string sourceName = "import")
        {
            if (string.IsNullOrWhiteSpace(content))
                return 0;

            EnsureLoaded();
            var parsed = new List<PhoneSpamEntryModel>();

            // Check if XML (e.g. voprosoff.net / AGContacts export)
            if (content.TrimStart().StartsWith("<"))
            {
                foreach (Match m in Regex.Matches(content, @"(?:number|phone|tel)[""'=\s>]+([+\d][\d\s()-]{6,16})", RegexOptions.IgnoreCase))
                {
                    string num = PhoneBlockRuleModel.NormalizeCanonicalDigits(m.Groups[1].Value);
                    if (num.Length >= 7)
                    {
                        parsed.Add(new PhoneSpamEntryModel
                        {
                            Number = num,
                            Rating = PhoneSpamRating.Negative,
                            NegativeCount = 1,
                            Category = "Спам / Нежелательный",
                            Source = sourceName,
                            UpdatedAtUtc = DateTime.UtcNow,
                        });
                    }
                }
            }

            // Line-based TXT / CSV: "+74950211749;marketing_telecom" or "+79031234567,Мошенники,Название"
            string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#") || line.StartsWith("//"))
                    continue;

                string[] parts = line.Split(new[] { ';', ',', '\t', '|' }, StringSplitOptions.None);
                string num = PhoneBlockRuleModel.NormalizeCanonicalDigits(parts[0]);
                if (num.Length < 7 || num.Length > 15)
                    continue;

                string category = parts.Length > 1 ? TranslateCategoryTag(parts[1].Trim()) : "Спам / Нежелательный";
                string title = parts.Length > 2 ? parts[2].Trim() : string.Empty;

                parsed.Add(new PhoneSpamEntryModel
                {
                    Number = num,
                    Rating = PhoneSpamRating.Negative,
                    NegativeCount = 1,
                    Category = category,
                    Title = title,
                    Source = sourceName,
                    UpdatedAtUtc = DateTime.UtcNow,
                });
            }

            int count = MergeEntriesBatch(parsed);
            lock (_syncRoot)
            {
                _status.LastUpdatedUtc = DateTime.UtcNow;
                SaveSpamDatabaseUnsafe();
            }
            return count;
        }

        /// <inheritdoc/>
        public void UpsertSpamEntry(PhoneSpamEntryModel entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Number))
                return;

            string canonical = PhoneBlockRuleModel.NormalizeCanonicalDigits(entry.Number);
            if (string.IsNullOrEmpty(canonical))
                return;

            entry.Number = canonical;
            entry.Source = PhoneSpamEntryModel.NormalizeSource(entry.Source);
            entry.UpdatedAtUtc = DateTime.UtcNow;

            EnsureLoaded();
            lock (_syncRoot)
            {
                _spamEntries[canonical] = entry;
                SaveSpamDatabaseUnsafe();
            }
        }

        /// <inheritdoc/>
        public void RemoveSpamEntry(string phoneNumber)
        {
            string canonical = PhoneBlockRuleModel.NormalizeCanonicalDigits(phoneNumber);
            if (string.IsNullOrEmpty(canonical))
                return;

            EnsureLoaded();
            lock (_syncRoot)
            {
                if (_spamEntries.Remove(canonical))
                    SaveSpamDatabaseUnsafe();
            }
        }

        /// <inheritdoc/>
        public void ClearSpamDatabase()
        {
            EnsureLoaded();
            lock (_syncRoot)
            {
                _spamEntries.Clear();
                SaveSpamDatabaseUnsafe();
            }
        }

        /// <inheritdoc/>
        public IncomingCallDecision EvaluateIncomingCall(string phoneNumber, bool isKnownContact)
        {
            var decision = new IncomingCallDecision();
            if (string.IsNullOrWhiteSpace(phoneNumber))
                return decision;

            if (isKnownContact && SkipContactsWhenBlocking)
                return decision;

            EnsureLoaded();

            // 1. Check user Blocklist rules / masks (e.g. +7903*)
            if (IsBlocklistEnabled)
            {
                lock (_syncRoot)
                {
                    PhoneBlockRuleModel matched = _blockRules.FirstOrDefault(r => r.IsEnabled && r.Matches(phoneNumber));
                    if (matched != null)
                    {
                        matched.BlockedCount++;
                        matched.LastBlockedAtUtc = DateTime.UtcNow;
                        SaveBlockRulesUnsafe();

                        decision.ShouldBlock = true;
                        decision.MatchedRule = matched;
                        decision.BlockReason = string.IsNullOrWhiteSpace(matched.Label)
                            ? $"Mask {matched.Pattern}"
                            : $"{matched.Pattern} ({matched.Label})";
                        return decision;
                    }
                }
            }

            // 2. Check local Spam DB
            PhoneSpamEntryModel spam = LookupLocal(phoneNumber);
            decision.SpamEntry = spam;
            if (AutoBlockSpam && spam != null && spam.IsSpam)
            {
                decision.ShouldBlock = true;
                decision.BlockReason = $"Spam DB: {spam.SummaryText}";
            }

            return decision;
        }

        private async Task<PhoneSpamEntryModel> QueryMbagcInfo2Async(string canonical)
        {
            try
            {
                string url = $"{MbagcBaseUrl}/info2/+{canonical}";
                string json = await _httpClient.GetStringAsync(url);
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                int ratingRaw = root.TryGetProperty("rating", out JsonElement rEl) ? rEl.GetInt32() : 0;
                int pos = root.TryGetProperty("positive", out JsonElement pEl) ? pEl.GetInt32() : 0;
                int neg = root.TryGetProperty("negative", out JsonElement nEl) ? nEl.GetInt32() : 0;
                int neu = root.TryGetProperty("neutral", out JsonElement uEl) ? uEl.GetInt32() : 0;
                string cat = root.TryGetProperty("category", out JsonElement cEl) ? cEl.GetString() : string.Empty;
                string title = root.TryGetProperty("title", out JsonElement tEl) ? tEl.GetString() : string.Empty;
                string comment = root.TryGetProperty("comment", out JsonElement mEl) ? mEl.GetString() : string.Empty;

                if (pos == 0 && neg == 0 && neu == 0 && string.IsNullOrWhiteSpace(cat) && string.IsNullOrWhiteSpace(title))
                    return null;

                PhoneSpamRating rating = neg > pos
                    ? PhoneSpamRating.Negative
                    : (pos > neg
                        ? PhoneSpamRating.Positive
                        : (ratingRaw == 2 ? PhoneSpamRating.Negative : (ratingRaw == 1 ? PhoneSpamRating.Positive : PhoneSpamRating.Neutral)));

                return new PhoneSpamEntryModel
                {
                    Number = canonical,
                    Rating = rating,
                    PositiveCount = pos,
                    NegativeCount = neg,
                    NeutralCount = neu,
                    Category = cat ?? string.Empty,
                    Title = title ?? string.Empty,
                    Comment = comment ?? string.Empty,
                    Source = "callerid.mbagc.ru",
                    UpdatedAtUtc = DateTime.UtcNow,
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<PhoneSpamEntryModel> QueryMbagcWebPageAsync(string canonical)
        {
            try
            {
                string html = await _httpClient.GetStringAsync($"https://callerid.mbagc.ru/{canonical}?lang=ru");
                if (string.IsNullOrWhiteSpace(html))
                    return null;

                Match metaMatch = Regex.Match(html, @"<p class=""text-muted""[^>]*>([^<]+)</p>", RegexOptions.IgnoreCase);
                Match catMatch = Regex.Match(html, @"<h6 class=""card-subtitle[^>]*>([^<]+)</h6>", RegexOptions.IgnoreCase);
                Match swMatch = Regex.Match(html, @"ng-switch on=""(\d)""", RegexOptions.IgnoreCase);

                string meta = metaMatch.Success ? WebUtility.HtmlDecode(metaMatch.Groups[1].Value).Trim() : string.Empty;
                string cat = catMatch.Success ? WebUtility.HtmlDecode(catMatch.Groups[1].Value).Trim() : string.Empty;
                int sw = swMatch.Success && int.TryParse(swMatch.Groups[1].Value, out int v) ? v : 3;

                if (string.IsNullOrEmpty(meta) && (string.IsNullOrEmpty(cat) || cat == "Без категории"))
                    return null;

                string oper = string.Empty;
                string region = meta;
                string[] parts = meta.Split(',');
                if (parts.Length >= 2)
                {
                    oper = parts[0].Trim();
                    region = string.Join(", ", parts.Skip(1).Select(p => p.Trim()));
                }

                return new PhoneSpamEntryModel
                {
                    Number = canonical,
                    Rating = sw == 2 ? PhoneSpamRating.Negative : (sw == 1 ? PhoneSpamRating.Positive : PhoneSpamRating.Neutral),
                    Category = cat == "Без категории" ? string.Empty : cat,
                    Operator = oper,
                    Region = region,
                    Source = "callerid.mbagc.ru",
                    UpdatedAtUtc = DateTime.UtcNow,
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<PhoneSpamEntryModel> QueryZvoniliMeAsync(string canonical)
        {
            try
            {
                string html = await _httpClient.GetStringAsync($"https://zvonili.me/phone/{canonical}");
                if (string.IsNullOrWhiteSpace(html) || html.Contains("404 - Страница не найдена"))
                    return null;

                Match statusMatch = Regex.Match(html, @"<span class=""review-status[^""]*"">([^<]+)</span>", RegexOptions.IgnoreCase);
                Match regionMatch = Regex.Match(html, @"<span itemprop=""address"">([^<]+)</span>", RegexOptions.IgnoreCase);
                Match dangerMatch = Regex.Match(html, @"<span class=""badge badge-danger"">(\d+)</span>", RegexOptions.IgnoreCase);

                string category = statusMatch.Success ? WebUtility.HtmlDecode(statusMatch.Groups[1].Value).Trim() : string.Empty;
                string region = regionMatch.Success ? WebUtility.HtmlDecode(regionMatch.Groups[1].Value).Trim() : string.Empty;
                int neg = dangerMatch.Success && int.TryParse(dangerMatch.Groups[1].Value, out int n) ? n : 0;

                if (string.IsNullOrEmpty(category) && string.IsNullOrEmpty(region) && neg == 0)
                    return null;

                bool isSpam = neg > 0 || IsSpamCategoryText(category);
                return new PhoneSpamEntryModel
                {
                    Number = canonical,
                    Rating = isSpam ? PhoneSpamRating.Negative : PhoneSpamRating.Neutral,
                    NegativeCount = neg,
                    Category = category,
                    Region = region,
                    Source = "zvonili.me",
                    UpdatedAtUtc = DateTime.UtcNow,
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<PhoneSpamEntryModel> QueryWhoCallsRuAsync(string canonical)
        {
            try
            {
                string tenDigits = canonical.Length == 11 && canonical.StartsWith("7")
                    ? canonical.Substring(1)
                    : canonical;
                string html = await _httpClient.GetStringAsync($"https://whocalls.ru/{tenDigits}");
                if (string.IsNullOrWhiteSpace(html) || html.Contains("Страница не найдена"))
                    return null;

                Match catMatch = Regex.Match(html, @"<span itemprop=""name"" class=""name"">([^<]+)</span>", RegexOptions.IgnoreCase);
                if (!catMatch.Success)
                    catMatch = Regex.Match(html, @"<div class=""call_type_tag"">([^<]+)</div>", RegexOptions.IgnoreCase);

                string category = catMatch.Success ? WebUtility.HtmlDecode(catMatch.Groups[1].Value).Trim() : string.Empty;
                if (string.IsNullOrEmpty(category))
                    return null;

                bool isSpam = IsSpamCategoryText(category);
                return new PhoneSpamEntryModel
                {
                    Number = canonical,
                    Rating = isSpam ? PhoneSpamRating.Negative : PhoneSpamRating.Neutral,
                    NegativeCount = isSpam ? 1 : 0,
                    Category = category,
                    Source = "whocalls.ru",
                    UpdatedAtUtc = DateTime.UtcNow,
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<PhoneSpamEntryModel> QueryVoprosoffAsync(string canonical)
        {
            try
            {
                string html = await _httpClient.GetStringAsync($"https://voprosoff.net/kto-zvonil/{canonical}");
                return ParseVoprosoffHtml(html, canonical);
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static PhoneSpamEntryModel ParseVoprosoffHtml(string html, string canonical)
        {
            if (string.IsNullOrWhiteSpace(html))
                return null;

            Match negMatch = Regex.Match(html, @"(\d+)x\s*отрицательн", RegexOptions.IgnoreCase);
            Match posMatch = Regex.Match(html, @"(\d+)x\s*положительн", RegexOptions.IgnoreCase);
            Match catMatch = Regex.Match(html, @"([1-9]\d*)x\s*(мошенники/обман|реклама/предложение услуг|коллекторы|опрос|спам|хулиганы)", RegexOptions.IgnoreCase);

            int neg = negMatch.Success && int.TryParse(negMatch.Groups[1].Value, out int n) ? n : 0;
            int pos = posMatch.Success && int.TryParse(posMatch.Groups[1].Value, out int p) ? p : 0;
            string cat = catMatch.Success ? catMatch.Groups[2].Value : string.Empty;

            if (neg == 0 && pos == 0 && string.IsNullOrEmpty(cat))
                return null;

            PhoneSpamRating rating = neg > pos
                ? PhoneSpamRating.Negative
                : (pos > neg ? PhoneSpamRating.Positive : PhoneSpamRating.Neutral);

            return new PhoneSpamEntryModel
            {
                Number = canonical,
                Rating = rating,
                NegativeCount = neg,
                PositiveCount = pos,
                Category = cat,
                Source = "voprosoff.net",
                UpdatedAtUtc = DateTime.UtcNow,
            };
        }

        private async Task<PhoneSpamEntryModel> QueryZvoniliComAsync(string canonical)
        {
            try
            {
                string eightDigits = canonical.Length == 11 && canonical.StartsWith("7")
                    ? "8" + canonical.Substring(1)
                    : canonical;
                string html = await _httpClient.GetStringAsync($"https://zvonili.com/phone/{eightDigits}");
                return ParseZvoniliComHtml(html, canonical);
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static PhoneSpamEntryModel ParseZvoniliComHtml(string html, string canonical)
        {
            if (string.IsNullOrWhiteSpace(html))
                return null;

            // Only match an explicit review-type/rating element rather than scanning site navigation or forms.
            Match catMatch = Regex.Match(
                html,
                @"<(?:span|div|strong|b|p)[^>]*class=""[^""]*(?:type|category|verdict|rating|status)[^""]*""[^>]*>\s*(Мошенники|Реклама|Коллекторы|Спам|Опрос|Финансовые услуги|Нежелательный звонок)\s*</",
                RegexOptions.IgnoreCase);
            if (!catMatch.Success)
                return null;

            string cat = WebUtility.HtmlDecode(catMatch.Groups[1].Value).Trim();
            bool isSpam = IsSpamCategoryText(cat);
            return new PhoneSpamEntryModel
            {
                Number = canonical,
                Rating = isSpam ? PhoneSpamRating.Negative : PhoneSpamRating.Neutral,
                NegativeCount = isSpam ? 1 : 0,
                Category = cat,
                Source = "zvonili.com",
                UpdatedAtUtc = DateTime.UtcNow,
            };
        }

        private async Task<PhoneSpamEntryModel> QueryCallFilterAppAsync(string canonical)
        {
            try
            {
                string resp = await _httpClient.GetStringAsync($"https://callfilter.app/api_for_mbagc/{canonical}");
                if (string.IsNullOrWhiteSpace(resp))
                    return null;

                using JsonDocument doc = JsonDocument.Parse(resp);
                JsonElement root = doc.RootElement;
                string cat = root.TryGetProperty("category", out JsonElement cEl) ? cEl.GetString() : string.Empty;
                string title = root.TryGetProperty("title", out JsonElement tEl) ? tEl.GetString() : string.Empty;
                int neg = root.TryGetProperty("negative", out JsonElement nEl) ? nEl.GetInt32() : 0;
                int pos = root.TryGetProperty("positive", out JsonElement pEl) ? pEl.GetInt32() : 0;

                if (string.IsNullOrEmpty(cat) && string.IsNullOrEmpty(title) && neg == 0 && pos == 0)
                    return null;

                PhoneSpamRating rating = neg > pos
                    ? PhoneSpamRating.Negative
                    : (pos > neg ? PhoneSpamRating.Positive : (IsSpamCategoryText(cat) ? PhoneSpamRating.Negative : PhoneSpamRating.Neutral));

                return new PhoneSpamEntryModel
                {
                    Number = canonical,
                    Rating = rating,
                    NegativeCount = neg,
                    PositiveCount = pos,
                    Category = cat ?? string.Empty,
                    Title = title ?? string.Empty,
                    Source = "callfilter.app",
                    UpdatedAtUtc = DateTime.UtcNow,
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<(string oper, string region)> QueryRussianMnpAsync(string canonical)
        {
            if (canonical.Length != 11 || !canonical.StartsWith("7"))
                return (null, null);

            string oper = null;
            string region = null;

            try
            {
                string voxJson = await _httpClient.GetStringAsync($"http://num.voxlink.ru/get/?num={canonical}");
                if (!string.IsNullOrWhiteSpace(voxJson))
                {
                    using JsonDocument doc = JsonDocument.Parse(voxJson);
                    if (doc.RootElement.TryGetProperty("operator", out JsonElement opEl))
                        oper = opEl.GetString();
                    if (doc.RootElement.TryGetProperty("region", out JsonElement regEl))
                    {
                        string r = regEl.GetString();
                        if (!string.IsNullOrWhiteSpace(r) && r != "-")
                            region = r;
                    }
                }
            }
            catch (Exception)
            {
            }

            if (string.IsNullOrWhiteSpace(region))
            {
                try
                {
                    string hwJson = await _httpClient.GetStringAsync($"https://htmlweb.ru/geo/api.php?json&telcod={canonical}");
                    if (!string.IsNullOrWhiteSpace(hwJson))
                    {
                        using JsonDocument doc = JsonDocument.Parse(hwJson);
                        if (doc.RootElement.TryGetProperty("region", out JsonElement regObj) &&
                            regObj.ValueKind == JsonValueKind.Object &&
                            regObj.TryGetProperty("name", out JsonElement regName))
                        {
                            region = regName.GetString();
                        }
                        if (string.IsNullOrWhiteSpace(oper) &&
                            doc.RootElement.TryGetProperty("0", out JsonElement opObj) &&
                            opObj.ValueKind == JsonValueKind.Object &&
                            opObj.TryGetProperty("oper", out JsonElement opName))
                        {
                            oper = opName.GetString();
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            return (oper, region);
        }
    }
}
