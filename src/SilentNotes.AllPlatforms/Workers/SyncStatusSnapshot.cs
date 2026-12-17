// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SilentNotes.Models;
using SilentNotes.Services;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Snapshot of a single sync target's state for the unified Sync Status dashboard.
    /// </summary>
    public sealed class SyncTargetStatus
    {
        /// <summary>Gets or sets the stable target key (notes, booky, clipboard, password_vault, abro_tabs, lan_bridge).</summary>
        public string Key { get; set; }

        /// <summary>Gets or sets the display name of the sync target.</summary>
        public string Name { get; set; }

        /// <summary>Gets or sets a short subtitle describing the remote file or transport.</summary>
        public string Detail { get; set; }

        /// <summary>Gets or sets whether this target is currently enabled and configured.</summary>
        public bool IsConfigured { get; set; }

        /// <summary>Gets or sets whether this target is currently active/running (e.g. LAN Bridge).</summary>
        public bool IsActive { get; set; }

        /// <summary>Gets or sets the UTC timestamp of the last successful sync, or null.</summary>
        public DateTime? LastSyncUtc { get; set; }

        /// <summary>Gets or sets the last error message, or null when healthy.</summary>
        public string LastError { get; set; }

        /// <summary>Gets a value indicating whether the target has a recorded error.</summary>
        public bool HasError => !string.IsNullOrWhiteSpace(LastError);
    }

    /// <summary>
    /// Outcome summary of a one-tap Sync All run.
    /// </summary>
    public sealed class SyncAllResult
    {
        public int Succeeded { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Aggregates sync health across Notes, Booky, Clipboard, Password Vault, Abro Tabs, and LAN Bridge,
    /// and coordinates one-tap Sync All.
    /// </summary>
    public static class SyncStatusAggregator
    {
        public static List<SyncTargetStatus> Collect(
            SettingsModel settings,
            ISynchronizationState syncState,
            IBookySyncService bookySync,
            IClipboardWebdavSyncService clipboardSync,
            IPasswordVaultSyncService passwordVaultSync,
            IAbroTabsSyncService abroTabsSync,
            ILanBridgeService lanBridge)
        {
            var items = new List<SyncTargetStatus>();

            bool notesConfigured = settings?.Credentials != null;
            items.Add(new SyncTargetStatus
            {
                Key = "notes",
                Name = "Notes",
                Detail = notesConfigured ? (settings.Credentials.CloudStorageId ?? "Cloud") : "Not configured",
                IsConfigured = notesConfigured,
                IsActive = syncState?.IsSynchronizationRunning ?? false,
                LastSyncUtc = syncState?.LastFinishedSynchronization,
                LastError = syncState?.LastError,
            });

            items.Add(new SyncTargetStatus
            {
                Key = "booky",
                Name = "Booky",
                Detail = string.IsNullOrWhiteSpace(settings?.BookySyncRemotePath) ? "bookmarks.json" : settings.BookySyncRemotePath,
                IsConfigured = bookySync?.IsConfigured ?? false,
                LastSyncUtc = bookySync?.LastSyncUtc,
                LastError = bookySync?.LastError,
            });

            items.Add(new SyncTargetStatus
            {
                Key = "clipboard",
                Name = "Clipboard",
                Detail = IClipboardWebdavSyncService.RemoteFolderName + "/" + IClipboardWebdavSyncService.RemoteFileName,
                IsConfigured = clipboardSync?.IsConfigured ?? false,
                LastSyncUtc = clipboardSync?.LastSyncUtc,
                LastError = clipboardSync?.LastError,
            });

            items.Add(new SyncTargetStatus
            {
                Key = "password_vault",
                Name = "Password Vault",
                Detail = string.IsNullOrWhiteSpace(settings?.PasswordVaultSyncRemotePath)
                    ? PasswordVaultService.VaultFileName
                    : settings.PasswordVaultSyncRemotePath,
                IsConfigured = passwordVaultSync?.IsConfigured ?? false,
                LastSyncUtc = passwordVaultSync?.LastSyncUtc,
                LastError = passwordVaultSync?.LastError,
            });

            items.Add(new SyncTargetStatus
            {
                Key = "abro_tabs",
                Name = "Abro Tabs",
                Detail = string.IsNullOrWhiteSpace(settings?.AbroTabsSyncRemotePath)
                    ? "abro/tabs.json"
                    : settings.AbroTabsSyncRemotePath,
                IsConfigured = abroTabsSync?.IsConfigured ?? false,
                LastSyncUtc = abroTabsSync?.LastSyncUtc,
                LastError = abroTabsSync?.LastError,
            });

            if (lanBridge != null)
            {
                IReadOnlyList<string> urls = lanBridge.IsRunning ? lanBridge.GetLanUrls() : Array.Empty<string>();
                string detail = lanBridge.IsRunning
                    ? (urls != null && urls.Count > 0 ? urls[0] : "Running")
                    : "Stopped";
                items.Add(new SyncTargetStatus
                {
                    Key = "lan_bridge",
                    Name = "LAN Bridge",
                    Detail = detail,
                    IsConfigured = lanBridge.IsRunning,
                    IsActive = lanBridge.IsRunning,
                    LastSyncUtc = null,
                    LastError = lanBridge.LastError,
                });
            }

            return items;
        }

        /// <summary>
        /// Runs synchronization for every configured target (Notes, Booky, Clipboard, Password Vault, Abro Tabs).
        /// </summary>
        public static async Task<SyncAllResult> SyncAllAsync(
            SettingsModel settings,
            Func<Task> runNotesSyncAsync,
            ISynchronizationState syncState,
            IBookySyncService bookySync,
            IClipboardWebdavSyncService clipboardSync,
            IPasswordVaultSyncService passwordVaultSync,
            IAbroTabsSyncService abroTabsSync)
        {
            var summary = new SyncAllResult();

            if (settings?.Credentials != null && runNotesSyncAsync != null)
            {
                try
                {
                    await runNotesSyncAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(syncState?.LastError))
                        summary.Succeeded++;
                    else
                    {
                        summary.Failed++;
                        summary.Errors.Add("Notes: " + syncState.LastError);
                    }
                }
                catch (Exception ex)
                {
                    syncState?.SetLastError(ex.Message);
                    summary.Failed++;
                    summary.Errors.Add("Notes: " + ex.Message);
                }
            }
            else
            {
                summary.Skipped++;
            }

            if (bookySync != null && bookySync.IsConfigured)
            {
                BookySyncResult r = await bookySync.SyncAsync().ConfigureAwait(false);
                if (r == BookySyncResult.Success)
                    summary.Succeeded++;
                else if (r == BookySyncResult.Failed)
                {
                    summary.Failed++;
                    summary.Errors.Add("Booky: " + (bookySync.LastError ?? "failed"));
                }
                else
                    summary.Skipped++;
            }
            else
            {
                summary.Skipped++;
            }

            if (clipboardSync != null && clipboardSync.IsConfigured)
            {
                bool ok = await clipboardSync.SyncNowAsync().ConfigureAwait(false);
                if (ok)
                    summary.Succeeded++;
                else
                {
                    summary.Failed++;
                    summary.Errors.Add("Clipboard: " + (clipboardSync.LastError ?? "failed"));
                }
            }
            else
            {
                summary.Skipped++;
            }

            if (passwordVaultSync != null && passwordVaultSync.IsConfigured)
            {
                PasswordVaultSyncResult r = await passwordVaultSync.SyncAsync().ConfigureAwait(false);
                if (r == PasswordVaultSyncResult.Success || r == PasswordVaultSyncResult.NothingToSync)
                    summary.Succeeded++;
                else if (r == PasswordVaultSyncResult.Failed)
                {
                    summary.Failed++;
                    summary.Errors.Add("Password Vault: " + (passwordVaultSync.LastError ?? "failed"));
                }
                else
                    summary.Skipped++;
            }
            else
            {
                summary.Skipped++;
            }

            if (abroTabsSync != null && abroTabsSync.IsConfigured)
            {
                AbroBrowserSyncResult r = await abroTabsSync.SyncAsync().ConfigureAwait(false);
                if (r == AbroBrowserSyncResult.Success)
                    summary.Succeeded++;
                else if (r == AbroBrowserSyncResult.Failed)
                {
                    summary.Failed++;
                    summary.Errors.Add("Abro Tabs: " + (abroTabsSync.LastError ?? "failed"));
                }
                else
                    summary.Skipped++;
            }
            else
            {
                summary.Skipped++;
            }

            return summary;
        }
    }
}
