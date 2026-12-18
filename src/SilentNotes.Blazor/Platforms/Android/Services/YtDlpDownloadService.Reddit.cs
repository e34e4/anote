// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using Java.Net;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using File = System.IO.File;
using HttpURLConnection = Java.Net.HttpURLConnection;
using AWebView = Android.Webkit.WebView;
using ACookieManager = Android.Webkit.CookieManager;
using OperationCanceledException = System.OperationCanceledException;

namespace SilentNotes.Platforms.Services
{
    internal sealed partial class YtDlpDownloadService
    {

        private static string ExtractRedditPostId(string url)
        {
            return YtDlpUrlHelper.TryExtractRedditPostId(url, out string id) ? id : null;
        }

        private sealed class RedditWebViewResult
        {
            public string SavedPath { get; init; }
            public string ResolvedCommentsUrl { get; init; }
            public string LastMediaUrl { get; init; }
        }

        /// <summary>
        /// Try progressive v.redd.it qualities via Java HttpURLConnection (Chromium fetch often 403s).
        /// </summary>
        private static string TryDownloadRedditMediaCandidates(
            string mediaUrl,
            string outDir,
            string stem,
            IProgress<YtDlpDownloadProgress> progress,
            CancellationToken cancellationToken)
        {
            foreach (string candidate in ExpandRedditMediaCandidates(mediaUrl))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AnoteFileLog.Append("ytdlp", "Reddit Java try " + Truncate(candidate, 140));
                string saved = DownloadDirectViaJava(
                    candidate,
                    outDir,
                    stem,
                    "https://www.reddit.com/",
                    progress,
                    cancellationToken);
                if (!string.IsNullOrEmpty(saved) && File.Exists(saved))
                    return saved;
            }

            return null;
        }

        private static System.Collections.Generic.List<string> ExpandRedditMediaCandidates(string mediaUrl)
        {
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new System.Collections.Generic.List<string>();
            void Add(string u)
            {
                if (!string.IsNullOrWhiteSpace(u) && seen.Add(u))
                    list.Add(u);
            }

            string progressive = PreferProgressiveRedditUrl(mediaUrl);
            Add(progressive);
            Add(mediaUrl);

            // Derive v.redd.it id and try common progressive ladders (720→240).
            string id = null;
            int idx = (progressive ?? mediaUrl ?? string.Empty)
                .IndexOf("v.redd.it/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string rest = (progressive ?? mediaUrl).Substring(idx + "v.redd.it/".Length);
                id = rest.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
            }

            if (!string.IsNullOrEmpty(id))
            {
                foreach (string q in new[] { "720", "480", "360", "240", "96" })
                    Add("https://v.redd.it/" + id + "/DASH_" + q + ".mp4?source=fallback");
            }

            return list;
        }

