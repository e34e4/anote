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
        private async Task ShowHistoryAsync()
        {
            try
            {
                IAbroHistoryStoreService store = TryGetHistoryStoreService();
                if (store == null)
                {
                    ShowToast("History store unavailable");
                    return;
                }

                var page = new AbroHistoryPage(store, OpenOrNavigate, ScheduleHistorySync);
                await Navigation.PushModalAsync(page, false).ConfigureAwait(true);
            }
            catch
            {
                ShowToast("Could not open history");
            }
        }

        private async Task ShowBookmarksAsync()
        {
            try
            {
                EnsureDefaultBookmarksPage();
                IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                if (store == null)
                {
                    ShowToast("Bookmarks storage unavailable");
                    return;
                }

                AbroBookmarkHtmlWriter.TryWrite(_bookmarksDir, store.LoadOrDefault());
                // Always open bookmarks in their own privileged tab so browsing links leave it intact.
                AddBookmarksTab(select: true);
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }

            await Task.CompletedTask.ConfigureAwait(true);
        }

        private WebResourceResponse TryServeBookmarksDocument()
        {
            try
            {
                IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                if (store == null)
                    return null;

                string html = AbroBookmarkHtmlWriter.BuildHtmlDocument(store.LoadOrDefault());
                byte[] body = Encoding.UTF8.GetBytes(html);
                var headers = new Dictionary<string, string>
                {
                    ["Cache-Control"] = "no-store",
                    ["Content-Security-Policy"] = "default-src 'none'; img-src https: data:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                    ["X-Content-Type-Options"] = "nosniff",
                };
                return new WebResourceResponse("text/html", "utf-8", 200, "OK", headers, new MemoryStream(body));
            }
            catch
            {
                return null;
            }
        }

        private List<(string Url, string Label)> ReadHistoryEntries()
        {
            var entries = new List<(string Url, string Label)>();
            try
            {
                string file = Path.Combine(_historyDir, "history.txt");
                if (!File.Exists(file))
                    return entries;

                string[] lines;
                lock (HistoryLock)
                {
                    lines = File.ReadAllLines(file, Encoding.UTF8);
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string line in lines.Skip(Math.Max(0, lines.Length - MaxHistoryLinesRead)).Reverse())
                {
                    string[] parts = line.Split('\t');
                    if (parts.Length < 2 || !seen.Add(parts[1]))
                        continue;

                    string title = parts.Length > 2 ? parts[2] : string.Empty;
                    string label = string.IsNullOrWhiteSpace(title) ? parts[1] : title + " — " + parts[1];
                    if (label.Length > 90)
                        label = label.Substring(0, 89) + "…";
                    entries.Add((parts[1], label));
                    if (entries.Count >= MaxHistoryMenuEntries)
                        break;
                }
            }
            catch
            {
            }

            return entries;
        }

        private List<(string Url, string Label)> ReadBookmarkEntries()
        {
            var entries = new List<(string Url, string Label)>();
            try
            {
                IAbroBookmarkStoreService storeService = TryGetBookmarkStoreService();
                if (storeService != null)
                {
                    AbroBookmarkStoreModel store = storeService.LoadOrDefault();
                    foreach (AbroBookmarkItemModel item in store.Items
                        .OrderByDescending(i => i.ModifiedAt)
                        .Take(MaxHistoryMenuEntries))
                    {
                        if (string.IsNullOrWhiteSpace(item.Url))
                            continue;
                        string title = item.Title ?? string.Empty;
                        string label = string.IsNullOrWhiteSpace(title) ? item.Url : title + " — " + item.Url;
                        if (label.Length > 90)
                            label = label.Substring(0, 89) + "…";
                        entries.Add((item.Url, label));
                    }
                    return entries;
                }

                string file = Path.Combine(_bookmarksDir, "bookmarks.txt");
                if (!File.Exists(file))
                    return entries;

                string[] lines = File.ReadAllLines(file, Encoding.UTF8);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string line in lines.Reverse())
                {
                    string[] parts = line.Split('\t');
                    if (parts.Length < 1 || string.IsNullOrWhiteSpace(parts[0]) || !seen.Add(parts[0]))
                        continue;
                    string title = parts.Length > 1 ? parts[1] : string.Empty;
                    string label = string.IsNullOrWhiteSpace(title) ? parts[0] : title + " — " + parts[0];
                    if (label.Length > 90)
                        label = label.Substring(0, 89) + "…";
                    entries.Add((parts[0], label));
                    if (entries.Count >= MaxHistoryMenuEntries)
                        break;
                }
            }
            catch
            {
            }

            return entries;
        }

        private void AddCurrentBookmark()
        {
            string url = _current?.Url;
            if (string.IsNullOrWhiteSpace(url) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                ShowToast("Nothing to bookmark");
                return;
            }

            try
            {
                string title = _current.Title ?? string.Empty;
                IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                if (store != null)
                {
                    if (!store.AddOrUpdate(url, title))
                    {
                        ShowToast("Could not save bookmark");
                        return;
                    }
                    AbroBookmarkHtmlWriter.TryWrite(_bookmarksDir, store.LoadOrDefault());
                    ScheduleBookmarkSync();
                    ShowToast("Bookmark added");
                    return;
                }

                Directory.CreateDirectory(_bookmarksDir);
                string line = url + "\t" + title.Replace('\t', ' ') + Environment.NewLine;
                File.AppendAllText(Path.Combine(_bookmarksDir, "bookmarks.txt"), line, Encoding.UTF8);
                var fallback = new AbroBookmarkStoreModel();
                foreach ((string Url, string Label) entry in ReadBookmarkEntries())
                {
                    fallback.Items.Add(new AbroBookmarkItemModel
                    {
                        Url = entry.Url,
                        Title = entry.Label,
                        ModifiedAt = DateTime.UtcNow,
                    });
                }
                AbroBookmarkHtmlWriter.TryWrite(_bookmarksDir, fallback);
                ShowToast("Bookmark added");
            }
            catch
            {
                ShowToast("Could not save bookmark");
            }
        }

        private void AddCurrentToBooky()
        {
            string url = _current?.Url;
            if (string.IsNullOrWhiteSpace(url) || !BookyUrlUtils.LooksLikeUrl(url))
            {
                ShowToast("Nothing to add to Booky");
                return;
            }

            try
            {
                IRepositoryStorageService repo = Ioc.Instance.GetService<IRepositoryStorageService>();
                if (repo == null)
                {
                    ShowToast("Booky storage unavailable");
                    return;
                }

                repo.LoadRepositoryOrDefault(out NoteRepositoryModel model);
                url = UrlCheckUtils.CleanTrackingParams(url.Trim(), out _);
                string title = string.IsNullOrWhiteSpace(_current?.Title)
                    ? BookyUrlUtils.HostOf(url)
                    : _current.Title.Trim();
                var bookmark = new BookmarkModel
                {
                    Url = url,
                    Title = title,
                    Quote = string.Empty,
                    Note = string.Empty,
                };
                model.Bookmarks.Insert(0, bookmark);
                repo.TrySaveRepository(model);
                ShowToast("Added to Booky");

                IBookySyncService sync = Ioc.Instance.GetService<IBookySyncService>();
                if (sync?.IsConfigured == true)
                    _ = sync.SyncAsync();
            }
            catch
            {
                ShowToast("Could not add to Booky");
            }
        }

        private async Task ShowBookyAsync()
        {
            try
            {
                IRepositoryStorageService repo = Ioc.Instance.GetService<IRepositoryStorageService>();
                if (repo == null)
                {
                    ShowToast("Booky storage unavailable");
                    return;
                }

                repo.LoadRepositoryOrDefault(out NoteRepositoryModel model);
                var entries = new List<(string Url, string Label)>();
                foreach (BookmarkModel bookmark in model.Bookmarks)
                {
                    if (string.IsNullOrWhiteSpace(bookmark.Url))
                        continue;
                    string label = string.IsNullOrWhiteSpace(bookmark.Title)
                        ? bookmark.Url
                        : bookmark.Title + " — " + bookmark.Url;
                    if (label.Length > 90)
                        label = label.Substring(0, 89) + "…";
                    entries.Add((TextFragmentBuilder.WithTextFragment(bookmark.Url, bookmark.Quote), label));
                    if (entries.Count >= MaxHistoryMenuEntries)
                        break;
                }

                if (entries.Count == 0)
                {
                    ShowToast("No Booky records yet");
                    return;
                }

                await PickAndOpenUrlAsync("Booky", entries).ConfigureAwait(true);
            }
            catch
            {
                ShowToast("Could not open Booky");
            }
        }

        private const string HasLoginFieldsScript =
            "(function(){try{"
            + "if(document.querySelector('input[type=password],input[autocomplete=current-password],"
            + "input[autocomplete=new-password]'))return true;"
            + "var forms=document.querySelectorAll('form');"
            + "for(var i=0;i<forms.length;i++){"
            + "var f=forms[i];"
            + "if(f.querySelector('input[type=password]'))return true;}"
            + "return false;}catch(e){return false;}})();";

        private int _passwordSuggestSeq;

        private void RefreshPasswordSuggestions()
        {
            try
            {
                _passwordStack.Children.Clear();
                _passwordPanel.IsVisible = false;

                IPasswordVaultService vault = Ioc.Instance.GetService<IPasswordVaultService>();
                string url = _current?.Url;
                AWebView native = _current?.Native;
                if (vault == null || string.IsNullOrWhiteSpace(url) || native == null)
                    return;

                if (!vault.IsUnlocked && !vault.VaultExists)
                    return;

                // Only show the strip when the page actually has a login/password field.
                int seq = Interlocked.Increment(ref _passwordSuggestSeq);
                native.EvaluateJavascript(HasLoginFieldsScript, new JsFillCallback(hasLogin =>
                {
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        if (seq != _passwordSuggestSeq)
                            return;
                        if (!hasLogin)
                        {
                            _passwordStack.Children.Clear();
                            _passwordPanel.IsVisible = false;
                            return;
                        }

                        PopulatePasswordSuggestionButtons(vault, url);
                    });
                }));
            }
            catch
            {
                _passwordPanel.IsVisible = false;
            }
        }

        private void PopulatePasswordSuggestionButtons(IPasswordVaultService vault, string url)
        {
            try
            {
                _passwordStack.Children.Clear();
                if (vault == null || string.IsNullOrWhiteSpace(url))
                {
                    _passwordPanel.IsVisible = false;
                    return;
                }

                // Page may have navigated away while the JS probe was in flight.
                if (!string.Equals(_current?.Url, url, StringComparison.Ordinal))
                {
                    _passwordPanel.IsVisible = false;
                    return;
                }

                if (!vault.IsUnlocked)
                {
                    if (!vault.VaultExists)
                    {
                        _passwordPanel.IsVisible = false;
                        return;
                    }

                    var unlock = new Button
                    {
                        Text = "Unlock vault…",
                        FontSize = 12,
                        TextColor = Colors.White,
                        BackgroundColor = Color.FromArgb("#3a5f8a"),
                        Padding = new Thickness(10, 4),
                        HeightRequest = 32,
                        CornerRadius = 8,
                    };
                    unlock.Clicked += (s, e) => PromptVaultUnlock(url);
                    _passwordStack.Add(unlock);
                    _passwordPanel.IsVisible = true;
                    return;
                }

                IReadOnlyList<PasswordEntryModel> matches = vault.FindMatches(url);
                if (matches == null || matches.Count == 0)
                {
                    _passwordPanel.IsVisible = false;
                    return;
                }

                foreach (PasswordEntryModel entry in matches.Take(8))
                {
                    PasswordEntryModel local = entry;
                    string label = string.IsNullOrWhiteSpace(local.Name)
                        ? (local.Username ?? "Login")
                        : local.Name;
                    if (!string.IsNullOrWhiteSpace(local.Username) &&
                        !string.Equals(label, local.Username, StringComparison.Ordinal))
                        label += " · " + local.Username;
                    if (label.Length > 42)
                        label = label.Substring(0, 41) + "…";

                    var button = new Button
                    {
                        Text = "🔑 " + label,
                        FontSize = 12,
                        TextColor = Colors.White,
                        BackgroundColor = Color.FromArgb("#2f6fed"),
                        Padding = new Thickness(10, 4),
                        HeightRequest = 32,
                        CornerRadius = 8,
                    };
                    button.Clicked += (s, e) => FillPasswordEntry(local);
                    _passwordStack.Add(button);
                }

                _passwordPanel.IsVisible = true;
            }
            catch
            {
                _passwordPanel.IsVisible = false;
            }
        }

        private async Task ShowPasswordPickerAsync()
        {
            try
            {
                IPasswordVaultService vault = Ioc.Instance.GetService<IPasswordVaultService>();
                if (vault == null)
                {
                    ShowToast("Password vault unavailable");
                    return;
                }

                if (!vault.IsUnlocked)
                {
                    PromptVaultUnlock(_current?.Url);
                    ShowToast(vault.VaultExists ? "Unlock the vault first" : "No vault yet");
                    return;
                }

                string url = _current?.Url;
                IReadOnlyList<PasswordEntryModel> matches = string.IsNullOrWhiteSpace(url)
                    ? Array.Empty<PasswordEntryModel>()
                    : vault.FindMatches(url);
                if (matches.Count == 0 && vault.Vault?.Entries != null)
                    matches = vault.Vault.Entries.Take(MaxHistoryMenuEntries).ToList();

                if (matches.Count == 0)
                {
                    ShowToast("No matching passwords");
                    return;
                }

                string[] buttons = matches.Select((e, i) =>
                {
                    string name = string.IsNullOrWhiteSpace(e.Name) ? (e.Username ?? "Login") : e.Name;
                    string user = string.IsNullOrWhiteSpace(e.Username) ? string.Empty : " — " + e.Username;
                    string label = (i + 1) + ". " + name + user;
                    return label.Length > 90 ? label.Substring(0, 89) + "…" : label;
                }).ToArray();

                string choice = await DisplayActionSheetAsync("Passwords", "Cancel", null, buttons)
                    .ConfigureAwait(true);
                int index = Array.IndexOf(buttons, choice);
                if (index < 0)
                    return;

                FillPasswordEntry(matches[index]);
            }
            catch
            {
                ShowToast("Could not open passwords");
            }
        }

        private void PromptVaultUnlock(string url)
        {
            try
            {
                global::Android.App.Activity activity = Platform.CurrentActivity;
                if (activity == null)
                    return;

                string host = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(url))
                        host = AUri.Parse(url)?.Host;
                }
                catch
                {
                }

                var intent = new Intent(activity, typeof(VaultUnlockActivity));
                if (!string.IsNullOrEmpty(host))
                    intent.PutExtra(VaultUnlockActivity.ExtraWebDomain, host);
                activity.StartActivity(intent);
            }
            catch
            {
                ShowToast("Could not open vault unlock");
            }
        }

        private void FillPasswordEntry(PasswordEntryModel entry)
        {
            if (entry == null)
                return;

            AWebView native = _current?.Native;
            if (native == null)
            {
                ShowToast("No page to fill");
                return;
            }

            string user = JsonSerializer.Serialize(entry.Username ?? string.Empty);
            string pass = JsonSerializer.Serialize(entry.Password ?? string.Empty);
            string script =
                "(function(u,p){function setVal(el,v){if(!el)return;el.focus();el.value=v;"
                + "el.dispatchEvent(new Event('input',{bubbles:true}));"
                + "el.dispatchEvent(new Event('change',{bubbles:true}));}"
                + "var user=document.querySelector('input[type=email],input[autocomplete=username],"
                + "input[name*=user i],input[name*=email i],input[id*=user i],input[id*=email i],"
                + "input[type=text]:not([type=search]):not([type=hidden])');"
                + "var passEl=document.querySelector('input[type=password]');"
                + "setVal(user,u);setVal(passEl,p);return !!(user||passEl);})(" + user + "," + pass + ");";

            try
            {
                native.EvaluateJavascript(script, new JsFillCallback(filled =>
                {
                    MainThread.BeginInvokeOnMainThread(() =>
                        ShowToast(filled ? "Filled login" : "No login fields found"));
                }));
            }
            catch
            {
                ShowToast("Could not fill login");
            }
        }

        private sealed class JsFillCallback : Java.Lang.Object, IValueCallback
        {
            private readonly Action<bool> _done;

            public JsFillCallback(Action<bool> done)
            {
                _done = done;
            }

            public void OnReceiveValue(Java.Lang.Object value)
            {
                string raw = value?.ToString() ?? string.Empty;
                _done?.Invoke(raw.Contains("true", StringComparison.OrdinalIgnoreCase));
            }
        }

        private async Task PickAndOpenUrlAsync(string title, List<(string Url, string Label)> entries)
        {
            string[] buttons = entries.Select((e, i) => (i + 1) + ". " + e.Label).ToArray();
            string choice = await DisplayActionSheetAsync(title, "Cancel", null, buttons).ConfigureAwait(true);
            int index = Array.IndexOf(buttons, choice);
            if (index < 0)
                return;

            OpenOrNavigate(entries[index].Url);
        }

        private void OpenOrNavigate(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;

            if (_current == null || _current.IsBookmarks)
            {
                AddTab(url, select: true);
                return;
            }

            _current.PendingUrl = url;
            _current.Url = url;
            _current.Loaded = false;
            LoadPendingUrl(_current);
            _addressEntry.Text = _current.Url;
            SaveTabs();
        }

        private void ClearCookies()
        {
            try
            {
                CookieManager.Instance?.RemoveAllCookies(null);
                CookieManager.Instance?.Flush();
            }
            catch
            {
            }

            _secretStore?.TryDeleteDirectory(AbroSecretMigration.CookiesRelativeDirectory);
            AbroSecretMigration.DeleteLegacyCookies(AnotePaths.GetLegacyAbroRootDirectories());
            DeleteDirectoryContent(_cookiesDir);
            ShowToast("Cookies cleared");
        }

        private void ClearCache()
        {
            foreach (BrowserTab tab in _tabs)
            {
                try
                {
                    tab.Native?.ClearCache(true);
                }
                catch
                {
                }
            }

            DeleteDirectoryContent(_cacheDir);
            ShowToast("Cache cleared");
        }

        private async Task OpenFilesFolderAsync()
        {
            try
            {
                Directory.CreateDirectory(_filesDir);
                string relative = Path.GetRelativePath(
                    global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath ?? "/sdcard", _filesDir);
                if (!relative.StartsWith("..", StringComparison.Ordinal))
                {
                    AUri uri = AUri.Parse("content://com.android.externalstorage.documents/document/primary%3A"
                        + AUri.Encode(relative.Replace('\\', '/')));
                    var intent = new Intent(Intent.ActionView);
                    intent.SetDataAndType(uri, "vnd.android.document/directory");
                    intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
                    Platform.AppContext.StartActivity(intent);
                    return;
                }
            }
            catch
            {
            }

            await DisplayAlertAsync("Abro files", _filesDir, "OK").ConfigureAwait(true);
        }

        private static void DeleteDirectoryContent(string dir)
        {
            try
            {
                if (!Directory.Exists(dir))
                    return;

                foreach (string file in Directory.GetFiles(dir))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                    }
                }

                foreach (string sub in Directory.GetDirectories(dir))
                {
                    try
                    {
                        Directory.Delete(sub, true);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static void ShowToast(string message)
        {
            try
            {
                global::Android.Widget.Toast.MakeText(Platform.AppContext, message, global::Android.Widget.ToastLength.Short)?.Show();
            }
            catch
            {
            }
        }

    }
}
