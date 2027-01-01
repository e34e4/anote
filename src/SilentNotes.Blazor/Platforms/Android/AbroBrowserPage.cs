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
    /// <summary>
    /// Full-screen light multi-tab web browser ("Abro"). History, the cache and downloaded files
    /// are stored in a visible folder (<see cref="AnotePaths.Abro"/>), the open tabs are
    /// persisted in <c>tabs.json</c> and restored the next time the browser is opened. Cookie
    /// dumps are stored encrypted in app-private no-backup storage.
    /// </summary>
    internal sealed partial class AbroBrowserPage : ContentPage
    {
        private const string HomeUrl = "https://duckduckgo.com";
        private const int MaxHistoryMenuEntries = 30;
        private const int MaxHistoryLinesRead = 500;
        private const string CustomFontInjectScript =
            "(function(){try{if(document.getElementById('abro-custom-font'))return;"
            + "var s=document.createElement('style');s.id='abro-custom-font';"
            + "s.textContent=\"@font-face{font-family:'AbroCustom';src:url('https://abro.internal/custom-font') format('truetype');font-display:swap;}"
            + "html,body{font-family:'AbroCustom',system-ui,sans-serif !important;}\";"
            + "(document.head||document.documentElement).appendChild(s);}catch(e){}})();";

        private const string BlackModeInjectScript =
            "(function(){try{if(document.getElementById('abro-black-mode'))return;"
            + "var s=document.createElement('style');s.id='abro-black-mode';"
            + "s.textContent='html,body,body *{background-color:#000!important;background-image:none!important;"
            + "color:#fff!important;border-color:#333!important;box-shadow:none!important;}"
            + "a,a *{color:#9ecbff!important;}"
            + "input,textarea,select,button{background-color:#111!important;color:#fff!important;}'"
            + ";(document.head||document.documentElement).appendChild(s);}catch(e){}})();";

        private const string BlockImagesInjectScript =
            "(function(){try{"
            + "function ph(img){if(!img||img.dataset.abroPh==='1')return;"
            + "img.dataset.abroPh='1';"
            + "var src=img.currentSrc||img.src||img.getAttribute('data-src')||'';"
            + "var w=img.width||parseInt(img.getAttribute('width'),10)||img.naturalWidth||120;"
            + "var h=img.height||parseInt(img.getAttribute('height'),10)||img.naturalHeight||80;"
            + "if(!isFinite(w)||w<=0)w=120;if(!isFinite(h)||h<=0)h=80;"
            + "var a=document.createElement('a');a.href=src||'#';a.target='_blank';a.rel='noopener noreferrer';"
            + "a.textContent=src||'(image)';"
            + "a.style.cssText='display:inline-flex;align-items:center;justify-content:center;box-sizing:border-box;"
            + "width:'+w+'px;height:'+h+'px;max-width:100%;overflow:auto;padding:4px;margin:0;"
            + "border:1px dashed #888;background:#f3f3f3;color:#333;font:12px/1.3 sans-serif;"
            + "text-decoration:none;word-break:break-all;vertical-align:middle;';"
            + "img.style.display='none';img.removeAttribute('src');img.removeAttribute('srcset');"
            + "if(img.parentNode)img.parentNode.insertBefore(a,img);}"
            + "function scan(root){try{(root||document).querySelectorAll('img').forEach(ph);}catch(e){}}"
            + "scan(document);"
            + "if(!window.__abroImgMo){window.__abroImgMo=new MutationObserver(function(ms){"
            + "ms.forEach(function(m){m.addedNodes&&m.addedNodes.forEach(function(n){"
            + "if(n&&n.tagName==='IMG')ph(n);else if(n&&n.querySelectorAll)scan(n);});});});"
            + "window.__abroImgMo.observe(document.documentElement,{childList:true,subtree:true});}"
            + "}catch(e){}})();";

        private const string ReaderModeToggleScript =
            "(function(){try{var style=document.getElementById('abro-reader-style');"
            + "var host=document.getElementById('abro-reader-host');"
            + "if(style&&host){style.remove();host.remove();document.documentElement.classList.remove('abro-reader');return 'off';}"
            + "var best=null,bestScore=0;"
            + "document.querySelectorAll('article,main,[role=main],section,div').forEach(function(el){"
            + "var ps=el.querySelectorAll('p').length;var len=(el.innerText||'').length;"
            + "var score=ps*120+len;if(ps>=3&&len>400&&score>bestScore){bestScore=score;best=el;}});"
            + "var root=best||document.body;if(!root)return 'none';"
            + "var s=document.createElement('style');s.id='abro-reader-style';"
            + "s.textContent='html.abro-reader body>*:not(#abro-reader-host){display:none!important;}"
            + "html.abro-reader{background:#f7f6f3!important;}"
            + "#abro-reader-host{display:block!important;max-width:760px;margin:0 auto;padding:24px 18px 80px;"
            + "font:19px/1.65 Georgia,serif;color:#141414;background:#f7f6f3;}"
            + "#abro-reader-host img,#abro-reader-host video,#abro-reader-host iframe{max-width:100%!important;height:auto!important;}"
            + "#abro-reader-host a{color:#0b57d0;}"
            + "#abro-reader-host h1,#abro-reader-host h2,#abro-reader-host h3{line-height:1.25;}"
            + "#abro-reader-host pre,#abro-reader-host code{white-space:pre-wrap;word-break:break-word;font-family:ui-monospace,monospace;font-size:0.9em;}'"
            + ";(document.head||document.documentElement).appendChild(s);"
            + "var h=document.createElement('div');h.id='abro-reader-host';"
            + "h.appendChild(root.cloneNode(true));document.body.appendChild(h);"
            + "document.documentElement.classList.add('abro-reader');return 'on';}catch(e){return 'err:'+e;}})()";

        private const string PageTextScript =
            "(function(){try{var t=document.body?document.body.innerText:'';"
            + "t=(t||'').replace(/\\s+/g,' ').trim();return t.substring(0,14000);}catch(e){return '';}})()";

        private static readonly object HistoryLock = new object();

        private readonly List<BrowserTab> _tabs = new List<BrowserTab>();
        private readonly string _rootDir;
        private readonly string _historyDir;
        private readonly string _bookmarksDir;
        private readonly string _cookiesDir;
        private readonly string _cacheDir;
        private readonly string _filesDir;
        private readonly string _adblockDir;
        private readonly string _fontsDir;
        private readonly string _pagesDir;
        private readonly string _tabsFile;
        private readonly SecretFileStore _secretStore;
        private readonly Grid _webHost;
        private readonly HorizontalStackLayout _tabStrip;
        private readonly Entry _addressEntry;
        private readonly Button _backButton;
        private readonly Button _forwardButton;
        private readonly VerticalStackLayout _suggestionsStack;
        private readonly Border _suggestionsPanel;
        private readonly HorizontalStackLayout _passwordStack;
        private readonly Border _passwordPanel;
        private readonly Grid _contentHost;
        private Border _menuOverlay;
        private BrowserTab _current;
        private bool _restored;
        private bool _closing;
        private readonly string _initialUrl;
        private readonly AbroStartAction _startAction;
        private readonly bool _initialNewTab;
        private CancellationTokenSource _suggestCts;
        private int _suggestSeq;
        private static WeakReference<AbroBrowserPage> _liveInstance;

        public enum AbroStartAction
        {
            None,
            History,
            Bookmarks,
        }

        public AbroBrowserPage(string initialUrl = null, AbroStartAction startAction = AbroStartAction.None, bool openInNewTab = false)
        {
            BackgroundColor = Colors.Black;
            _initialUrl = initialUrl;
            _startAction = startAction;
            _initialNewTab = openInNewTab;

            _rootDir = ResolveRootDirectory();
            AnoteFileLog.Info("Abro", "Storage root: " + _rootDir);
            _historyDir = Path.Combine(_rootDir, "history");
            _bookmarksDir = Path.Combine(_rootDir, "bookmarks");
            _cookiesDir = Path.Combine(_rootDir, "cookies");
            _cacheDir = Path.Combine(_rootDir, "cache");
            _filesDir = Path.Combine(_rootDir, "files");
            _adblockDir = Path.Combine(_rootDir, "adblock");
            _fontsDir = Path.Combine(_rootDir, "fonts");
            _pagesDir = Path.Combine(_rootDir, "pages");
            _tabsFile = Path.Combine(_rootDir, "tabs.json");

            try
            {
                IDataProtectionService protection = Ioc.Instance.GetService<IDataProtectionService>();
                if (protection != null)
                {
                    _secretStore = new SecretFileStore(protection, AnotePaths.GetPrivateSecretRootDirectory());
                    AbroSecretMigration.MigrateAbroCookies(_secretStore, AnotePaths.GetLegacyAbroRootDirectories());
                }
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Cookie secret storage initialisation failed", ex);
            }

            EnsureDirectories();
            EnsureDefaultBookmarksPage();
            try
            {
                Ioc.Instance.GetService<IAbroAdBlockService>()?.EnsureFilterLoaded();
            }
            catch
            {
            }

            try
            {
                Ioc.Instance.GetService<IAbroDownloadService>()?.GetDownloadDirectory();
            }
            catch
            {
            }

            _tabStrip = new HorizontalStackLayout { Spacing = 4, VerticalOptions = LayoutOptions.Center };
            var tabScroll = new ScrollView
            {
                Orientation = ScrollOrientation.Horizontal,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Never,
                Content = _tabStrip,
            };

            Button addButton = CreateIconButton("+", 24);
            addButton.Clicked += (s, e) => AddTab(HomeUrl, select: true);
            Button menuButton = CreateIconButton("⋮", 22);
            menuButton.Clicked += async (s, e) => await ShowMenuAsync().ConfigureAwait(true);
            Button closeButton = CreateIconButton("✕", 20);
            closeButton.Clicked += async (s, e) => await CloseAsync().ConfigureAwait(true);

            var header = new Grid
            {
                BackgroundColor = Color.FromArgb("#1c1c1e"),
                HeightRequest = 52,
                Padding = new Thickness(8, 0, 4, 0),
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto),
                },
            };
            header.Add(tabScroll, 0, 0);
            header.Add(addButton, 1, 0);
            header.Add(menuButton, 2, 0);
            header.Add(closeButton, 3, 0);

            _backButton = CreateIconButton("◀", 18);
            _backButton.Clicked += (s, e) => GoBack();
            _forwardButton = CreateIconButton("▶", 18);
            _forwardButton.Clicked += (s, e) => GoForward();
            Button reloadButton = CreateIconButton("⟳", 20);
            reloadButton.Clicked += (s, e) => Reload();
            Button goButton = new Button
            {
                Text = "Go",
                TextColor = Colors.White,
                BackgroundColor = Color.FromArgb("#2481cc"),
                HeightRequest = 40,
                Padding = new Thickness(12, 0),
                CornerRadius = 8,
                VerticalOptions = LayoutOptions.Center,
            };
            goButton.Clicked += (s, e) => NavigateFromAddressBar();

            _addressEntry = new Entry
            {
                Placeholder = "Search or enter address",
                PlaceholderColor = Color.FromArgb("#8e8e93"),
                TextColor = Colors.White,
                BackgroundColor = Color.FromArgb("#2c2c2e"),
                Keyboard = Keyboard.Url,
                ReturnType = ReturnType.Go,
                ClearButtonVisibility = ClearButtonVisibility.WhileEditing,
                VerticalOptions = LayoutOptions.Center,
                FontSize = 14,
            };
            _addressEntry.Completed += (s, e) => NavigateFromAddressBar();
            _addressEntry.TextChanged += (s, e) => OnAddressTextChanged(e.NewTextValue);
            _addressEntry.Unfocused += (s, e) => HideSuggestions();

            var bar = new Grid
            {
                BackgroundColor = Color.FromArgb("#1c1c1e"),
                Padding = new Thickness(4, 2),
                ColumnSpacing = 2,
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto),
                },
            };
            bar.Add(_backButton, 0, 0);
            bar.Add(_forwardButton, 1, 0);
            bar.Add(reloadButton, 2, 0);
            bar.Add(_addressEntry, 3, 0);
            bar.Add(goButton, 4, 0);

            _suggestionsStack = new VerticalStackLayout { Spacing = 0 };
            _suggestionsPanel = new Border
            {
                StrokeThickness = 0,
                BackgroundColor = Color.FromArgb("#2c2c2e"),
                IsVisible = false,
                Padding = new Thickness(0),
                Content = new ScrollView
                {
                    Content = _suggestionsStack,
                    MaximumHeightRequest = 220,
                },
            };

            _passwordStack = new HorizontalStackLayout { Spacing = 6, Padding = new Thickness(8, 4) };
            _passwordPanel = new Border
            {
                StrokeThickness = 0,
                BackgroundColor = Color.FromArgb("#243447"),
                IsVisible = false,
                Padding = new Thickness(0),
                Content = new ScrollView
                {
                    Orientation = ScrollOrientation.Horizontal,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Never,
                    Content = _passwordStack,
                },
            };

            _webHost = new Grid
            {
                HorizontalOptions = LayoutOptions.Fill,
                VerticalOptions = LayoutOptions.Fill,
                BackgroundColor = Colors.Black,
            };

            _contentHost = new Grid();
            _contentHost.Add(_webHost);
            _contentHost.Add(_suggestionsPanel);
            Microsoft.Maui.Controls.Grid.SetRow(_suggestionsPanel, 0);
            _suggestionsPanel.VerticalOptions = LayoutOptions.Start;
            _suggestionsPanel.HorizontalOptions = LayoutOptions.Fill;

            var root = new Grid
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Star),
                },
            };
            root.Add(header, 0, 0);
            root.Add(bar, 0, 1);
            root.Add(_passwordPanel, 0, 2);
            root.Add(_contentHost, 0, 3);

            var shell = new Grid();
            shell.Add(root);
            shell.Add(CreateScrollJumpOverlay());
            Content = shell;
            _liveInstance = new WeakReference<AbroBrowserPage>(this);
        }

        private Microsoft.Maui.Controls.View CreateScrollJumpOverlay()
        {
            Button back = CreateChromeButton("←");
            back.Clicked += (s, e) => GoBack();

            Button up = CreateChromeButton("↑");
            up.Clicked += async (s, e) => await ScrollWebViewExtremeAsync(toTop: true).ConfigureAwait(true);

            Button down = CreateChromeButton("↓");
            down.Clicked += async (s, e) => await ScrollWebViewExtremeAsync(toTop: false).ConfigureAwait(true);

            return new VerticalStackLayout
            {
                Spacing = 4,
                HorizontalOptions = LayoutOptions.Start,
                VerticalOptions = LayoutOptions.Center,
                Margin = new Thickness(10, 0, 0, 0),
                Children = { back, up, down },
            };
        }

        private static Button CreateChromeButton(string text)
        {
            return new Button
            {
                Text = text,
                FontSize = 18,
                TextColor = Colors.White,
                BackgroundColor = Color.FromArgb("#CC141414"),
                WidthRequest = 36,
                HeightRequest = 36,
                Padding = 0,
                CornerRadius = 10,
            };
        }

        private Task ScrollWebViewExtremeAsync(bool toTop)
        {
            try
            {
                AWebView native = _current?.Native;
                if (native == null)
                    return Task.CompletedTask;

                string script = toTop
                    ? "try{window.scrollTo({top:0,left:0,behavior:'smooth'});}catch(e){window.scrollTo(0,0);}"
                    : "try{var h=Math.max(document.body?document.body.scrollHeight:0,document.documentElement?document.documentElement.scrollHeight:0);window.scrollTo({top:h,left:0,behavior:'smooth'});}catch(e){window.scrollTo(0,document.body.scrollHeight);}";
                native.EvaluateJavascript(script, null);
            }
            catch
            {
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        protected override void OnAppearing()
        {
            base.OnAppearing();
            if (!_restored)
            {
                _restored = true;
                RestoreTabs();
            }

            try
            {
                SettingsModel settings = LoadAnoteSocksSettings(migrateFromAbro: true);
                if (settings != null)
                    ApplySocks5Proxy(settings, notifyUnsupported: false);
            }
            catch
            {
            }

            RefreshPasswordSuggestions();
        }

        /// <inheritdoc/>
        protected override void OnDisappearing()
        {
            SaveTabs();
            DumpCookies(_current?.Url);
            base.OnDisappearing();
        }

        /// <inheritdoc/>
        protected override bool OnBackButtonPressed()
        {
            if (TryGoBackInWebView())
                return true;

            _ = CloseAsync();
            return true;
        }

        private static Button CreateIconButton(string text, double fontSize)
        {
            return new Button
            {
                Text = text,
                TextColor = Colors.White,
                BackgroundColor = Colors.Transparent,
                FontSize = fontSize,
                WidthRequest = 44,
                HeightRequest = 44,
                Padding = new Thickness(0),
                VerticalOptions = LayoutOptions.Center,
            };
        }

        // ----- storage -----

        private static string ResolveRootDirectory()
        {
            string preferred = AnotePaths.Abro;
            if (IsWritableDirectory(preferred))
                return preferred;

            // No (all-files) storage access: fall back to the private app directory.
            string fallback = Path.Combine(FileSystem.AppDataDirectory, AnotePaths.RootFolderName, "abro");
            Directory.CreateDirectory(fallback);
            AnoteFileLog.Warn("Abro", "Using private storage fallback: " + fallback);
            return fallback;
        }

        private static bool IsWritableDirectory(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                string probe = Path.Combine(path, ".probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureDirectories()
        {
            foreach (string dir in new[] { _rootDir, _historyDir, _bookmarksDir, _cacheDir, _filesDir, _adblockDir, _fontsDir, _pagesDir })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch
                {
                }
            }
        }

        private void EnsureDefaultBookmarksPage()
        {
            try
            {
                IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                if (store != null)
                {
                    AbroBookmarkStoreModel model = store.LoadOrDefault();
                    if (AbroBookmarkHtmlWriter.EnsureDefaultGoogleBookmark(model))
                        store.TrySave(model);
                    else
                        AbroBookmarkHtmlWriter.TryWrite(_bookmarksDir, model);
                    return;
                }

                var fallback = new AbroBookmarkStoreModel();
                AbroBookmarkHtmlWriter.EnsureDefaultGoogleBookmark(fallback);
                AbroBookmarkHtmlWriter.TryWrite(_bookmarksDir, fallback);
            }
            catch
            {
            }
        }

        private bool IsAdHostBlocked(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return false;

            try
            {
                IAbroAdBlockService service = Ioc.Instance.GetService<IAbroAdBlockService>();
                return service != null && service.IsBlocked(host);
            }
            catch
            {
                return false;
            }
        }

        private WebResourceResponse TryServeCustomFont()
        {
            try
            {
                IAbroBrowserSettingsService settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
                if (settings == null || !settings.UseCustomFont)
                    return null;
                string path = settings.GetCustomFontPath();
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return null;

                string mime = path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)
                    ? "font/otf"
                    : "font/ttf";
                Stream stream = File.OpenRead(path);
                return new WebResourceResponse(mime, null, stream);
            }
            catch
            {
                return null;
            }
        }

        private void RestoreTabs()
        {
            TabsState state = null;
            try
            {
                if (File.Exists(_tabsFile))
                    state = JsonSerializer.Deserialize<TabsState>(File.ReadAllText(_tabsFile));
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Abro", "Restore tabs failed", ex);
            }

            List<string> urls = state?.Tabs?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
            if (urls == null || urls.Count == 0)
            {
                AddTab(HomeUrl, select: true);
                return;
            }

            int selected = Math.Clamp(state.Selected, 0, urls.Count - 1);
            for (int i = 0; i < urls.Count; i++)
                AddTab(urls[i], select: i == selected);
        }

        private void SaveTabs()
        {
            try
            {
                var state = new TabsState
                {
                    Selected = Math.Max(0, _tabs.IndexOf(_current)),
                    Tabs = _tabs.Select(t => t.Url ?? t.PendingUrl ?? HomeUrl).ToList(),
                };
                File.WriteAllText(_tabsFile, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
                ScheduleTabsSync();
            }
            catch
            {
            }
        }

        private void AppendHistory(string url, string title)
        {
            if (string.IsNullOrWhiteSpace(url) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                IAbroHistoryStoreService store = TryGetHistoryStoreService();
                if (store != null)
                {
                    store.AppendVisit(url, title);
                    ScheduleHistorySync();
                    return;
                }

                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t" + url + "\t"
                    + (title ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                lock (HistoryLock)
                {
                    Directory.CreateDirectory(_historyDir);
                    File.AppendAllText(Path.Combine(_historyDir, "history.txt"), line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
            }
        }

        private void DumpCookies(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;

            try
            {
                CookieManager manager = CookieManager.Instance;
                manager?.Flush();
                string cookies = manager?.GetCookie(url);
                if (string.IsNullOrEmpty(cookies))
                    return;

                string host = new Uri(url).Host;
                foreach (char c in Path.GetInvalidFileNameChars())
                    host = host.Replace(c, '_');
                if (string.IsNullOrEmpty(host))
                    return;

                if (_secretStore == null)
                {
                    AnoteFileLog.Warn("Secrets", "Cookie dump skipped: encrypted storage unavailable");
                    return;
                }

                string relativePath = AbroSecretMigration.GetCookieRelativePath(host + ".txt");
                if (!_secretStore.TryWriteText(relativePath, cookies.Replace("; ", "\n")))
                    AnoteFileLog.Warn("Secrets", "Could not write encrypted cookie dump for " + host);
            }
            catch
            {
            }
        }


        private async Task CloseAsync()
        {
            if (_closing)
                return;

            _closing = true;
            // Prevent AbroTab from auto-Presenting again when the main task resumes.
            AbroLaunchGate.SuppressAutoPresent = true;
            SaveTabs();
            DumpCookies(_current?.Url);
            foreach (BrowserTab tab in _tabs)
            {
                try
                {
                    tab.Native?.StopLoading();
                }
                catch
                {
                }
            }

            _liveInstance = null;

            // Abro lives in AbroBrowserActivity. Closing only the MAUI Window leaves the activity
            // alive and MAUI recreates the window via App.CreateWindow — looks like an instant reopen.
            // Always Finish the host activity; CloseWindow is optional cleanup only.
            try
            {
                global::Android.App.Activity activity = Platform.CurrentActivity;
                if (activity is AbroBrowserActivity abroActivity)
                {
                    abroActivity.Finish();
                    await Task.CompletedTask.ConfigureAwait(true);
                    return;
                }
            }
            catch
            {
            }

            try
            {
                if (Window != null && MauiApplication.Current != null)
                    MauiApplication.Current.CloseWindow(Window);
            }
            catch
            {
            }

            try
            {
                Platform.CurrentActivity?.Finish();
            }
            catch
            {
            }

            await Task.CompletedTask.ConfigureAwait(true);
        }

        /// <summary>
        /// Shows the browser in its own Android task/window. Must run on the UI thread.
        /// </summary>
        public static Task Present() => Present(null, AbroStartAction.None);

        /// <summary>
        /// Shows the browser, optionally opening a URL and/or a history/bookmarks sheet.
        /// </summary>
        public static Task Present(string url, AbroStartAction startAction)
        {
            AbroLaunchGate.SuppressAutoPresent = false;
            try
            {
                Context context = Platform.CurrentActivity
                    ?? (Context)global::Android.App.Application.Context;
                if (context == null)
                    return Task.CompletedTask;

                var intent = new Intent(context, typeof(AbroBrowserActivity));
                if (!string.IsNullOrWhiteSpace(url))
                    intent.PutExtra(AbroBrowserActivity.ExtraUrl, url);
                intent.PutExtra(AbroBrowserActivity.ExtraStartAction, (int)startAction);
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ReorderToFront | ActivityFlags.SingleTop);
                context.StartActivity(intent);
            }
            catch
            {
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Builds a page for a freshly started <see cref="AbroBrowserActivity"/>.
        /// </summary>
        /// <summary>
        /// When Abro is opened via ACTION_VIEW, copies <see cref="Intent.DataString"/> into
        /// <see cref="AbroBrowserActivity.ExtraUrl"/> if the extra is missing.
        /// </summary>
        internal static void EnsureUrlExtraFromIntentData(Intent intent)
        {
            if (intent == null)
                return;
            if (!string.IsNullOrWhiteSpace(intent.GetStringExtra(AbroBrowserActivity.ExtraUrl)))
                return;

            string dataUrl = intent.DataString;
            if (string.IsNullOrWhiteSpace(dataUrl))
                return;

            dataUrl = dataUrl.Trim();
            if (dataUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || dataUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                intent.PutExtra(AbroBrowserActivity.ExtraUrl, dataUrl);
            }
        }

        private static string ResolveUrlFromIntent(Intent intent)
        {
            EnsureUrlExtraFromIntentData(intent);
            return intent?.GetStringExtra(AbroBrowserActivity.ExtraUrl);
        }

        public static AbroBrowserPage CreateFromIntent(Intent intent)
        {
            string url = ResolveUrlFromIntent(intent);
            AbroStartAction action = AbroStartAction.None;
            if (intent != null && intent.HasExtra(AbroBrowserActivity.ExtraStartAction))
            {
                int raw = intent.GetIntExtra(AbroBrowserActivity.ExtraStartAction, 0);
                if (Enum.IsDefined(typeof(AbroStartAction), raw))
                    action = (AbroStartAction)raw;
            }

            bool newTab = intent?.GetBooleanExtra(global::Android.Provider.Browser.ExtraCreateNewTab, false) ?? false;

            var page = new AbroBrowserPage(url, action, newTab);
            bool started = false;
            page.Appearing += async (s, e) =>
            {
                if (started)
                    return;
                started = true;
                try
                {
                    await page.ApplyStartActionAsync().ConfigureAwait(true);
                }
                catch
                {
                }
            };
            return page;
        }

        /// <summary>
        /// Applies a new intent while Abro is already running (SingleTask).
        /// </summary>
        public static void HandleIncomingIntent(Intent intent)
        {
            if (intent == null)
                return;
            if (_liveInstance == null || !_liveInstance.TryGetTarget(out AbroBrowserPage page) || page == null)
                return;

            string url = ResolveUrlFromIntent(intent);
            bool newTab = intent.GetBooleanExtra(global::Android.Provider.Browser.ExtraCreateNewTab, false);
            AbroStartAction action = AbroStartAction.None;
            if (intent.HasExtra(AbroBrowserActivity.ExtraStartAction))
            {
                int raw = intent.GetIntExtra(AbroBrowserActivity.ExtraStartAction, 0);
                if (Enum.IsDefined(typeof(AbroStartAction), raw))
                    action = (AbroStartAction)raw;
            }

            MainThread.BeginInvokeOnMainThread(() => ApplyIncoming(page, url, action, newTab));
        }

        private static void ApplyIncoming(AbroBrowserPage page, string url, AbroStartAction startAction, bool newTab)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    string target = NormalizeAddress(url) ?? url;
                    if (newTab)
                        page.AddTab(target, select: true);
                    else
                        page.OpenOrNavigate(target);
                }

                if (startAction == AbroStartAction.History)
                    _ = page.ShowHistoryAsync();
                else if (startAction == AbroStartAction.Bookmarks)
                    _ = page.ShowBookmarksAsync();

                page.RefreshPasswordSuggestions();
            }
            catch
            {
            }
        }

        private async Task ApplyStartActionAsync()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_initialUrl))
                {
                    string target = NormalizeAddress(_initialUrl) ?? _initialUrl;
                    if (_initialNewTab)
                        AddTab(target, select: true);
                    else
                        OpenOrNavigate(target);
                }

                if (_startAction == AbroStartAction.History)
                    await ShowHistoryAsync().ConfigureAwait(true);
                else if (_startAction == AbroStartAction.Bookmarks)
                    await ShowBookmarksAsync().ConfigureAwait(true);

                RefreshPasswordSuggestions();
            }
            catch
            {
            }
        }

    }
}