        /// <summary>
        /// Resolve VK media with Java HttpURLConnection — more reliable on-device than .NET HttpClient.
        /// </summary>
        private static string ResolveVkDirectViaJava(string url)
        {
            if (!YtDlpUrlHelper.TryParseVkVideoId(url, out string videoId))
                return null;

            HttpURLConnection conn = null;
            try
            {
                var endpoint = new URL("https://vkvideo.ru/al_video.php");
                conn = (HttpURLConnection)endpoint.OpenConnection();
                conn.RequestMethod = "POST";
                conn.ConnectTimeout = 15000;
                conn.ReadTimeout = 20000;
                conn.DoInput = true;
                conn.DoOutput = true;
                conn.InstanceFollowRedirects = true;
                conn.SetRequestProperty("User-Agent", YtDlpUrlHelper.BrowserUserAgent);
                conn.SetRequestProperty("Referer", "https://vkvideo.ru/");
                conn.SetRequestProperty("Origin", "https://vkvideo.ru/");
                conn.SetRequestProperty("X-Requested-With", "XMLHttpRequest");
                conn.SetRequestProperty("Accept", "*/*");
                conn.SetRequestProperty("Content-Type", "application/x-www-form-urlencoded");
                conn.SetRequestProperty("Accept-Language", "en-US,en;q=0.9,ru;q=0.8");

                byte[] bodyBytes = Encoding.ASCII.GetBytes("al=1&act=show&video=" + Uri.EscapeDataString(videoId));
                using (var os = conn.OutputStream)
                    os.Write(bodyBytes, 0, bodyBytes.Length);

                int code = (int)conn.ResponseCode;
                Stream stream = code >= 400 ? conn.ErrorStream : conn.InputStream;
                if (stream == null)
                {
                    AnoteFileLog.Append("ytdlp", "VK Java HTTP empty stream, code=" + code);
                    return null;
                }

                byte[] raw;
                using (stream)
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[8192];
                    int n;
                    while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                        ms.Write(buf, 0, n);
                    raw = ms.ToArray();
                }

                AnoteFileLog.Append("ytdlp", "VK Java HTTP code=" + code + " bytes=" + raw.Length);
                string text = YtDlpUrlHelper.DecodeVkBody(raw);
                string media = YtDlpUrlHelper.PickBestVkSource(text);
                if (media == null)
                {
                    try
                    {
                        media = YtDlpUrlHelper.PickBestVkSource(Encoding.GetEncoding(1251).GetString(raw));
                    }
                    catch (Exception)
                    {
                    }
                }

                return media;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Append("ytdlp", "VK Java resolve error: " + ex.Message);
                return null;
            }
            finally
            {
                try { conn?.Disconnect(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Resolve + download Reddit media inside Chromium. v.redd.it is TLS-fingerprinted
        /// (Java/curl → 403); packaged-media.redd.it often works with Java. Prefers packaged-media,
        /// otherwise streams the file through an in-page fetch into a JS bridge.
        /// Also follows <c>/s/</c> share redirects to a comments permalink for yt-dlp fallback.
        /// </summary>
        private async Task<RedditWebViewResult> DownloadRedditViaWebViewAsync(
            string url,
            string outDir,
            string stem,
            IProgress<YtDlpDownloadProgress> progress,
            CancellationToken cancellationToken)
        {
            Activity activity = _appContext.RootActivity;
            if (activity == null || activity.IsFinishing)
            {
                AnoteFileLog.Append("ytdlp", "Reddit WebView resolve skipped (no activity)");
                return null;
            }

            string pageUrl = BuildRedditPageUrl(url);
            string postId = ExtractRedditPostId(url);
            string destPath = Path.Combine(outDir, stem + ".mp4");
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            AWebView webView = null;
            ViewGroup host = null;
            RedditMediaBridge bridge = null;
            RedditResolveWebViewClient client = null;

            // Match Abro: process-wide WebView SOCKS (via local forwarder when auth is set).
            // Must finish before LoadUrl or CDN requests bypass the proxy.
            try
            {
                await WebViewSocksProxy.ApplyFromSettingsAsync(_settingsService).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Append("ytdlp", "Reddit WebView SOCKS prepare failed: " + ex.Message);
            }

            void Start()
            {
                try
                {
                    ACookieManager.Instance?.SetAcceptCookie(true);
                    webView = new AWebView(activity);
                    webView.Settings.JavaScriptEnabled = true;
                    webView.Settings.DomStorageEnabled = true;
                    webView.Settings.DatabaseEnabled = true;
                    webView.Settings.MediaPlaybackRequiresUserGesture = false;
                    webView.Settings.LoadWithOverviewMode = true;
                    webView.Settings.UseWideViewPort = true;
                    webView.Settings.UserAgentString = YtDlpUrlHelper.BrowserUserAgent;
                    ACookieManager.Instance?.SetAcceptThirdPartyCookies(webView, true);

                    host = activity.FindViewById(global::Android.Resource.Id.Content) as ViewGroup;
                    if (host != null)
                    {
                        float density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
                        // Near-full viewport — shreddit often refuses to start media in tiny/invisible views.
                        int w = host.Width > 0 ? Math.Max(host.Width - (int)(16 * density), (int)(360 * density))
                            : (int)(360 * density);
                        int h = host.Height > 0 ? Math.Max(host.Height / 2, (int)(520 * density))
                            : (int)(520 * density);
                        var lp = new FrameLayout.LayoutParams(w, h)
                        {
                            Gravity = GravityFlags.Bottom | GravityFlags.End,
                            RightMargin = (int)(8 * density),
                            BottomMargin = (int)(8 * density),
                        };
                        webView.Alpha = 0.92f;
                        webView.Visibility = ViewStates.Visible;
                        host.AddView(webView, lp);
                    }

                    bridge = new RedditMediaBridge(
                        destPath,
                        progress,
                        savedPath => tcs.TrySetResult(savedPath),
                        err =>
                        {
                            AnoteFileLog.Append("ytdlp", "Reddit bridge fail: " + err);
                            // Do not fail the whole attempt yet — Java retry runs below / after timeout.
                            string media = client?.LastPickedMediaUrl;
                            if (string.IsNullOrEmpty(media))
                                return;
                            Task.Run(() =>
                            {
                                string saved = TryDownloadRedditMediaCandidates(
                                    media, outDir, stem, progress, cancellationToken);
                                if (!string.IsNullOrEmpty(saved))
                                    tcs.TrySetResult(saved);
                                // else leave TCS unset so timeout / outer Java pass can finish
                            }, cancellationToken);
                        });
                    webView.AddJavascriptInterface(bridge, "AnoteReddit");
                    client = new RedditResolveWebViewClient(
                        webView,
                        pageUrl,
                        postId,
                        mediaUrl =>
                        {
                            AnoteFileLog.Append("ytdlp", "Reddit picked media: " + Truncate(mediaUrl, 160));
                            // Video is already playing in this WebView — Chromium fetch has cookies/TLS.
                            // Java HttpURLConnection often 403s on v.redd.it / packaged-media.
                            activity.RunOnUiThread(() =>
                            {
                                client?.StartChromiumFetch(mediaUrl);
                                // Parallel Java attempt as backup (may win on packaged-media).
                                Task.Run(() =>
                                {
                                    string saved = TryDownloadRedditMediaCandidates(
                                        mediaUrl, outDir, stem, progress, cancellationToken);
                                    if (!string.IsNullOrEmpty(saved))
                                        tcs.TrySetResult(saved);
                                    else
                                        AnoteFileLog.Append("ytdlp", "Reddit Java download failed (Chromium may still save)");
                                }, cancellationToken);
                            });
                        },
                        () => { /* keep waiting for Java retries / timeout */ });
                    bridge.SetMediaHandler(u => client?.OfferCandidate(u, fromJson: true));
                    webView.SetWebViewClient(client);
                    // Load the post directly — homepage warm-up was grabbing feed videos
                    // (same wrong packaged-media URL for every download).
                    AnoteFileLog.Append("ytdlp", "Reddit WebView loading post " + pageUrl);
                    webView.LoadUrl(pageUrl);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Append("ytdlp", "Reddit WebView start failed: " + ex.Message);
                    tcs.TrySetResult(null);
                }
            }

            if (Looper.MyLooper() == Looper.MainLooper)
                Start();
            else
                activity.RunOnUiThread(Start);

            try
            {
                Task finished = await Task.WhenAny(tcs.Task, Task.Delay(90000, cancellationToken))
                    .ConfigureAwait(false);
                string saved = null;
                if (finished != tcs.Task)
                {
                    string best = client?.BestMediaUrl;
                    AnoteFileLog.Append(
                        "ytdlp",
                        "Reddit WebView download timed out best="
                        + (string.IsNullOrEmpty(best) ? "(none)" : Truncate(best, 140)));
                    // Last chance: force-pick + Java if we saw a URL but never finished saving.
                    if (!string.IsNullOrEmpty(best))
                    {
                        try
                        {
                            activity.RunOnUiThread(() => client?.ForceFinishPick());
                        }
                        catch (Exception)
                        {
                        }

                        saved = await Task.Run(
                            () => TryDownloadRedditMediaCandidates(
                                best, outDir, stem, progress, cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    saved = await tcs.Task.ConfigureAwait(false);
                }

                return new RedditWebViewResult
                {
                    SavedPath = saved,
                    ResolvedCommentsUrl = client?.ResolvedCommentsUrl,
                    LastMediaUrl = client?.BestMediaUrl,
                };
            }
            catch (OperationCanceledException)
            {
                return new RedditWebViewResult
                {
                    ResolvedCommentsUrl = client?.ResolvedCommentsUrl,
                    LastMediaUrl = client?.LastPickedMediaUrl,
                };
            }
            finally
            {
                try
                {
                    activity.RunOnUiThread(() =>
                    {
                        try
                        {
                            webView?.StopLoading();
                            host?.RemoveView(webView);
                            webView?.Destroy();
                        }
                        catch (Exception)
                        {
                        }
                    });
                }
                catch (Exception)
                {
                }
            }
        }

        private static string BuildRedditPageUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                return url;

            string path = uri.AbsolutePath ?? string.Empty;
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(0, path.Length - 5);

            return "https://www.reddit.com" + path + uri.Query;
        }

        private static string PreferProgressiveRedditUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
                return url;

            if (url.IndexOf("v.redd.it/", StringComparison.OrdinalIgnoreCase) < 0)
                return url;

            // Playlists and CMAF variants → stable progressive DASH MP4 (what Abro plays).
            if (url.IndexOf("DASHPlaylist.mpd", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("HLSPlaylist.m3u8", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("/DASHPlaylist", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("CMAF_", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int idx = url.IndexOf("v.redd.it/", StringComparison.OrdinalIgnoreCase);
                string rest = url.Substring(idx + "v.redd.it/".Length);
                string id = rest.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
                if (!string.IsNullOrEmpty(id))
                    return "https://v.redd.it/" + id + "/DASH_720.mp4?source=fallback";
            }

            return url;
        }

        private static int RankRedditMediaUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
                return -1;
            if (url.IndexOf("DASH_AUDIO", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("/audio", StringComparison.OrdinalIgnoreCase) >= 0)
                return -1;
            if (url.IndexOf("packaged-media.redd.it", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (url.IndexOf("1080", StringComparison.OrdinalIgnoreCase) >= 0) return 90;
                if (url.IndexOf("854", StringComparison.OrdinalIgnoreCase) >= 0
                    || url.IndexOf("720", StringComparison.OrdinalIgnoreCase) >= 0) return 80;
                return 70;
            }

            if (url.IndexOf("v.redd.it", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (url.IndexOf("DASH_1080", StringComparison.OrdinalIgnoreCase) >= 0) return 60;
                if (url.IndexOf("DASH_720", StringComparison.OrdinalIgnoreCase) >= 0) return 50;
                if (url.IndexOf("DASH_480", StringComparison.OrdinalIgnoreCase) >= 0) return 40;
                if (url.IndexOf("DASH_360", StringComparison.OrdinalIgnoreCase) >= 0) return 30;
                return 20;
            }

            if (url.IndexOf(".mp4", StringComparison.OrdinalIgnoreCase) >= 0)
                return 35;
            if (url.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf(".mpd", StringComparison.OrdinalIgnoreCase) >= 0)
                return 25;

            return 10;
        }
    }
}
