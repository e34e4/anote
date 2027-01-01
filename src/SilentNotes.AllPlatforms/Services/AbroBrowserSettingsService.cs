// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <inheritdoc/>
    public class AbroBrowserSettingsService : IAbroBrowserSettingsService
    {
        private readonly object _lock = new object();
        private readonly HttpClient _httpClient;
        private readonly SecretFileStore _secretStore;
        private readonly IReadOnlyList<string> _legacyAbroRoots;
        private readonly IReadOnlyList<string> _legacySettingsPaths;
        private AbroBrowserSettingsModel _cached;

        /// <summary>
        /// Initializes a new instance of the <see cref="AbroBrowserSettingsService"/> class.
        /// </summary>
        public AbroBrowserSettingsService(IDataProtectionService dataProtectionService)
            : this(dataProtectionService, null, null, null)
        {
        }

        /// <summary>
        /// Initializes a new instance with an optional shared <see cref="HttpClient"/>.
        /// </summary>
        public AbroBrowserSettingsService(IDataProtectionService dataProtectionService, HttpClient httpClient)
            : this(dataProtectionService, httpClient, null, null)
        {
        }

        /// <summary>
        /// Initializes a new instance with explicit storage paths (primarily for unit tests).
        /// </summary>
        public AbroBrowserSettingsService(
            IDataProtectionService dataProtectionService,
            string secretRootDirectory,
            IEnumerable<string> legacyAbroRootDirectories)
            : this(dataProtectionService, null, secretRootDirectory, legacyAbroRootDirectories)
        {
        }

        /// <summary>
        /// Initializes a new instance with optional storage overrides (primarily for unit tests).
        /// </summary>
        public AbroBrowserSettingsService(
            IDataProtectionService dataProtectionService,
            HttpClient httpClient,
            string secretRootDirectory,
            IEnumerable<string> legacyAbroRootDirectories)
        {
            if (dataProtectionService == null)
                throw new ArgumentNullException(nameof(dataProtectionService));

            _httpClient = httpClient ?? CreateDefaultHttpClient();
            _secretStore = new SecretFileStore(
                dataProtectionService,
                secretRootDirectory ?? AnotePaths.GetPrivateSecretRootDirectory());
            _legacyAbroRoots = (legacyAbroRootDirectories ?? AnotePaths.GetLegacyAbroRootDirectories()).ToList();
            _legacySettingsPaths = BuildLegacySettingsPaths(_legacyAbroRoots);
            StoreFilePath = _secretStore.GetPath(AbroSecretMigration.BrowserSettingsRelativePath);
            FontsDirectory = Path.Combine(AbroAiStoreService.ResolveRootDirectory(), "fonts");

            try
            {
                AbroSecretMigration.MigrateAbroBrowserSettings(_secretStore, _legacyAbroRoots);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Browser settings migration failed", ex);
            }
        }

        /// <inheritdoc/>
        public string StoreFilePath { get; }

        /// <inheritdoc/>
        public string FontsDirectory { get; }

        /// <inheritdoc/>
        public bool SearchSuggestionsEnabled => LoadOrDefault().SearchSuggestionsEnabled;

        /// <inheritdoc/>
        public bool UseCustomFont
        {
            get
            {
                AbroBrowserSettingsModel settings = LoadOrDefault();
                return settings.UseCustomFont && !string.IsNullOrWhiteSpace(settings.CustomFontFileName)
                    && File.Exists(GetCustomFontPath());
            }
        }

        /// <inheritdoc/>
        public AbroBrowserSettingsModel LoadOrDefault()
        {
            lock (_lock)
            {
                if (_cached != null)
                    return _cached;

                try
                {
                    if (_secretStore.TryReadText(AbroSecretMigration.BrowserSettingsRelativePath, out string json))
                    {
                        AbroBrowserSettingsModel parsed = AbroBrowserSettingsFormat.Parse(json);
                        if (parsed != null)
                        {
                            _cached = parsed;
                            return _cached;
                        }
                    }
                }
                catch (Exception)
                {
                }

                // If migration could not complete (for example the keystore was temporarily
                // unavailable), keep the feature usable by reading the legacy file read-only.
                if (TryReadLegacySettings(out AbroBrowserSettingsModel legacy))
                {
                    _cached = legacy;
                    return _cached;
                }

                _cached = new AbroBrowserSettingsModel();
                _cached.EnsureDefaultEngines();
                return _cached;
            }
        }

        /// <inheritdoc/>
        public bool TrySave(AbroBrowserSettingsModel settings)
        {
            if (settings == null)
                return false;

            lock (_lock)
            {
                try
                {
                    settings.EnsureDefaultEngines();
                    settings.Touch();
                    string json = AbroBrowserSettingsFormat.Serialize(settings);
                    if (!_secretStore.TryWriteText(AbroSecretMigration.BrowserSettingsRelativePath, json))
                        return false;

                    _cached = settings;
                    if (_legacySettingsPaths.Any(File.Exists))
                        AbroSecretMigration.MigrateAbroBrowserSettings(_secretStore, _legacyAbroRoots);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private bool TryReadLegacySettings(out AbroBrowserSettingsModel settings)
        {
            settings = null;
            foreach (string legacyPath in _legacySettingsPaths)
            {
                try
                {
                    if (!File.Exists(legacyPath))
                        continue;
                    string json = File.ReadAllText(legacyPath, Encoding.UTF8);
                    AbroBrowserSettingsModel parsed = AbroBrowserSettingsFormat.Parse(json);
                    if (parsed != null)
                    {
                        parsed.EnsureDefaultEngines();
                        settings = parsed;
                        return true;
                    }
                }
                catch (Exception)
                {
                }
            }

            return false;
        }

        private static IReadOnlyList<string> BuildLegacySettingsPaths(IReadOnlyList<string> legacyAbroRoots)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in legacyAbroRoots)
            {
                string path = Path.Combine(root, "browser-settings.json");
                if (seen.Add(path))
                    result.Add(path);
            }

            return result;
        }

        /// <inheritdoc/>
        public string BuildSearchUrl(string query)
        {
            AbroSearchEngineModel engine = LoadOrDefault().GetDefaultEngine();
            string template = engine?.SearchUrl;
            if (string.IsNullOrWhiteSpace(template))
                template = "https://duckduckgo.com/?q={query}";
            return template.Replace("{query}", Uri.EscapeDataString(query ?? string.Empty), StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<string>> GetSuggestionsAsync(string query, CancellationToken cancellationToken = default)
        {
            query = query?.Trim() ?? string.Empty;
            if (query.Length < 2)
                return Array.Empty<string>();

            AbroBrowserSettingsModel settings = LoadOrDefault();
            if (!settings.SearchSuggestionsEnabled)
                return Array.Empty<string>();

            AbroSearchEngineModel engine = settings.GetDefaultEngine();
            if (engine == null || string.IsNullOrWhiteSpace(engine.SuggestUrl))
                return Array.Empty<string>();

            string url = engine.SuggestUrl.Replace("{query}", Uri.EscapeDataString(query), StringComparison.OrdinalIgnoreCase);
            try
            {
                using (HttpResponseMessage response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    return ParseSuggestions(body, max: 8);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        /// <inheritdoc/>
        public bool ShouldApplyBlackMode(string pageUrl)
        {
            return LoadOrDefault().ShouldApplyBlackMode(pageUrl);
        }

        /// <inheritdoc/>
        public bool ShouldApplyBlockImages(string pageUrl)
        {
            return LoadOrDefault().ShouldApplyBlockImages(pageUrl);
        }

        /// <inheritdoc/>
        public string GetCustomFontPath()
        {
            AbroBrowserSettingsModel settings = LoadOrDefault();
            if (string.IsNullOrWhiteSpace(settings.CustomFontFileName))
                return null;
            return Path.Combine(FontsDirectory, settings.CustomFontFileName);
        }

        /// <inheritdoc/>
        public bool TryInstallCustomFont(byte[] fontBytes, string originalFileName)
        {
            if (fontBytes == null || fontBytes.Length < 16)
                return false;

            string safeName = SanitizeFontFileName(originalFileName);
            try
            {
                Directory.CreateDirectory(FontsDirectory);
                string path = Path.Combine(FontsDirectory, safeName);
                string temp = path + ".tmp";
                File.WriteAllBytes(temp, fontBytes);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(temp, path);

                // Remove other previously installed fonts to avoid clutter.
                foreach (string existing in Directory.GetFiles(FontsDirectory))
                {
                    if (!string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(existing); }
                        catch (Exception) { }
                    }
                }

                AbroBrowserSettingsModel settings = LoadOrDefault();
                settings.UseCustomFont = true;
                settings.CustomFontFileName = safeName;
                return TrySave(settings);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <inheritdoc/>
        public bool ClearCustomFont()
        {
            AbroBrowserSettingsModel settings = LoadOrDefault();
            try
            {
                if (Directory.Exists(FontsDirectory))
                {
                    foreach (string existing in Directory.GetFiles(FontsDirectory))
                    {
                        try { File.Delete(existing); }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception)
            {
            }

            settings.UseCustomFont = false;
            settings.CustomFontFileName = string.Empty;
            return TrySave(settings);
        }

        /// <summary>Parses OpenSearch / DuckDuckGo suggestion JSON payloads.</summary>
        public static IReadOnlyList<string> ParseSuggestions(string body, int max)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(body))
                return results;

            try
            {
                using (JsonDocument doc = JsonDocument.Parse(body))
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Array)
                    {
                        // OpenSearch / Google / Bing: ["query", ["s1","s2",...], ...]
                        if (root.GetArrayLength() >= 2 && root[1].ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in root[1].EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                    AddSuggestion(results, item.GetString(), max);
                                if (results.Count >= max)
                                    break;
                            }

                            return results;
                        }

                        // DuckDuckGo: [{"phrase":"..."}, ...]
                        foreach (JsonElement item in root.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("phrase", out JsonElement phrase)
                                && phrase.ValueKind == JsonValueKind.String)
                            {
                                AddSuggestion(results, phrase.GetString(), max);
                            }
                            else if (item.ValueKind == JsonValueKind.String)
                            {
                                AddSuggestion(results, item.GetString(), max);
                            }

                            if (results.Count >= max)
                                break;
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            return results;
        }

        private static void AddSuggestion(List<string> results, string value, int max)
        {
            if (results.Count >= max || string.IsNullOrWhiteSpace(value))
                return;
            value = value.Trim();
            if (results.Exists(r => string.Equals(r, value, StringComparison.OrdinalIgnoreCase)))
                return;
            results.Add(value);
        }

        private static string SanitizeFontFileName(string originalFileName)
        {
            string name = Path.GetFileName(originalFileName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name))
                name = "custom.ttf";
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            string ext = Path.GetExtension(name);
            if (!string.Equals(ext, ".ttf", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".otf", StringComparison.OrdinalIgnoreCase))
            {
                name = Path.GetFileNameWithoutExtension(name) + ".ttf";
            }

            if (name.Length > 80)
                name = name.Substring(0, 76) + Path.GetExtension(name);
            return name;
        }

        private static HttpClient CreateDefaultHttpClient()
        {
            var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("aNote-Abro/1.0");
            return client;
        }
    }
}
