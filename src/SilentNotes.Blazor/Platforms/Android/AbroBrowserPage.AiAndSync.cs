// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Views;
using Android.Webkit;
using Java.Interop;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Storage;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using AUri = Android.Net.Uri;
using AView = Android.Views.View;
using AWebView = Android.Webkit.WebView;
using MauiApplication = Microsoft.Maui.Controls.Application;
using MauiWebView = Microsoft.Maui.Controls.WebView;


namespace SilentNotes.Platforms
{
    internal sealed partial class AbroBrowserPage
    {
        // ----- AI -----

        private async Task ShowAiMenuAsync()
        {
            const string newChat = "New chat";
            const string withSelection = "Chat with selection";
            const string previousChats = "AI History";

            string choice = await DisplayActionSheetAsync(
                "AI",
                "Cancel",
                null,
                newChat,
                withSelection,
                previousChats).ConfigureAwait(true);
            if (string.IsNullOrEmpty(choice) || choice == "Cancel")
                return;

            if (choice == newChat)
            {
                await OpenAiChatAsync(null, null).ConfigureAwait(true);
                return;
            }

            if (choice == withSelection)
            {
                await OpenAiWithSelectionAsync(_current?.Native).ConfigureAwait(true);
                return;
            }

            if (choice == previousChats)
                await OpenAiConversationsAsync().ConfigureAwait(true);
        }

        private async Task OpenAiConversationsAsync()
        {
            try
            {
                var page = new AbroAiConversationsPage();
                await Navigation.PushModalAsync(page, false).ConfigureAwait(true);
            }
            catch (Exception)
            {
                ShowToast("Could not open previous chats");
            }
        }

        private async Task OpenAiChatAsync(Guid? conversationId, string initialText)
        {
            try
            {
                var page = new AbroAiChatPage(conversationId, initialText);
                await Navigation.PushModalAsync(page, false).ConfigureAwait(true);
            }
            catch (Exception)
            {
                ShowToast("Could not open AI chat");
            }
        }

        private async Task OpenAiWithSelectionAsync(AWebView webView)
        {
            string selected = await GetSelectedTextAsync(webView).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(selected))
            {
                ShowToast("No text selected");
                return;
            }

            await OpenAiChatAsync(null, selected.Trim()).ConfigureAwait(true);
        }

        private static Task<string> GetSelectedTextAsync(AWebView webView)
        {
            var tcs = new TaskCompletionSource<string>();
            if (webView == null)
            {
                tcs.TrySetResult(string.Empty);
                return tcs.Task;
            }

            try
            {
                webView.EvaluateJavascript(
                    "(function(){try{return window.getSelection().toString();}catch(e){return '';}})()",
                    new AbroJsResultCallback(value =>
                    {
                        string text = value ?? string.Empty;
                        if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"')
                        {
                            try
                            {
                                text = JsonSerializer.Deserialize<string>(text) ?? string.Empty;
                            }
                            catch
                            {
                                text = text.Substring(1, text.Length - 2);
                            }
                        }

                        tcs.TrySetResult(text);
                    }));
            }
            catch
            {
                tcs.TrySetResult(string.Empty);
            }

            return tcs.Task;
        }

        private async Task ShowSettingsMenuAsync()
        {
            const string providers = "AI providers (aNote Settings)";
            const string sync = "AI sync";
            const string adBlocking = "Ad blocking";
            const string search = "Search";
            const string font = "Font";
            const string blackMode = "Black mode";
            string choice = await DisplayActionSheetAsync(
                "Settings",
                "Cancel",
                null,
                providers,
                sync,
                adBlocking,
                search,
                font,
                blackMode).ConfigureAwait(true);
            switch (choice)
            {
                case providers:
                    await ShowAiProvidersManagedInAnoteAsync().ConfigureAwait(true);
                    break;
                case sync:
                    await ShowAiSyncMenuAsync().ConfigureAwait(true);
                    break;
                case adBlocking:
                    await OpenSettingsPageAsync(() => new AbroAdBlockPage(), "Ad blocking").ConfigureAwait(true);
                    break;
                case search:
                    await OpenSettingsPageAsync(() => new AbroSearchSettingsPage(), "Search").ConfigureAwait(true);
                    break;
                case font:
                    await OpenSettingsPageAsync(() => new AbroFontSettingsPage(), "Font").ConfigureAwait(true);
                    break;
                case blackMode:
                    await OpenSettingsPageAsync(() => new AbroBlackModeSettingsPage(), "Black mode").ConfigureAwait(true);
                    break;
            }
        }

