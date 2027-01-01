// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <inheritdoc/>
    public class AbroAiStoreService : IAbroAiStoreService
    {
        private readonly object _lock = new object();
        private readonly SecretFileStore _secretStore;
        private readonly IReadOnlyList<string> _legacyAbroRoots;
        private readonly IReadOnlyList<string> _legacyStorePaths;
        private AbroAiStoreModel _cached;

        /// <summary>
        /// Initializes a new instance of the <see cref="AbroAiStoreService"/> class using the
        /// default encrypted private storage.
        /// </summary>
        public AbroAiStoreService(IDataProtectionService dataProtectionService)
            : this(dataProtectionService, null, null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="AbroAiStoreService"/> class with explicit
        /// storage paths (primarily for unit tests).
        /// </summary>
        public AbroAiStoreService(
            IDataProtectionService dataProtectionService,
            string secretRootDirectory,
            IEnumerable<string> legacyAbroRootDirectories)
        {
            if (dataProtectionService == null)
                throw new ArgumentNullException(nameof(dataProtectionService));

            _secretStore = new SecretFileStore(
                dataProtectionService,
                secretRootDirectory ?? AnotePaths.GetPrivateSecretRootDirectory());
            _legacyAbroRoots = (legacyAbroRootDirectories ?? AnotePaths.GetLegacyAbroRootDirectories()).ToList();
            _legacyStorePaths = BuildLegacyStorePaths(_legacyAbroRoots);
            StoreFilePath = _secretStore.GetPath(AbroSecretMigration.AiStoreRelativePath);

            try
            {
                AbroSecretMigration.MigrateAbroAiStore(_secretStore, _legacyAbroRoots);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "AI store migration failed", ex);
            }
        }

        /// <inheritdoc/>
        public string StoreFilePath { get; }

        /// <inheritdoc/>
        public AbroAiStoreModel LoadOrDefault()
        {
            lock (_lock)
            {
                if (_cached != null)
                    return _cached;

                try
                {
                    if (_secretStore.TryReadText(AbroSecretMigration.AiStoreRelativePath, out string json))
                    {
                        AbroAiStoreModel parsed = AbroAiStoreFormat.Parse(json);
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
                if (TryReadLegacyStore(out AbroAiStoreModel legacy))
                {
                    _cached = legacy;
                    return _cached;
                }

                _cached = new AbroAiStoreModel();
                return _cached;
            }
        }

        /// <inheritdoc/>
        public bool TrySave(AbroAiStoreModel store)
        {
            if (store == null)
                return false;

            lock (_lock)
            {
                try
                {
                    store.TrimConversations();
                    store.Touch();
                    string json = AbroAiStoreFormat.Serialize(store);
                    if (!_secretStore.TryWriteText(AbroSecretMigration.AiStoreRelativePath, json))
                        return false;

                    _cached = store;
                    if (_legacyStorePaths.Any(File.Exists))
                        AbroSecretMigration.MigrateAbroAiStore(_secretStore, _legacyAbroRoots);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <inheritdoc/>
        public bool MergeFromRemote(AbroAiStoreModel remote)
        {
            if (remote == null)
                return false;

            lock (_lock)
            {
                AbroAiStoreModel local = LoadOrDefault();
                bool changed = false;

                foreach (AbroAiProviderModel remoteProvider in remote.Providers ?? new List<AbroAiProviderModel>())
                {
                    // One provider per API endpoint+model: skip adding when it already exists.
                    AbroAiProviderModel localProvider = local.Providers.Find(p =>
                        p.Id == remoteProvider.Id
                        || SameProviderEndpoint(p, remoteProvider));
                    if (localProvider != null)
                    {
                        if (remoteProvider.ModifiedAt > localProvider.ModifiedAt)
                        {
                            Guid keepId = localProvider.Id;
                            string localApiKey = localProvider.ApiKey;
                            remoteProvider.CloneTo(localProvider);
                            localProvider.Id = keepId;
                            // Sync uploads omit credentials; never erase the local API key.
                            if (string.IsNullOrEmpty(remoteProvider.ApiKey))
                                localProvider.ApiKey = localApiKey;
                            changed = true;
                        }
                        continue;
                    }

                    local.Providers.Add(remoteProvider);
                    changed = true;
                }

                if (DeduplicateProviders(local))
                    changed = true;

                foreach (AbroAiConversationModel remoteConversation in remote.Conversations ?? new List<AbroAiConversationModel>())
                {
                    AbroAiConversationModel localConversation = local.Conversations.Find(c => c.Id == remoteConversation.Id);
                    if (localConversation == null)
                    {
                        local.Conversations.Add(remoteConversation);
                        changed = true;
                    }
                    else if (remoteConversation.ModifiedAt > localConversation.ModifiedAt)
                    {
                        remoteConversation.CloneTo(localConversation);
                        changed = true;
                    }
                }

                // Prefer the remote default when the local one is missing or remote store is newer.
                if (remote.DefaultProviderId.HasValue
                    && (!local.DefaultProviderId.HasValue || remote.UpdatedAt > local.UpdatedAt))
                {
                    if (local.DefaultProviderId != remote.DefaultProviderId)
                    {
                        local.DefaultProviderId = remote.DefaultProviderId;
                        changed = true;
                    }
                }

                if (!changed)
                    return false;

                return TrySave(local);
            }
        }

        /// <summary>
        /// Resolves the Abro root directory (<see cref="AnotePaths.Abro"/>) for non-secret data.
        /// </summary>
        internal static string ResolveRootDirectory() => AnotePaths.Abro;

        private bool TryReadLegacyStore(out AbroAiStoreModel model)
        {
            model = null;
            foreach (string legacyPath in _legacyStorePaths)
            {
                try
                {
                    if (!File.Exists(legacyPath))
                        continue;
                    string json = File.ReadAllText(legacyPath, Encoding.UTF8);
                    AbroAiStoreModel parsed = AbroAiStoreFormat.Parse(json);
                    if (parsed != null)
                    {
                        model = parsed;
                        return true;
                    }
                }
                catch (Exception)
                {
                }
            }

            return false;
        }

        private static IReadOnlyList<string> BuildLegacyStorePaths(IReadOnlyList<string> legacyAbroRoots)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in legacyAbroRoots)
            {
                string path = Path.Combine(root, "ai", "store.json");
                if (seen.Add(path))
                    result.Add(path);
            }

            return result;
        }

        private static bool SameProviderEndpoint(AbroAiProviderModel a, AbroAiProviderModel b)
        {
            if (a == null || b == null)
                return false;
            return string.Equals(NormalizeEndpoint(a.Url), NormalizeEndpoint(b.Url), StringComparison.OrdinalIgnoreCase)
                && string.Equals((a.ModelId ?? string.Empty).Trim(), (b.ModelId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeEndpoint(string url)
        {
            return (url ?? string.Empty).Trim().TrimEnd('/');
        }

        private static bool DeduplicateProviders(AbroAiStoreModel store)
        {
            if (store?.Providers == null || store.Providers.Count < 2)
                return false;

            bool changed = false;
            var kept = new List<AbroAiProviderModel>();
            foreach (AbroAiProviderModel provider in store.Providers)
            {
                AbroAiProviderModel existing = kept.Find(p =>
                    p.Id == provider.Id || SameProviderEndpoint(p, provider));
                if (existing != null)
                {
                    changed = true;
                    if (provider.ModifiedAt > existing.ModifiedAt)
                    {
                        Guid keepId = existing.Id;
                        string existingApiKey = existing.ApiKey;
                        provider.CloneTo(existing);
                        existing.Id = keepId;
                        if (string.IsNullOrEmpty(provider.ApiKey))
                            existing.ApiKey = existingApiKey;
                    }
                    continue;
                }
                kept.Add(provider);
            }

            if (changed)
            {
                // Remap default id if the kept provider replaced a duplicate id.
                Guid? defaultId = store.DefaultProviderId;
                if (defaultId.HasValue && kept.Find(p => p.Id == defaultId.Value) == null)
                {
                    AbroAiProviderModel match = kept.Find(p =>
                        store.Providers.Exists(orig =>
                            orig.Id == defaultId.Value && SameProviderEndpoint(orig, p)));
                    store.DefaultProviderId = match?.Id ?? kept.FirstOrDefault()?.Id;
                }
                store.Providers = kept;
            }
            return changed;
        }
    }
}
