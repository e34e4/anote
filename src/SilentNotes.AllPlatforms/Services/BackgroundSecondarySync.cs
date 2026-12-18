// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Models;
using SilentNotes.Stories;
using SilentNotes.Stories.SynchronizationStory;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// Outcome of one Wi-Fi pass over Booky, the password vault, Abro tabs, and RSS.
    /// </summary>
    public sealed class SecondaryStoreSyncResult
    {
        /// <summary>Gets or sets how many stores finished without an error.</summary>
        public int Succeeded { get; set; }

        /// <summary>Gets or sets how many stores failed.</summary>
        public int Failed { get; set; }

        /// <summary>Gets or sets how many stores were not configured or were waiting for Wi-Fi.</summary>
        public int Skipped { get; set; }

        /// <summary>Gets a value indicating whether the pass ran (the setting was on and the network was unmetered).</summary>
        public bool Ran { get; set; }

        /// <summary>Gets the error lines collected during the pass.</summary>
        public System.Collections.Generic.List<string> Errors { get; } = new System.Collections.Generic.List<string>();

        /// <summary>Gets RSS articles that matched a keyword during this pass.</summary>
        public System.Collections.Generic.List<RssKeywordHit> KeywordHits { get; } = new System.Collections.Generic.List<RssKeywordHit>();
    }

    /// <summary>
    /// Syncs the stores that the notes WorkManager job used to ignore, and only while the
    /// connection is unmetered (Wi-Fi or Ethernet).
    /// </summary>
    public static class BackgroundSecondarySync
    {
        /// <summary>How often the Android periodic job asks to run. WorkManager may flex this.</summary>
        public const int IntervalHours = 6;

        /// <summary>
        /// Runs a silent notes sync when requested, then the secondary stores.
        /// Safe to call from a background worker that built its own service provider.
        /// </summary>
        public static async Task RunAsync(IServiceProvider serviceProvider, bool syncNotes)
        {
            if (serviceProvider == null)
                return;

            if (syncNotes)
            {
                try
                {
                    ISettingsService settingsService = serviceProvider.GetService<ISettingsService>();
                    IInternetStateService internet = serviceProvider.GetService<IInternetStateService>();
                    if (settingsService != null && internet != null &&
                        SynchronizationServiceBase.ShouldSynchronize(internet, settingsService))
                    {
                        StoryStepResult<SynchronizationStoryModel> result =
                            await SynchronizationServiceBase.RunSilent(
                                settingsService,
                                serviceProvider.GetService<ILanguageService>(),
                                serviceProvider.GetService<ICloudStorageClientFactory>(),
                                serviceProvider.GetService<ICryptoRandomService>(),
                                serviceProvider.GetService<IRepositoryStorageService>(),
                                serviceProvider.GetService<INoteRepositoryUpdater>(),
                                serviceProvider.GetService<IClipboardSyncService>()).ConfigureAwait(false);

                        if (result != null && !result.HasError)
                            serviceProvider.GetService<ISynchronizationState>()?.UpdateLastFinishedSynchronization();
                    }
                }
                catch (Exception ex)
                {
                    serviceProvider.GetService<ISynchronizationState>()?.SetLastError(ex.Message);
                }
            }

            await SyncSecondaryStoresAsync(serviceProvider).ConfigureAwait(false);
        }

        /// <summary>
        /// Syncs Booky, the password vault, Abro tabs, and RSS when the user opted in and the
        /// network is unmetered. Notes are not part of this pass.
        /// </summary>
        public static async Task<SecondaryStoreSyncResult> SyncSecondaryStoresAsync(IServiceProvider serviceProvider)
        {
            if (serviceProvider == null)
                return new SecondaryStoreSyncResult();

            ISettingsService settingsService = serviceProvider.GetService<ISettingsService>();
            SettingsModel settings = settingsService?.LoadSettingsOrDefault();
            bool onUnmetered = false;
            try
            {
                onUnmetered = serviceProvider.GetService<IInternetStateService>()?.IsInternetCostFree() ?? false;
            }
            catch (Exception)
            {
                onUnmetered = false;
            }

            return await SyncSecondaryStoresAsync(
                settings,
                onUnmetered,
                serviceProvider.GetService<IBookySyncService>(),
                serviceProvider.GetService<IPasswordVaultSyncService>(),
                serviceProvider.GetService<IAbroTabsSyncService>(),
                async () =>
                {
                    IRepositoryStorageService storage = serviceProvider.GetService<IRepositoryStorageService>();
                    if (storage == null ||
                        storage.LoadRepositoryOrDefault(out NoteRepositoryModel repository) != RepositoryStorageLoadResult.SuccessfullyLoaded)
                    {
                        return new RssRefreshResult();
                    }

                    return await RssBackgroundRefresh.RefreshAsync(
                        repository,
                        serviceProvider.GetService<IRssArticleCacheService>(),
                        settings?.AutomationRules,
                        RssBackgroundRefresh.DownloadFeedXmlAsync,
                        serviceProvider.GetService<IAutomationRulesEngine>(),
                        storage).ConfigureAwait(false);
                },
                serviceProvider.GetService<IRssKeywordNotifier>()).ConfigureAwait(false);
        }

        /// <summary>
        /// Syncs the secondary stores. Testable without Android or a service provider.
        /// </summary>
        public static async Task<SecondaryStoreSyncResult> SyncSecondaryStoresAsync(
            SettingsModel settings,
            bool onUnmeteredNetwork,
            IBookySyncService booky,
            IPasswordVaultSyncService passwordVault,
            IAbroTabsSyncService abroTabs,
            Func<Task<RssRefreshResult>> refreshRss,
            IRssKeywordNotifier notifier)
        {
            var result = new SecondaryStoreSyncResult();
            if (settings == null || !settings.BackgroundSyncSecondaryStores || !onUnmeteredNetwork)
            {
                result.Skipped = 4;
                return result;
            }

            result.Ran = true;
            await SyncBookyAsync(booky, result).ConfigureAwait(false);
            await SyncVaultAsync(passwordVault, result).ConfigureAwait(false);
            await SyncTabsAsync(abroTabs, result).ConfigureAwait(false);
            await SyncRssAsync(refreshRss, notifier, result).ConfigureAwait(false);
            return result;
        }

        private static async Task SyncBookyAsync(IBookySyncService booky, SecondaryStoreSyncResult result)
        {
            if (booky == null || !booky.IsConfigured)
            {
                result.Skipped++;
                return;
            }

            try
            {
                BookySyncResult sync = await booky.SyncAsync().ConfigureAwait(false);
                if (sync == BookySyncResult.Success)
                    result.Succeeded++;
                else if (sync == BookySyncResult.Failed)
                    Fail(result, "Booky: " + (booky.LastError ?? "failed"));
                else
                    result.Skipped++;
            }
            catch (Exception ex)
            {
                Fail(result, "Booky: " + ex.Message);
            }
        }

        private static async Task SyncVaultAsync(IPasswordVaultSyncService passwordVault, SecondaryStoreSyncResult result)
        {
            if (passwordVault == null || !passwordVault.IsConfigured)
            {
                result.Skipped++;
                return;
            }

            try
            {
                PasswordVaultSyncResult sync = await passwordVault.SyncAsync().ConfigureAwait(false);
                if (sync == PasswordVaultSyncResult.Success || sync == PasswordVaultSyncResult.NothingToSync)
                    result.Succeeded++;
                else if (sync == PasswordVaultSyncResult.Failed)
                    Fail(result, "Password Vault: " + (passwordVault.LastError ?? "failed"));
                else
                    result.Skipped++;
            }
            catch (Exception ex)
            {
                Fail(result, "Password Vault: " + ex.Message);
            }
        }

        private static async Task SyncTabsAsync(IAbroTabsSyncService abroTabs, SecondaryStoreSyncResult result)
        {
            if (abroTabs == null || !abroTabs.IsConfigured)
            {
                result.Skipped++;
                return;
            }

            try
            {
                AbroBrowserSyncResult sync = await abroTabs.SyncAsync().ConfigureAwait(false);
                if (sync == AbroBrowserSyncResult.Success)
                    result.Succeeded++;
                else if (sync == AbroBrowserSyncResult.Failed)
                    Fail(result, "Abro Tabs: " + (abroTabs.LastError ?? "failed"));
                else
                    result.Skipped++;
            }
            catch (Exception ex)
            {
                Fail(result, "Abro Tabs: " + ex.Message);
            }
        }

        private static async Task SyncRssAsync(
            Func<Task<RssRefreshResult>> refreshRss,
            IRssKeywordNotifier notifier,
            SecondaryStoreSyncResult result)
        {
            if (refreshRss == null)
            {
                result.Skipped++;
                return;
            }

            try
            {
                RssRefreshResult rss = await refreshRss().ConfigureAwait(false) ?? new RssRefreshResult();
                if (rss.FeedsFailed > 0 && rss.FeedsFetched == 0 && rss.ArticlesMerged == 0)
                    Fail(result, "RSS: " + rss.FeedsFailed.ToString(System.Globalization.CultureInfo.InvariantCulture) + " feed(s) failed");
                else
                    result.Succeeded++;

                if (rss.KeywordHits.Count > 0)
                {
                    result.KeywordHits.AddRange(rss.KeywordHits);
                    try
                    {
                        notifier?.Notify(rss.KeywordHits);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                Fail(result, "RSS: " + ex.Message);
            }
        }

        private static void Fail(SecondaryStoreSyncResult result, string error)
        {
            result.Failed++;
            if (!string.IsNullOrWhiteSpace(error))
                result.Errors.Add(error);
        }
    }
}