        private async Task OpenSettingsPageAsync(Func<Microsoft.Maui.Controls.Page> createPage, string label)
        {
            try
            {
                await Navigation.PushModalAsync(createPage(), false).ConfigureAwait(true);
            }
            catch (Exception)
            {
                ShowToast("Could not open " + label);
            }
        }

        private async Task ShowAiProvidersManagedInAnoteAsync()
        {
            await DisplayAlertAsync(
                "AI providers",
                "OpenAI-compatible providers are managed in aNote → Settings → Browser → AI providers. Abro still uses the same local store.",
                "OK").ConfigureAwait(true);
        }

        private async Task ShowAiSyncMenuAsync()
        {
            ISettingsService settingsService = TryGetSettingsService();
            if (settingsService == null)
            {
                ShowToast("Settings unavailable");
                return;
            }

            SettingsModel settings = settingsService.LoadSettingsOrDefault();
            string enableLabel = settings.AbroAiSyncEnabled ? "Disable sync" : "Enable sync";
            const string pathLabel = "Remote path";
            const string syncNow = "Sync now";
            const string overwrite = "Overwrite remote";

            string choice = await DisplayActionSheetAsync(
                "AI sync",
                "Back",
                null,
                enableLabel,
                pathLabel,
                syncNow,
                overwrite).ConfigureAwait(true);

            switch (choice)
            {
                case var _ when choice == enableLabel:
                    settings.AbroAiSyncEnabled = !settings.AbroAiSyncEnabled;
                    if (string.IsNullOrWhiteSpace(settings.AbroAiSyncRemotePath))
                        settings.AbroAiSyncRemotePath = "ai.json";
                    settingsService.TrySaveSettingsToLocalDevice(settings);
                    ShowToast(settings.AbroAiSyncEnabled
                        ? "AI sync enabled (uses Booky WebDAV)"
                        : "AI sync disabled");
                    break;
                case pathLabel:
                    {
                        string path = await DisplayPromptAsync(
                            "Remote path",
                            "Relative to Booky WebDAV URL",
                            "Save",
                            "Cancel",
                            "abro/ai.json",
                            -1,
                            Keyboard.Text,
                            settings.AbroAiSyncRemotePath ?? "ai.json").ConfigureAwait(true);
                        if (path == null)
                            return;
                        settings.AbroAiSyncRemotePath = path.Trim().TrimStart('/');
                        settingsService.TrySaveSettingsToLocalDevice(settings);
                        ShowToast("Remote path saved");
                        break;
                    }
                case syncNow:
                    await RunAiSyncAsync(overwrite: false).ConfigureAwait(true);
                    break;
                case overwrite:
                    await RunAiSyncAsync(overwrite: true).ConfigureAwait(true);
                    break;
            }
        }

        private async Task RunAiSyncAsync(bool overwrite)
        {
            IAbroAiSyncService syncService = TryGetAiSyncService();
            if (syncService == null)
            {
                ShowToast("AI sync unavailable");
                return;
            }

            if (!syncService.IsConfigured)
            {
                ShowToast("Enable AI sync and configure Booky WebDAV first");
                return;
            }

            ShowToast("Syncing…");
            AbroAiSyncResult result = overwrite
                ? await syncService.OverwriteRemoteAsync().ConfigureAwait(true)
                : await syncService.SyncAsync().ConfigureAwait(true);
            switch (result)
            {
                case AbroAiSyncResult.Success:
                    ShowToast("AI sync done");
                    break;
                case AbroAiSyncResult.Disabled:
                    ShowToast("AI sync disabled");
                    break;
                case AbroAiSyncResult.NotConfigured:
                    ShowToast("Booky WebDAV URL missing");
                    break;
                default:
                    ShowToast(string.IsNullOrEmpty(syncService.LastError) ? "AI sync failed" : syncService.LastError);
                    break;
            }
        }

