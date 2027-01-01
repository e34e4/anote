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
        // ----- android webview -----

        private void ConfigureAndroidWebView(BrowserTab tab)
        {
            if (tab.Native != null)
                return;
            if (tab.View.Handler?.PlatformView is not AWebView awv)
                return;

            tab.Native = awv;
            awv.Settings.JavaScriptEnabled = true;
            awv.Settings.DomStorageEnabled = true;
            awv.Settings.DatabaseEnabled = true;
            awv.Settings.LoadWithOverviewMode = true;
            awv.Settings.UseWideViewPort = true;
            awv.Settings.BuiltInZoomControls = true;
            awv.Settings.DisplayZoomControls = false;
            awv.Settings.SetSupportZoom(true);
            awv.Settings.MixedContentMode = MixedContentHandling.CompatibilityMode;
            awv.Settings.CacheMode = CacheModes.Default;
            // The privileged bookmarks tab only loads its internal document.
            awv.Settings.AllowFileAccess = !tab.IsBookmarks;
            awv.Settings.AllowContentAccess = !tab.IsBookmarks;
            awv.Settings.MediaPlaybackRequiresUserGesture = true;
            try
            {
                bool blockEverywhere = GetBlockImagesMode() == AbroBlockImagesMode.Enable;
                awv.Settings.BlockNetworkImage = blockEverywhere;
                awv.Settings.LoadsImagesAutomatically = !blockEverywhere;
            }
            catch
            {
            }
            try
            {
                // The WebView keeps its HTTP cache in the app cache directory. This setting is
                // deprecated and ignored on newer Android versions, so it is best effort only.
#pragma warning disable CA1422, CS0618
                Directory.CreateDirectory(_cacheDir);
                awv.Settings.SetAppCacheEnabled(true);
                awv.Settings.SetAppCachePath(_cacheDir);
#pragma warning restore CA1422, CS0618
            }
            catch
            {
            }

            try
            {
                CookieManager.Instance?.SetAcceptCookie(true);
                CookieManager.Instance?.SetAcceptThirdPartyCookies(awv, true);
            }
            catch
            {
            }

            awv.SetWebViewClient(new AbroWebViewClient(this, tab));
            awv.SetWebChromeClient(new AbroWebChromeClient(this, tab));
            awv.SetDownloadListener(new AbroDownloadListener(this));
            awv.LongClickable = true;
            awv.SetOnLongClickListener(new AbroLinkLongClickListener(this, awv));
            try
            {
                awv.Settings.SetSupportMultipleWindows(true);
                awv.Settings.JavaScriptCanOpenWindowsAutomatically = true;
                if (tab.IsBookmarks)
                    awv.AddJavascriptInterface(new AbroBookmarkJsBridge(this), "AbroBm");
            }
            catch
            {
            }

            if (ReferenceEquals(tab, _current))
            {
                LoadPendingUrl(tab);
                UpdateNavigationButtons();
            }
        }

        private async Task ShowLinkMenuAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;

            const string share = "Share link";
            const string copy = "Copy link";
            const string newTab = "Open in new tab";
            string choice = await DisplayActionSheetAsync(TruncateForMenu(url, 80), "Cancel", null, share, copy, newTab)
                .ConfigureAwait(true);
            switch (choice)
            {
                case share:
                    ShareLink(url);
                    break;
                case copy:
                    CopyLink(url);
                    break;
                case newTab:
                    AddTab(url, select: true);
                    ShowToast("Opened in new tab");
                    break;
            }
        }

        private static void ShareLink(string url)
        {
            try
            {
                var intent = new Intent(Intent.ActionSend);
                intent.SetType("text/plain");
                intent.PutExtra(Intent.ExtraText, url);
                Intent chooser = Intent.CreateChooser(intent, "Share link");
                chooser.AddFlags(ActivityFlags.NewTask);
                Platform.AppContext.StartActivity(chooser);
            }
            catch
            {
                ShowToast("Could not share link");
            }
        }

        private static void CopyLink(string url)
        {
            try
            {
                var clipboard = Platform.AppContext.GetSystemService(Context.ClipboardService)
                    as global::Android.Content.ClipboardManager;
                if (clipboard != null)
                    clipboard.PrimaryClip = global::Android.Content.ClipData.NewPlainText("link", url);
                ShowToast("Link copied");
            }
            catch
            {
                ShowToast("Could not copy link");
            }
        }

        private static string TruncateForMenu(string value, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= max)
                return value ?? string.Empty;
            return value.Substring(0, max - 1) + "…";
        }

        private static string ResolveHitTestLink(AWebView webView)
        {
            try
            {
                AWebView.HitTestResult hit = webView?.GetHitTestResult();
                if (hit == null)
                    return null;

                // SrcAnchor = link, SrcImageAnchor = image that is also a link.
                // Constants live on Android.Webkit.HitTestResult; Type returns the same enum-like type.
                HitTestResult type = hit.Type;
                if (type == HitTestResult.SrcAnchorType
                    || type == HitTestResult.SrcImageAnchorType
                    || type == HitTestResult.EmailType
                    || type == HitTestResult.PhoneType)
                {
                    return hit.Extra;
                }
            }
            catch
            {
            }

            return null;
        }


        private sealed class BrowserTab
        {
            public MauiWebView View { get; set; }

            public AWebView Native { get; set; }

            public string Url { get; set; }

            public string PendingUrl { get; set; }

            public string Title { get; set; }

            public bool Loaded { get; set; }

            public bool IsBookmarks { get; set; }
        }

        private sealed class TabsState
        {
            public int Selected { get; set; }

            public List<string> Tabs { get; set; } = new List<string>();
        }

        private sealed class AbroWebViewClient : WebViewClient
        {
            private readonly AbroBrowserPage _page;
            private readonly BrowserTab _tab;
            private static readonly byte[] EmptyBody = Array.Empty<byte>();

            public AbroWebViewClient(AbroBrowserPage page, BrowserTab tab)
            {
                _page = page;
                _tab = tab;
            }

            public override WebResourceResponse ShouldInterceptRequest(AWebView view, IWebResourceRequest request)
            {
                string requestUrl = request?.Url?.ToString();
                if (_tab.IsBookmarks)
                {
                    if (AbroBookmarkHtmlWriter.IsEditorUrl(requestUrl))
                    {
                        WebResourceResponse bookmarks = _page.TryServeBookmarksDocument();
                        if (bookmarks != null)
                            return bookmarks;
                        return new WebResourceResponse("text/plain", "utf-8", new System.IO.MemoryStream(EmptyBody));
                    }

                    if (request?.IsForMainFrame == true)
                        return new WebResourceResponse("text/plain", "utf-8", new System.IO.MemoryStream(EmptyBody));
                }

                try
                {
                    string url = request?.Url?.ToString();
                    if (!string.IsNullOrEmpty(url)
                        && url.StartsWith(AbroBrowserSettingsModel.CustomFontInterceptUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        WebResourceResponse fontResponse = _page.TryServeCustomFont();
                        if (fontResponse != null)
                            return fontResponse;
                    }

                    string host = request?.Url?.Host;
                    if (_page.IsAdHostBlocked(host))
                    {
                        return new WebResourceResponse(
                            "text/plain",
                            "utf-8",
                            new System.IO.MemoryStream(EmptyBody));
                    }

                    if (ShouldBlockImagesForTab(_tab) && IsImageRequest(request))
                    {
                        return new WebResourceResponse(
                            "image/png",
                            "utf-8",
                            new System.IO.MemoryStream(EmptyBody));
                    }
                }
                catch
                {
                }

                return base.ShouldInterceptRequest(view, request);
            }

            public override bool ShouldOverrideUrlLoading(AWebView view, IWebResourceRequest request)
            {
                string url = request?.Url?.ToString();
                if (_tab.IsBookmarks)
                {
                    if (AbroBookmarkHtmlWriter.IsEditorUrl(url))
                        return false;

                    if (request?.IsForMainFrame == true && IsHttpOrHttps(url))
                        MainThread.BeginInvokeOnMainThread(() => _page.AddTab(url, select: true));
                    return true;
                }

                if (AbroBookmarkHtmlWriter.IsEditorUrl(url))
                {
                    MainThread.BeginInvokeOnMainThread(() => _page.AddBookmarksTab(select: true));
                    return true;
                }

                return TryOpenExternally(url);
            }

            private static bool IsHttpOrHttps(string url)
            {
                return IsHttpOrHttpsUrl(url);
            }

            public override void OnPageStarted(AWebView view, string url, global::Android.Graphics.Bitmap favicon)
            {
                base.OnPageStarted(view, url, favicon);
                _page.OnPageStarted(_tab, url);
            }

            public override void OnPageFinished(AWebView view, string url)
            {
                base.OnPageFinished(view, url);
                _page.OnPageFinished(_tab, url, view?.Title);
            }

            public override void DoUpdateVisitedHistory(AWebView view, string url, bool isReload)
            {
                base.DoUpdateVisitedHistory(view, url, isReload);
                _page.OnVisitedUrl(_tab, url);
            }

            private static bool TryOpenExternally(string url)
            {
                if (string.IsNullOrWhiteSpace(url))
                    return false;

                if (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                try
                {
                    Intent intent = url.StartsWith("intent:", StringComparison.OrdinalIgnoreCase)
                        ? Intent.ParseUri(url, IntentUriType.Scheme)
                        : new Intent(Intent.ActionView, AUri.Parse(url));
                    intent.AddFlags(ActivityFlags.NewTask);
                    Platform.AppContext.StartActivity(intent);
                }
                catch
                {
                }

                return true;
            }
        }

        private sealed class AbroWebChromeClient : WebChromeClient
        {
            private readonly AbroBrowserPage _page;
            private readonly BrowserTab _tab;

            public AbroWebChromeClient(AbroBrowserPage page, BrowserTab tab)
            {
                _page = page;
                _tab = tab;
            }

            public override void OnReceivedTitle(AWebView view, string title)
            {
                base.OnReceivedTitle(view, title);
                _page.OnTitleChanged(_tab, title);
            }

            public override bool OnCreateWindow(AWebView view, bool isDialog, bool isUserGesture, global::Android.OS.Message resultMsg)
            {
                // Capture the target URL from window.open / target=_blank, then open an Abro tab.
                try
                {
                    var transportWebView = new AWebView(view.Context);
                    transportWebView.SetWebViewClient(new NewWindowCaptureClient(_page));
                    if (resultMsg?.Obj is AWebView.WebViewTransport transport)
                    {
                        transport.WebView = transportWebView;
                        resultMsg.SendToTarget();
                        return true;
                    }
                }
                catch
                {
                }

                return false;
            }
        }

        private sealed class NewWindowCaptureClient : WebViewClient
        {
            private readonly AbroBrowserPage _page;
            private bool _opened;

            public NewWindowCaptureClient(AbroBrowserPage page)
            {
                _page = page;
            }

            public override bool ShouldOverrideUrlLoading(AWebView view, IWebResourceRequest request)
            {
                string url = request?.Url?.ToString();
                if (!_opened && !string.IsNullOrWhiteSpace(url)
                    && (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                        || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)))
                {
                    _opened = true;
                    MainThread.BeginInvokeOnMainThread(() => _page.AddTab(url, select: true));
                    try { view?.StopLoading(); } catch { }
                    return true;
                }
                return true;
            }
        }

        private bool IsLegacyBookmarksFileUrl(string url)
        {
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || !uri.IsFile)
                    return false;
                string expected = Path.GetFullPath(Path.Combine(_bookmarksDir, AbroBookmarkHtmlWriter.HtmlFileName));
                return string.Equals(Path.GetFullPath(uri.LocalPath), expected, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsHttpOrHttpsUrl(string url)
        {
            return !string.IsNullOrWhiteSpace(url)
                && (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase));
        }

        private sealed class AbroBookmarkJsBridge : Java.Lang.Object
        {
            private readonly AbroBrowserPage _page;

            public AbroBookmarkJsBridge(AbroBrowserPage page)
            {
                _page = page;
            }

            [JavascriptInterface]
            [Export("openTab")]
            public void OpenTab(string url)
            {
                string target = url?.Trim();
                if (!IsHttpOrHttpsUrl(target))
                    return;
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    _page.AddTab(target, select: true);
                });
            }

            [JavascriptInterface]
            [Export("persist")]
            public void Persist(string portableJson)
            {
                if (string.IsNullOrWhiteSpace(portableJson))
                    return;
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    try
                    {
                        IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                        if (store == null)
                            return;
                        if (store.ReplaceFromPortableJson(portableJson))
                            _page.ScheduleBookmarkSync();
                    }
                    catch
                    {
                    }
                });
            }

            [JavascriptInterface]
            [Export("exportFile")]
            public bool ExportFile()
            {
                try
                {
                    IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                    return store != null && store.TryExportPortableFile();
                }
                catch
                {
                    return false;
                }
            }

            [JavascriptInterface]
            [Export("importFile")]
            public string ImportFile()
            {
                // Return portable JSON only; the bookmarks page merges (add + shorter-name updates)
                // then persist() writes the result — same flow as linqs/_f.html.
                try
                {
                    IAbroBookmarkStoreService store = TryGetBookmarkStoreService();
                    if (store == null || string.IsNullOrWhiteSpace(store.PortableFilePath)
                        || !File.Exists(store.PortableFilePath))
                        return null;
                    return File.ReadAllText(store.PortableFilePath, Encoding.UTF8);
                }
                catch
                {
                    return null;
                }
            }
        }

        private sealed class AbroDownloadListener : Java.Lang.Object, IDownloadListener
        {
            public AbroDownloadListener(AbroBrowserPage page)
            {
            }

            public void OnDownloadStart(string url, string userAgent, string contentDisposition, string mimetype, long contentLength)
            {
                try
                {
                    IAbroDownloadService downloads = Ioc.Instance.GetService<IAbroDownloadService>();
                    if (downloads == null)
                    {
                        ShowToast("Downloads unavailable");
                        return;
                    }

                    string name = URLUtil.GuessFileName(url, contentDisposition, mimetype);
                    string cookies = null;
                    try
                    {
                        cookies = CookieManager.Instance?.GetCookie(url);
                    }
                    catch
                    {
                    }

                    long? lengthHint = contentLength > 0 ? contentLength : null;
                    AbroDownloadHistoryItemModel item = downloads.StartDownload(
                        url,
                        name,
                        userAgent,
                        cookies,
                        lengthHint);
                    ShowToast("Downloading " + (item?.FileName ?? name));
                }
                catch
                {
                    ShowToast("Download failed");
                }
            }
        }

        private sealed class AbroJsResultCallback : Java.Lang.Object, IValueCallback
        {
            private readonly Action<string> _onResult;

            public AbroJsResultCallback(Action<string> onResult)
            {
                _onResult = onResult;
            }

            public void OnReceiveValue(Java.Lang.Object value)
            {
                _onResult?.Invoke(value?.ToString());
            }
        }

        private sealed class AbroLinkLongClickListener : Java.Lang.Object, AView.IOnLongClickListener
        {
            private readonly AbroBrowserPage _page;
            private readonly AWebView _webView;

            public AbroLinkLongClickListener(AbroBrowserPage page, AWebView webView)
            {
                _page = page;
                _webView = webView;
            }

            public bool OnLongClick(AView v)
            {
                string url = ResolveHitTestLink(_webView);
                if (string.IsNullOrWhiteSpace(url))
                    return false;

                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    await _page.ShowLinkMenuAsync(url).ConfigureAwait(true);
                });
                return true;
            }
        }
    }
}
