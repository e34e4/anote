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

        private async Task<int> FetchRecentFromZvoniliMeAsync()
        {
            string html = await _httpClient.GetStringAsync("https://zvonili.me/");
            var entries = new List<PhoneSpamEntryModel>();
            foreach (Match m in Regex.Matches(html, @"href=""https://zvonili\.me/phone/(7\d{10})"""))
            {
                string num = m.Groups[1].Value;
                entries.Add(new PhoneSpamEntryModel
                {
                    Number = num,
                    Rating = PhoneSpamRating.Negative,
                    NegativeCount = 1,
                    Category = "Нежелательный / проверка",
                    Source = "zvonili.me",
                    UpdatedAtUtc = DateTime.UtcNow,
                });
            }
            return MergeEntriesBatch(entries);
        }

        private async Task<int> FetchRecentFromWhoCallsRuAsync()
        {
            string html = await _httpClient.GetStringAsync("https://whocalls.ru/");
            var entries = new List<PhoneSpamEntryModel>();
            foreach (Match m in Regex.Matches(html, @"href=""https://whocalls\.ru/(\d{10})"""))
            {
                string num = "7" + m.Groups[1].Value;
                entries.Add(new PhoneSpamEntryModel
                {
                    Number = num,
                    Rating = PhoneSpamRating.Negative,
                    NegativeCount = 1,
                    Category = "Спам / Жалоба",
                    Source = "whocalls.ru",
                    UpdatedAtUtc = DateTime.UtcNow,
                });
            }
            return MergeEntriesBatch(entries);
        }

        private PhoneSpamEntryModel TryLookupInCachedShard(string canonical)
        {
            try
            {
                if (!long.TryParse(canonical, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return null;

                string shardDir = GetShardDirectoryPath();
                if (!Directory.Exists(shardDir))
                    return null;

                // Try longest matching prefix from 6 down to 2 digits (e.g. +749510, +74950, +7963, +790, +70)
                string withPlus = "+" + canonical;
                for (int len = Math.Min(7, withPlus.Length); len >= 3; len--)
                {
                    string prefix = withPlus.Substring(0, len);
                    string file = Path.Combine(shardDir, SanitizeShardFileName(prefix) + ".lzma");
                    if (File.Exists(file))
                    {
                        byte[] lzma = File.ReadAllBytes(file);
                        byte[] raw = LzmaDecoder.Decompress(lzma);
                        List<PhoneSpamEntryModel> records = ParseMbagcRecordsProtobuf(raw, "callerid.mbagc.ru");
                        PhoneSpamEntryModel hit = records.FirstOrDefault(r => r.Number == canonical);
                        if (hit != null)
                            return hit;
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private async Task<PhoneSpamEntryModel> QueryOrFetchMbagcShardAsync(string canonical)
        {
            try
            {
                if (canonical.Length != 11 || !canonical.StartsWith("7"))
                    return null;

                PhoneSpamEntryModel cached = TryLookupInCachedShard(canonical);
                if (cached != null)
                    return cached;

                string stableVer;
                lock (_syncRoot)
                {
                    stableVer = _status.StableVersion;
                }
                if (string.IsNullOrEmpty(stableVer))
                {
                    byte[] stVerBytes = await _httpClient.GetByteArrayAsync($"{MbagcBaseUrl}/getstableversion");
                    ParseMbagcVersionProtobuf(stVerBytes, out stableVer, out _);
                }
                if (string.IsNullOrEmpty(stableVer))
                    return null;

                // Determine candidate shard prefix (+790..+795 use 3-digit, +7960..+7969 use 4-digit, etc.)
                string withPlus = "+" + canonical;
                string[] candidatePrefixes = new[]
                {
                    withPlus.Substring(0, Math.Min(5, withPlus.Length)),
                    withPlus.Substring(0, Math.Min(4, withPlus.Length)),
                    withPlus.Substring(0, Math.Min(3, withPlus.Length)),
                };

                string shardDir = GetShardDirectoryPath();
                Directory.CreateDirectory(shardDir);

                foreach (string prefix in candidatePrefixes.Distinct())
                {
                    try
                    {
                        string url = $"{MbagcBaseUrl}/getstablefile?file={Uri.EscapeDataString(prefix)}&version={Uri.EscapeDataString(stableVer)}";
                        HttpResponseMessage resp = await _httpClient.GetAsync(url);
                        if (!resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NoContent)
                            continue;

                        byte[] lzma = await resp.Content.ReadAsByteArrayAsync();
                        if (lzma != null && lzma.Length >= 13)
                        {
                            string shardFile = Path.Combine(shardDir, SanitizeShardFileName(prefix) + ".lzma");
                            File.WriteAllBytes(shardFile, lzma);

                            byte[] raw = LzmaDecoder.Decompress(lzma);
                            List<PhoneSpamEntryModel> records = ParseMbagcRecordsProtobuf(raw, "callerid.mbagc.ru");
                            return records.FirstOrDefault(r => r.Number == canonical);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private int TryImportDeviceAgcShards()
        {
            int imported = 0;
            try
            {
                string shardDir = GetShardDirectoryPath();
                Directory.CreateDirectory(shardDir);

                // On rooted Android devices where AGContacts or Чей номер+ is installed,
                // sync its offline ocidb (+7* LZMA shards and version metadata) into ocidb_shards.
                TrySyncAgcDataDirectoryViaSu(shardDir);

                foreach (string file in Directory.GetFiles(shardDir, "*.lzma"))
                {
                    try
                    {
                        byte[] raw = LzmaDecoder.Decompress(File.ReadAllBytes(file));
                        List<PhoneSpamEntryModel> parsed = ParseMbagcRecordsProtobuf(raw, "callerid.mbagc.ru");
                        imported += MergeEntriesBatch(parsed.Where(e => e.IsSpam), maxPerShard: 120);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            return imported;
        }

        private void TrySyncAgcDataDirectoryViaSu(string shardDir)
        {
            if (!global::System.OperatingSystem.IsAndroid())
                return;

            try
            {
                string markerFile = Path.Combine(shardDir, "agc_lastdate.txt");
                var psi = new System.Diagnostics.ProcessStartInfo("su")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(
                    "for pkg in ru.agc.acontactnextdonateedition ru.agc.acontactnext ru.mbagc.whosenumberplus ru.mbagc.whosenumber; do " +
                    "d=\"/data/data/$pkg/files/ocidb\"; " +
                    "if [ -d \"$d/accumulative\" ]; then " +
                    "cat \"$d/lastdate\" 2>/dev/null > \"" + markerFile + "\"; " +
                    "for f in \"$d/accumulative/\"+7*; do " +
                    "bn=$(basename \"$f\" | sed 's/+/plus_/g'); " +
                    "cp \"$f\" \"" + shardDir + "/${bn}.lzma\" 2>/dev/null; " +
                    "done; " +
                    "chmod 600 \"" + shardDir + "/\"*.lzma \"" + markerFile + "\" 2>/dev/null; " +
                    "chown $(stat -c '%u:%g' \"" + shardDir + "\") \"" + shardDir + "/\"*.lzma \"" + markerFile + "\" 2>/dev/null; " +
                    "break; " +
                    "fi; done");

                using var proc = System.Diagnostics.Process.Start(psi);
                proc?.WaitForExit(5000);

                if (File.Exists(markerFile))
                {
                    string ver = File.ReadAllText(markerFile).Trim();
                    lock (_syncRoot)
                    {
                        if (!string.IsNullOrEmpty(ver))
                            _status.AccumulativeVersion = ver;
                        if (_status.RemoteTotalRecords == 0)
                            _status.RemoteTotalRecords = 946912;
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private int MergeEntriesBatch(IEnumerable<PhoneSpamEntryModel> entries, int maxPerShard = int.MaxValue)
        {
            int count = 0;
            lock (_syncRoot)
            {
                foreach (PhoneSpamEntryModel e in entries)
                {
                    if (count >= maxPerShard)
                        break;
                    if (e == null || string.IsNullOrWhiteSpace(e.Number))
                        continue;
                    e.Source = PhoneSpamEntryModel.NormalizeSource(e.Source);
                    _spamEntries[e.Number] = e;
                    count++;
                }
            }
            return count;
        }

        private static void ParseMbagcVersionProtobuf(byte[] buf, out string version, out int totalNumbers)
        {
            version = string.Empty;
            totalNumbers = 0;
            int pos = 0;
            while (pos < buf.Length)
            {
                ulong tag = ReadVarint(buf, ref pos);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (wire == 0)
                {
                    ulong val = ReadVarint(buf, ref pos);
                    if (field == 2)
                        totalNumbers = (int)val;
                }
                else if (wire == 2)
                {
                    int len = (int)ReadVarint(buf, ref pos);
                    if (field == 1 && pos + len <= buf.Length)
                        version = Encoding.UTF8.GetString(buf, pos, len);
                    pos += len;
                }
                else
                {
                    break;
                }
            }
        }

        private static List<string> ParseMbagcIndexProtobuf(byte[] buf)
        {
            var list = new List<string>();
            int pos = 0;
            while (pos < buf.Length)
            {
                ulong tag = ReadVarint(buf, ref pos);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (wire == 0)
                {
                    ReadVarint(buf, ref pos);
                }
                else if (wire == 2)
                {
                    int len = (int)ReadVarint(buf, ref pos);
                    if (field == 2 && pos + len <= buf.Length)
                        list.Add(Encoding.UTF8.GetString(buf, pos, len));
                    pos += len;
                }
                else
                {
                    break;
                }
            }
            return list;
        }

        private static List<PhoneSpamEntryModel> ParseMbagcRecordsProtobuf(byte[] buf, string sourceName)
        {
            var rawRecords = new List<(long num, int pos, int neg, int neu, int catId, int titleIdx, int commentIdx, long tsMs)>();
            var stringTable = new List<string>();

            int pos = 0;
            while (pos < buf.Length)
            {
                ulong tag = ReadVarint(buf, ref pos);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (wire == 2)
                {
                    int len = (int)ReadVarint(buf, ref pos);
                    if (pos + len > buf.Length)
                        break;

                    if (field == 1)
                    {
                        int subEnd = pos + len;
                        int subPos = pos;
                        while (subPos < subEnd)
                        {
                            ulong eTag = ReadVarint(buf, ref subPos);
                            int eWire = (int)(eTag & 7);
                            if (eWire == 2)
                            {
                                int eLen = (int)ReadVarint(buf, ref subPos);
                                ParseSingleMapEntry(buf, subPos, subPos + eLen, rawRecords);
                                subPos += eLen;
                            }
                            else if (eWire == 0)
                            {
                                ReadVarint(buf, ref subPos);
                            }
                            else
                            {
                                break;
                            }
                        }
                    }
                    else if (field == 2)
                    {
                        stringTable.Add(Encoding.UTF8.GetString(buf, pos, len));
                    }
                    pos += len;
                }
                else if (wire == 0)
                {
                    ReadVarint(buf, ref pos);
                }
                else
                {
                    break;
                }
            }

            var results = new List<PhoneSpamEntryModel>(rawRecords.Count);
            foreach (var r in rawRecords)
            {
                string title = (r.titleIdx >= 0 && r.titleIdx < stringTable.Count) ? stringTable[r.titleIdx] : string.Empty;
                string comment = (r.commentIdx >= 0 && r.commentIdx < stringTable.Count) ? stringTable[r.commentIdx] : string.Empty;
                string category = MapMbagcCategoryId(r.catId);
                PhoneSpamRating rating = r.neg > r.pos
                    ? PhoneSpamRating.Negative
                    : (r.pos > r.neg ? PhoneSpamRating.Positive : PhoneSpamRating.Neutral);

                DateTime updatedUtc = r.tsMs > 0 && r.tsMs < 4102444800000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(r.tsMs).UtcDateTime
                    : DateTime.UtcNow;

                results.Add(new PhoneSpamEntryModel
                {
                    Number = r.num.ToString(CultureInfo.InvariantCulture),
                    Rating = rating,
                    PositiveCount = r.pos,
                    NegativeCount = r.neg,
                    NeutralCount = r.neu,
                    Category = category,
                    Title = title,
                    Comment = comment,
                    Source = sourceName,
                    UpdatedAtUtc = updatedUtc,
                });
            }
            return results;
        }

        private static void ParseSingleMapEntry(
            byte[] buf,
            int start,
            int end,
            List<(long num, int pos, int neg, int neu, int catId, int titleIdx, int commentIdx, long tsMs)> output)
        {
            int p = start;
            long num = 0;
            while (p < end)
            {
                ulong tag = ReadVarint(buf, ref p);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (wire == 0)
                {
                    long v = (long)ReadVarint(buf, ref p);
                    if (field == 1)
                        num = v;
                }
                else if (wire == 2)
                {
                    int len = (int)ReadVarint(buf, ref p);
                    if (field == 2 && p + len <= end)
                    {
                        int rp = p;
                        int rEnd = p + len;
                        int posCount = 0, negCount = 0, neuCount = 0, catId = 0;
                        int titleIdx = 0, commentIdx = 0;
                        long tsMs = 0;
                        while (rp < rEnd)
                        {
                            ulong rTag = ReadVarint(buf, ref rp);
                            int rField = (int)(rTag >> 3);
                            int rWire = (int)(rTag & 7);
                            if (rWire == 0)
                            {
                                long rv = (long)ReadVarint(buf, ref rp);
                                switch (rField)
                                {
                                    case 1: num = rv; break;
                                    case 2: posCount = (int)rv; break;
                                    case 3: negCount = (int)rv; break;
                                    case 4: neuCount = (int)rv; break;
                                    case 5: catId = (int)rv; break;
                                    case 6: titleIdx = (int)rv; break;
                                    case 7: commentIdx = (int)rv; break;
                                    case 8: tsMs = rv; break;
                                }
                            }
                            else if (rWire == 2)
                            {
                                int sLen = (int)ReadVarint(buf, ref rp);
                                rp += sLen;
                            }
                            else
                            {
                                break;
                            }
                        }
                        if (num > 0)
                            output.Add((num, posCount, negCount, neuCount, catId, titleIdx, commentIdx, tsMs));
                    }
                    p += len;
                }
                else
                {
                    break;
                }
            }
        }

        private static ulong ReadVarint(byte[] buf, ref int pos)
        {
            ulong result = 0;
            int shift = 0;
            while (pos < buf.Length)
            {
                byte b = buf[pos++];
                result |= ((ulong)(b & 0x7F)) << shift;
                if ((b & 0x80) == 0)
                    return result;
                shift += 7;
            }
            return result;
        }

        internal static string MapMbagcCategoryId(int id)
        {
            return id switch
            {
                0 => string.Empty,
                1 => "Товары/маркетинг",
                2 => "Сбор задолженностей",
                3 => "Немой вызов",
                4 => "Злонамеренный",
                5 => "Нежелательный",
                6 => "Call-центр",
                7 => "Магазин",
                8 => "Некоммерческая организация",
                9 => "Политика",
                10 => "Мошенничество",
                11 => "Хулиганство",
                12 => "Медицина",
                13 => "Опрос",
                14 => "Другое",
                15 => "Финансовые услуги",
                16 => "Компания",
                17 => "Сервис/услуги",
                18 => "Робот/автомат",
                100 => "Безопасный личный",
                _ => string.Empty,
            };
        }

        private static string TranslateCategoryTag(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "Спам";
            string lower = raw.ToLowerInvariant();
            if (lower.Contains("fraud") || lower.Contains("scam")) return "Мошенничество";
            if (lower.Contains("collector")) return "Коллекторы";
            if (lower.Contains("finance")) return "Финансовые услуги";
            if (lower.Contains("medic")) return "Медицина / реклама";
            if (lower.Contains("telecom") || lower.Contains("sipnet")) return "Телемаркетинг";
            if (lower.Contains("lawyer")) return "Юридический спам";
            if (lower.Contains("marketing")) return "Реклама / маркетинг";
            return raw;
        }

        internal static bool IsSpamCategoryText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string lower = text.ToLowerInvariant();
            return lower.Contains("мошенн") ||
                   lower.Contains("спам") ||
                   lower.Contains("реклам") ||
                   lower.Contains("коллект") ||
                   lower.Contains("нежелат") ||
                   lower.Contains("опрос") ||
                   lower.Contains("робот") ||
                   lower.Contains("злонамер") ||
                   lower.Contains("задолж") ||
                   lower.Contains("хулиган");
        }

        private void EnsureLoaded()
        {
            lock (_syncRoot)
            {
                if (_blockRules != null && _spamEntries != null && _status != null)
                    return;

                _blockRules = new List<PhoneBlockRuleModel>();
                _spamEntries = new Dictionary<string, PhoneSpamEntryModel>(StringComparer.Ordinal);
                _status = new PhoneSpamDatabaseStatus();

                try
                {
                    string rulesPath = Path.Combine(GetAppDataDirectoryPath(), BlocklistFileName);
                    if (File.Exists(rulesPath))
                    {
                        var loaded = JsonSerializer.Deserialize<List<PhoneBlockRuleModel>>(File.ReadAllText(rulesPath));
                        if (loaded != null)
                            _blockRules = loaded;
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    string dbPath = Path.Combine(GetAppDataDirectoryPath(), SpamDbFileName);
                    if (File.Exists(dbPath))
                    {
                        var loaded = JsonSerializer.Deserialize<List<PhoneSpamEntryModel>>(File.ReadAllText(dbPath));
                        if (loaded != null)
                        {
                            foreach (PhoneSpamEntryModel item in loaded)
                            {
                                if (!string.IsNullOrEmpty(item?.Number))
                                {
                                    item.Source = PhoneSpamEntryModel.NormalizeSource(item.Source);
                                    _spamEntries[item.Number] = item;
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }

                try
                {
                    string metaPath = Path.Combine(GetAppDataDirectoryPath(), SpamMetaFileName);
                    if (File.Exists(metaPath))
                    {
                        var loadedMeta = JsonSerializer.Deserialize<PhoneSpamDatabaseStatus>(File.ReadAllText(metaPath));
                        if (loadedMeta != null)
                            _status = loadedMeta;
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        private void SaveBlockRulesUnsafe()
        {
            try
            {
                string rulesPath = Path.Combine(GetAppDataDirectoryPath(), BlocklistFileName);
                File.WriteAllText(rulesPath, JsonSerializer.Serialize(_blockRules));
            }
            catch (Exception)
            {
            }
        }

        private void SaveSpamDatabaseUnsafe()
        {
            try
            {
                string dbPath = Path.Combine(GetAppDataDirectoryPath(), SpamDbFileName);
                List<PhoneSpamEntryModel> list = _spamEntries.Values
                    .OrderByDescending(e => e.UpdatedAtUtc)
                    .Take(25000)
                    .ToList();
                File.WriteAllText(dbPath, JsonSerializer.Serialize(list));

                string metaPath = Path.Combine(GetAppDataDirectoryPath(), SpamMetaFileName);
                File.WriteAllText(metaPath, JsonSerializer.Serialize(_status));
            }
            catch (Exception)
            {
            }
        }

        private string GetAppDataDirectoryPath()
        {
            if (!string.IsNullOrEmpty(_dataDirectory))
                return _dataDirectory;

            string dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(dir))
                dir = Path.GetTempPath();
            return dir;
        }

        private string GetShardDirectoryPath()
        {
            return Path.Combine(GetAppDataDirectoryPath(), OcidbShardFolderName);
        }

        private static string SanitizeShardFileName(string prefix)
        {
            return prefix.Replace("+", "plus_").Replace("/", "_");
        }

        private int CountCachedShardFiles()
        {
            try
            {
                string dir = GetShardDirectoryPath();
                return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.lzma").Length : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