        private void ScheduleAiSync()
        {
            IAbroAiSyncService syncService = TryGetAiSyncService();
            if (syncService?.IsConfigured == true)
                _ = syncService.SyncAsync();
        }

        private async Task ShowSyncMenuAsync()
        {
            ISettingsService settingsService = TryGetSettingsService();
            if (settingsService == null)
            {
                ShowToast("Settings unavailable");
                return;
            }

            SettingsModel settings = settingsService.LoadSettingsOrDefault();
            string bookmarksToggle = settings.AbroBookmarksSyncEnabled ? "Disable bookmarks sync" : "Enable bookmarks sync";
            string historyToggle = settings.AbroHistorySyncEnabled ? "Disable history sync" : "Enable history sync";
            string tabsToggle = settings.AbroTabsSyncEnabled ? "Disable tab sync" : "Enable tab sync";
            string aiToggle = settings.AbroAiSyncEnabled ? "Disable AI sync" : "Enable AI sync";
            const string syncNow = "Sync now";
            const string overwrite = "Overwrite remote";
            const string bookmarksPath = "Bookmarks path";
            const string historyPath = "History path";
            const string tabsPath = "Tabs path";
            const string aiPath = "AI path";

            string choice = await DisplayActionSheetAsync(
                "Sync",
                "Back",
                null,
                syncNow,
                overwrite,
                bookmarksToggle,
                historyToggle,
                tabsToggle,
                aiToggle,
                bookmarksPath,
                historyPath,
                tabsPath,
                aiPath).ConfigureAwait(true);

            switch (choice)
            {
                case syncNow:
                    await RunBrowserSyncAsync(overwrite: false).ConfigureAwait(true);
                    break;
                case overwrite:
                    await RunBrowserSyncAsync(overwrite: true).ConfigureAwait(true);
                    break;
                case var _ when choice == bookmarksToggle:
                    settings.AbroBookmarksSyncEnabled = !settings.AbroBookmarksSyncEnabled;
                    if (string.IsNullOrWhiteSpace(settings.AbroBookmarksSyncRemotePath))
                        settings.AbroBookmarksSyncRemotePath = "abro/bookmarks.json";
                    settingsService.TrySaveSettingsToLocalDevice(settings);
                    ShowToast(settings.AbroBookmarksSyncEnabled
                        ? "Bookmarks sync enabled (Booky WebDAV)"
                        : "Bookmarks sync disabled");
                    break;
                case var _ when choice == historyToggle:
                    settings.AbroHistorySyncEnabled = !settings.AbroHistorySyncEnabled;
                    if (string.IsNullOrWhiteSpace(settings.AbroHistorySyncRemotePath))
                        settings.AbroHistorySyncRemotePath = "abro/history.json";
                    settingsService.TrySaveSettingsToLocalDevice(settings);
                    ShowToast(settings.AbroHistorySyncEnabled
                        ? "History sync enabled (Booky WebDAV)"
                        : "History sync disabled");
                    break;
                case var _ when choice == tabsToggle:
                    settings.AbroTabsSyncEnabled = !settings.AbroTabsSyncEnabled;
                    if (string.IsNullOrWhiteSpace(settings.AbroTabsSyncRemotePath))
                        settings.AbroTabsSyncRemotePath = "abro/tabs.json";
                    settingsService.TrySaveSettingsToLocalDevice(settings);
                    ShowToast(settings.AbroTabsSyncEnabled
                        ? "Tab sync enabled (Booky WebDAV)"
                        : "Tab sync disabled");
                    break;
                case var _ when choice == aiToggle:
                    settings.AbroAiSyncEnabled = !settings.AbroAiSyncEnabled;
                    if (string.IsNullOrWhiteSpace(settings.AbroAiSyncRemotePath))
                        settings.AbroAiSyncRemotePath = "ai.json";
                    settingsService.TrySaveSettingsToLocalDevice(settings);
                    ShowToast(settings.AbroAiSyncEnabled
                        ? "AI sync enabled (Booky WebDAV)"
                        : "AI sync disabled");
                    break;
                case bookmarksPath:
                    {
                        string path = await DisplayPromptAsync(
                            "Bookmarks path",
                            "Relative to Booky WebDAV URL",
                            "Save",
                            "Cancel",
                            "abro/bookmarks.json",
                            -1,
                            Keyboard.Text,
                            settings.AbroBookmarksSyncRemotePath ?? "abro/bookmarks.json").ConfigureAwait(true);
                        if (path == null)
                            return;
                        settings.AbroBookmarksSyncRemotePath = path.Trim().TrimStart('/');
                        settingsService.TrySaveSettingsToLocalDevice(settings);
                        ShowToast("Bookmarks path saved");
                        break;
                    }
                case historyPath:
                    {
                        string path = await DisplayPromptAsync(
                            "History path",
                            "Relative to Booky WebDAV URL",
                            "Save",
                            "Cancel",
                            "abro/history.json",
                            -1,
                            Keyboard.Text,
                            settings.AbroHistorySyncRemotePath ?? "abro/history.json").ConfigureAwait(true);
                        if (path == null)
                            return;
                        settings.AbroHistorySyncRemotePath = path.Trim().TrimStart('/');
                        settingsService.TrySaveSettingsToLocalDevice(settings);
                        ShowToast("History path saved");
                        break;
                    }
                case tabsPath:
                    {
                        string path = await DisplayPromptAsync(
                            "Tabs path",
                            "Relative to Booky WebDAV URL",
                            "Save",
                            "Cancel",
                            "abro/tabs.json",
                            -1,
                            Keyboard.Text,
                            settings.AbroTabsSyncRemotePath ?? "abro/tabs.json").ConfigureAwait(true);
                        if (path == null)
                            return;
                        settings.AbroTabsSyncRemotePath = path.Trim().TrimStart('/');
                        settingsService.TrySaveSettingsToLocalDevice(settings);
                        ShowToast("Tabs path saved");
                        break;
                    }
                case aiPath:
                    {
                        string path = await DisplayPromptAsync(
                            "AI path",
                            "Relative to Booky WebDAV URL",
                            "Save",
                            "Cancel",
                            "abro/ai.json",
                            -1,
                            Keyboard.Text,
                            settings.AbroAiSyncRemotePath ?? "ai.json").ConfigureAwait(true);
                        if (path == null)
                            return;
                        settings.AbroAiSyncRemotePath = path.Trim().TrimStart('/');
                        settingsService.TrySaveSettingsToLocalDevice(settings);
                        ShowToast("AI path saved");
                        break;
                    }
            }
        }

        private async Task RunBrowserSyncAsync(bool overwrite)
        {
            bool anyConfigured = false;
            var parts = new List<string>();

            IAbroBookmarkSyncService bookmarkSync = TryGetBookmarkSyncService();
            if (bookmarkSync?.IsConfigured == true)
            {
                anyConfigured = true;
                AbroBrowserSyncResult result = overwrite
                    ? await bookmarkSync.OverwriteRemoteAsync().ConfigureAwait(true)
                    : await bookmarkSync.SyncAsync().ConfigureAwait(true);
                parts.Add(result == AbroBrowserSyncResult.Success
                    ? "bookmarks ok"
                    : "bookmarks: " + (string.IsNullOrEmpty(bookmarkSync.LastError) ? result.ToString() : bookmarkSync.LastError));
            }

            IAbroHistorySyncService historySync = TryGetHistorySyncService();
            if (historySync?.IsConfigured == true)
            {
                anyConfigured = true;
                AbroBrowserSyncResult result = overwrite
                    ? await historySync.OverwriteRemoteAsync().ConfigureAwait(true)
                    : await historySync.SyncAsync().ConfigureAwait(true);
                parts.Add(result == AbroBrowserSyncResult.Success
                    ? "history ok"
                    : "history: " + (string.IsNullOrEmpty(historySync.LastError) ? result.ToString() : historySync.LastError));
            }

            IAbroAiSyncService aiSync = TryGetAiSyncService();
            if (aiSync?.IsConfigured == true)
            {
                anyConfigured = true;
                AbroAiSyncResult result = overwrite
                    ? await aiSync.OverwriteRemoteAsync().ConfigureAwait(true)
                    : await aiSync.SyncAsync().ConfigureAwait(true);
                parts.Add(result == AbroAiSyncResult.Success
                    ? "AI ok"
                    : "AI: " + (string.IsNullOrEmpty(aiSync.LastError) ? result.ToString() : aiSync.LastError));
            }

            IAbroTabsSyncService tabsSync = TryGetTabsSyncService();
            if (tabsSync?.IsConfigured == true)
            {
                anyConfigured = true;
                AbroBrowserSyncResult result = overwrite
                    ? await tabsSync.OverwriteRemoteAsync().ConfigureAwait(true)
                    : await tabsSync.SyncAsync().ConfigureAwait(true);
                parts.Add(result == AbroBrowserSyncResult.Success
                    ? "tabs ok"
                    : "tabs: " + (string.IsNullOrEmpty(tabsSync.LastError) ? result.ToString() : tabsSync.LastError));
            }

            if (!anyConfigured)
            {
                ShowToast("Enable sync items and configure Booky WebDAV first");
                return;
            }

            ShowToast(string.Join(" · ", parts));
        }

        private void ScheduleBookmarkSync()
        {
            IAbroBookmarkSyncService syncService = TryGetBookmarkSyncService();
            if (syncService?.IsConfigured == true)
                _ = syncService.SyncAsync();
        }

        private void ScheduleHistorySync()
        {
            IAbroHistorySyncService syncService = TryGetHistorySyncService();
            if (syncService?.IsConfigured == true)
                _ = syncService.SyncAsync();
        }

        private DateTime _lastTabsSyncUtc = DateTime.MinValue;

        private void ScheduleTabsSync()
        {
            IAbroTabsSyncService syncService = TryGetTabsSyncService();
            if (syncService?.IsConfigured != true)
                return;

            // SaveTabs runs on nearly every navigation; keep the WebDAV traffic low.
            if (DateTime.UtcNow - _lastTabsSyncUtc < TimeSpan.FromSeconds(20))
                return;
            _lastTabsSyncUtc = DateTime.UtcNow;
            _ = syncService.SyncAsync();
        }

        private static IAbroAiStoreService TryGetAiStoreService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroAiStoreService>();
            }
            catch
            {
                return null;
            }
        }

        private static IAbroAiSyncService TryGetAiSyncService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroAiSyncService>();
            }
            catch
            {
                return null;
            }
        }

        private static IAbroBookmarkStoreService TryGetBookmarkStoreService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroBookmarkStoreService>();
            }
            catch
            {
                return null;
            }
        }

        private static IAbroBookmarkSyncService TryGetBookmarkSyncService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroBookmarkSyncService>();
            }
            catch
            {
                return null;
            }
        }

        private static IAbroHistoryStoreService TryGetHistoryStoreService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroHistoryStoreService>();
            }
            catch
            {
                return null;
            }
        }

        private static IAbroHistorySyncService TryGetHistorySyncService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroHistorySyncService>();
            }
            catch
            {
                return null;
            }
        }

        private static IAbroTabsSyncService TryGetTabsSyncService()
        {
            try
            {
                return Ioc.Instance.GetService<IAbroTabsSyncService>();
            }
            catch
            {
                return null;
            }
        }

        private static ISettingsService TryGetSettingsService()
        {
            try
            {
                return Ioc.Instance.GetService<ISettingsService>();
            }
            catch
            {
                return null;
            }
        }

    }
}
