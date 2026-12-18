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
    /// <summary>
    /// Downloads media with yt-dlp via the Android Python runtime (youtubedl-android libs).
    /// Official Linux yt-dlp ELFs are not used — they fail on Android with e_type / glibc errors.
    /// </summary>
    internal sealed partial class YtDlpDownloadService : IYtDlpDownloadService
    {
        private readonly IMediaToolsService _mediaTools;
        private readonly IAppContextService _appContext;
        private readonly ISettingsService _settingsService;

        public YtDlpDownloadService(
            IMediaToolsService mediaTools,
            IAppContextService appContext,
            ISettingsService settingsService = null)
        {
            _mediaTools = mediaTools ?? throw new ArgumentNullException(nameof(mediaTools));
            _appContext = appContext ?? throw new ArgumentNullException(nameof(appContext));
            _settingsService = settingsService;
        }

        /// <inheritdoc/>
        public bool IsAvailable
        {
            get
            {
                try
                {
                    global::Android.Content.Context context = _appContext.RootActivity ?? _appContext.Context;
                    if (context == null || !AnoteYtDlpRuntime.IsPythonAvailable(context))
                        return false;
                    _mediaTools.EnsureReady();
                    string script = ResolveYtDlpScript();
                    return !string.IsNullOrEmpty(script)
                        && File.Exists(script)
                        && !AnoteYtDlpRuntime.LooksLikeElf(script);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <inheritdoc/>
        public async Task<YtDlpDownloadResult> DownloadAsync(
            string url,
            YtDlpQualityChoice choice,
            IProgress<YtDlpDownloadProgress> progress = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(url))
                return Fail("URL is empty");
            if (choice == null)
                return Fail("Quality choice is required");

            global::Android.Content.Context context = _appContext.RootActivity ?? _appContext.Context;
            if (context == null)
                return Fail("No Android context for yt-dlp");

            if (!AnoteYtDlpRuntime.IsPythonAvailable(context))
            {
                return Fail(
                    "Android Python runtime missing. Rebuild/install an APK that includes youtubedl-android.");
            }

            try
            {
                await _mediaTools.EnsureInstalledAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Append("ytdlp", "EnsureInstalled failed: " + ex);
                return Fail("Could not prepare yt-dlp: " + ex.Message);
            }

            // Replace any leftover Linux ELF download with the Python script.
            string script = ResolveYtDlpScript();
            if (string.IsNullOrEmpty(script) || !File.Exists(script) || AnoteYtDlpRuntime.LooksLikeElf(script))
            {
                AnoteFileLog.Append("ytdlp", "Refreshing yt-dlp Python script (missing or Linux ELF).");
                bool ok = await _mediaTools.UpdateYtDlpAsync(cancellationToken).ConfigureAwait(false);
                script = ResolveYtDlpScript();
                if (!ok || string.IsNullOrEmpty(script) || !File.Exists(script) || AnoteYtDlpRuntime.LooksLikeElf(script))
                    return Fail("yt-dlp script not ready. Use Settings → Update yt-dlp.");
            }

            AnotePaths.EnsureDirectories();
            string outDir = AnotePaths.Down;
            try
            {
                Directory.CreateDirectory(outDir);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Append("ytdlp", "Create down dir failed: " + ex);
                return Fail("Cannot write to " + outDir + ": " + ex.Message);
            }

            string ffmpeg = AnoteYtDlpRuntime.ResolvePackagedFfmpeg(context)
                ?? ResolveFfmpegPath();
            string originalUrl = url.Trim();
            string downloadUrl = YtDlpUrlHelper.NormalizeDownloadUrl(originalUrl);
            bool directMedia = false;
            string shortOutputStem = null;
            string referer = null;

            if (YtDlpUrlHelper.IsVkUrl(originalUrl))
            {
                progress?.Report(new YtDlpDownloadProgress
                {
                    Percent = 0,
                    StatusText = "Resolving VK Video via vkvideo.ru…",
                });

                // Prefer Android HttpURLConnection (matches curl on-device); HttpClient often fails here.
                string direct = await Task.Run(
                    () => ResolveVkDirectViaJava(originalUrl),
                    cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(direct))
                {
                    direct = await YtDlpUrlHelper.TryResolveVkDirectMediaUrlAsync(originalUrl, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(direct))
                {
                    AnoteFileLog.Append("ytdlp", "VK resolved direct media (bypass sinkholed vk.com): " + Truncate(direct, 160));
                    downloadUrl = direct;
                    directMedia = true;
                    referer = "https://vkvideo.ru/";
                    shortOutputStem = YtDlpUrlHelper.TryParseVkVideoId(originalUrl, out string vid)
                        ? "vk_" + vid
                        : "vk_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    AnoteFileLog.Append("ytdlp", "VK direct resolve failed; falling back to yt-dlp extractor for " + originalUrl);
                }
            }
            else if (YtDlpUrlHelper.IsRedditUrl(originalUrl))
            {
                progress?.Report(new YtDlpDownloadProgress
                {
                    Percent = 0,
                    StatusText = YtDlpUrlHelper.IsRedditShareUrl(originalUrl)
                        ? "Resolving Reddit share link via WebView…"
                        : "Resolving Reddit media via WebView…",
                });
                string stem = "reddit_" + (ExtractRedditPostId(downloadUrl)
                    ?? ExtractRedditPostId(originalUrl)
                    ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                // v.redd.it is TLS-fingerprinted (Java/curl → 403). Resolve + download inside Chromium.
                // Share links (/s/CODE) must be resolved to /comments/{id}/ — yt-dlp has no extractor for /s/.
                RedditWebViewResult redditResult = await DownloadRedditViaWebViewAsync(
                        downloadUrl, outDir, stem, progress, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(redditResult?.SavedPath) && File.Exists(redditResult.SavedPath))
                {
                    progress?.Report(new YtDlpDownloadProgress { Percent = 100, StatusText = "Done" });
                    return new YtDlpDownloadResult
                    {
                        Success = true,
                        OutputPath = redditResult.SavedPath,
                        Message = "Saved: " + Path.GetFileName(redditResult.SavedPath),
                    };
                }

                // If WebView found a v.redd.it URL but Chromium fetch 403'd, try Java HTTP next.
                // yt-dlp's Reddit JSON API is often IP-blocked even with cookies/SOCKS.
                if (!string.IsNullOrEmpty(redditResult?.LastMediaUrl))
                {
                    progress?.Report(new YtDlpDownloadProgress
                    {
                        Percent = 0,
                        StatusText = "Downloading Reddit media…",
                    });
                    string javaSaved = await Task.Run(
                        () => TryDownloadRedditMediaCandidates(
                            redditResult.LastMediaUrl,
                            outDir,
                            stem,
                            progress,
                            cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(javaSaved) && File.Exists(javaSaved))
                    {
                        progress?.Report(new YtDlpDownloadProgress { Percent = 100, StatusText = "Done" });
                        return new YtDlpDownloadResult
                        {
                            Success = true,
                            OutputPath = javaSaved,
                            Message = "Saved: " + Path.GetFileName(javaSaved),
                        };
                    }
                }

                if (!string.IsNullOrEmpty(redditResult?.ResolvedCommentsUrl)
                    && !string.Equals(downloadUrl, redditResult.ResolvedCommentsUrl, StringComparison.OrdinalIgnoreCase))
                {
                    AnoteFileLog.Append(
                        "ytdlp",
                        "Reddit share resolved to " + redditResult.ResolvedCommentsUrl + " for yt-dlp fallback");
                    downloadUrl = redditResult.ResolvedCommentsUrl;
                }
                else if (YtDlpUrlHelper.IsRedditShareUrl(downloadUrl))
                {
                    AnoteFileLog.Append(
                        "ytdlp",
                        "Reddit share link did not resolve to a comments URL; yt-dlp [generic] will likely 403");
                }

                // yt-dlp's Reddit JSON API is blocked for this IP/proxy even with cookies —
                // falling through only wastes time and shows a misleading "API blocked" error.
                AnoteFileLog.Append(
                    "ytdlp",
                    "Reddit WebView download failed; skipping yt-dlp (JSON API blocked on this network)");
                return Fail(
                    "Could not capture Reddit video from the page"
                    + HintForFailure(originalUrl, "unable to access the Reddit API"));
            }
            else if (!string.Equals(downloadUrl, originalUrl, StringComparison.Ordinal))
            {
                AnoteFileLog.Append("ytdlp", "URL rewritten: " + originalUrl + " → " + downloadUrl);
            }

            // Progressive CDN URLs: download with Java HttpURLConnection. yt-dlp's Python
            // resolver often fails DNS on okcdn / some CDNs even when Java/curl succeed.
            if (directMedia
                && !string.IsNullOrEmpty(shortOutputStem)
                && LooksLikeProgressiveMediaUrl(downloadUrl))
            {
                progress?.Report(new YtDlpDownloadProgress
                {
                    Percent = 0,
                    StatusText = "Downloading media…",
                });
                string saved = await Task.Run(
                    () => DownloadDirectViaJava(
                        downloadUrl,
                        outDir,
                        shortOutputStem,
                        referer ?? "https://vkvideo.ru/",
                        progress,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(saved) && File.Exists(saved))
                {
                    progress?.Report(new YtDlpDownloadProgress { Percent = 100, StatusText = "Done" });
                    return new YtDlpDownloadResult
                    {
                        Success = true,
                        OutputPath = saved,
                        Message = "Saved: " + Path.GetFileName(saved),
                    };
                }

                AnoteFileLog.Append("ytdlp", "Java direct download failed; falling back to yt-dlp for " + Truncate(downloadUrl, 120));
            }

            var args = new List<string>(choice.BuildArguments(outDir, ffmpeg));
            if (directMedia && !string.IsNullOrEmpty(shortOutputStem))
            {
                // Generic CDN URLs make %(title)/%(id) enormous → ENAMETOOLONG on Android.
                SetOutputTemplate(args, Path.Combine(outDir, shortOutputStem + ".%(ext)s"));
                // Single progressive/HLS URL — do not require separate video+audio formats.
                SetFormatSelector(args, "b/best");
            }

            AppendCommonArgs(args, downloadUrl, originalUrl, directMedia, referer, out string cookiesPath);

            progress?.Report(new YtDlpDownloadProgress { Percent = 0, StatusText = "Starting yt-dlp…" });

            try
            {
                AnoteYtDlpRuntime.EnsureReady(context);
                var runtimeProgress = new Progress<(double? Percent, string Status)>(p =>
                {
                    progress?.Report(new YtDlpDownloadProgress
                    {
                        Percent = p.Percent,
                        StatusText = p.Status,
                    });
                });

                (int code, string output, string lastPath) = await AnoteYtDlpRuntime.RunAsync(
                    context, script, args, runtimeProgress, cancellationToken).ConfigureAwait(false);

                TryDelete(cookiesPath);

                if (cancellationToken.IsCancellationRequested)
                    return Fail("Cancelled");

                if (code != 0)
                {
                    string detail = Truncate(output, 2000);
                    AnoteFileLog.Append("ytdlp", "exit=" + code + " url=" + url + "\n" + detail);
                    return Fail(string.IsNullOrWhiteSpace(detail)
                        ? "yt-dlp failed (exit " + code + ")"
                        : "yt-dlp failed: " + FirstUsefulLine(detail) + HintForFailure(originalUrl, detail));
                }

                string path = lastPath;
                if (string.IsNullOrEmpty(path))
                    path = TryFindNewestFile(outDir);

                progress?.Report(new YtDlpDownloadProgress { Percent = 100, StatusText = "Done" });
                return new YtDlpDownloadResult
                {
                    Success = true,
                    OutputPath = path,
                    Message = string.IsNullOrEmpty(path)
                        ? "Downloaded to " + outDir
                        : "Saved: " + Path.GetFileName(path),
                };
            }
            catch (OperationCanceledException)
            {
                TryDelete(cookiesPath);
                return Fail("Cancelled");
            }
            catch (Exception ex)
            {
                TryDelete(cookiesPath);
                AnoteFileLog.Append("ytdlp", "Download exception for " + url + ": " + ex);
                return Fail(ex.Message);
            }
        }

        private static bool LooksLikeProgressiveMediaUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                return false;
            string path = uri.AbsolutePath ?? string.Empty;
            if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
                return false;
            string host = uri.Host ?? string.Empty;
            return host.IndexOf("okcdn.ru", StringComparison.OrdinalIgnoreCase) >= 0
                || host.IndexOf("vkvd", StringComparison.OrdinalIgnoreCase) >= 0
                || host.IndexOf("v.redd.it", StringComparison.OrdinalIgnoreCase) >= 0
                || host.IndexOf("packaged-media.redd.it", StringComparison.OrdinalIgnoreCase) >= 0
                || path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                || url.IndexOf("type=1", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string DownloadDirectViaJava(
            string mediaUrl,
            string outDir,
            string stem,
            string referer,
            IProgress<YtDlpDownloadProgress> progress,
            CancellationToken cancellationToken)
        {
            HttpURLConnection conn = null;
            string partPath = null;
            try
            {
                var endpoint = new URL(mediaUrl);
                conn = (HttpURLConnection)endpoint.OpenConnection();
                conn.RequestMethod = "GET";
                conn.ConnectTimeout = 20000;
                conn.ReadTimeout = 120000;
                conn.InstanceFollowRedirects = true;
                conn.SetRequestProperty("User-Agent", YtDlpUrlHelper.BrowserUserAgent);
                if (!string.IsNullOrEmpty(referer))
                    conn.SetRequestProperty("Referer", referer);
                if (!string.IsNullOrEmpty(referer)
                    && referer.IndexOf("reddit.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    conn.SetRequestProperty("Origin", "https://www.reddit.com");
                    try
                    {
                        string cookies = ACookieManager.Instance?.GetCookie("https://www.reddit.com/");
                        if (string.IsNullOrEmpty(cookies))
                            cookies = ACookieManager.Instance?.GetCookie(referer);
                        if (!string.IsNullOrEmpty(cookies))
                            conn.SetRequestProperty("Cookie", cookies);
                    }
                    catch (Exception)
                    {
                    }
                }

                conn.SetRequestProperty("Accept", "*/*");
                conn.SetRequestProperty("Accept-Language", "en-US,en;q=0.9,ru;q=0.8");

                int code = (int)conn.ResponseCode;
                if (code < 200 || code >= 300)
                {
                    AnoteFileLog.Append("ytdlp", "Java direct HTTP " + code + " for " + Truncate(mediaUrl, 120));
                    return null;
                }

                string ext = GuessMediaExtension(conn.ContentType, mediaUrl);
                string finalPath = Path.Combine(outDir, stem + ext);
                partPath = finalPath + ".part";
                long total = -1;
                try { total = conn.ContentLengthLong; } catch (Exception) { try { total = conn.ContentLength; } catch (Exception) { } }

                using (Stream input = conn.InputStream)
                using (FileStream output = File.Create(partPath))
                {
                    byte[] buf = new byte[64 * 1024];
                    long written = 0;
                    int n;
                    int lastPct = -1;
                    while ((n = input.Read(buf, 0, buf.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buf, 0, n);
                        written += n;
                        if (total > 0)
                        {
                            int pct = (int)Math.Min(99, (written * 100) / total);
                            if (pct != lastPct && pct % 5 == 0)
                            {
                                lastPct = pct;
                                progress?.Report(new YtDlpDownloadProgress
                                {
                                    Percent = pct,
                                    StatusText = "Downloading… " + pct + "%",
                                });
                            }
                        }
                    }
                }

                if (File.Exists(finalPath))
                    File.Delete(finalPath);
                File.Move(partPath, finalPath);
                AnoteFileLog.Append("ytdlp", "Java direct saved " + finalPath + " (" + new FileInfo(finalPath).Length + " bytes)");
                return finalPath;
            }
            catch (OperationCanceledException)
            {
                TryDelete(partPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDelete(partPath);
                AnoteFileLog.Append("ytdlp", "Java direct download error: " + ex.Message);
                return null;
            }
            finally
            {
                try { conn?.Disconnect(); } catch (Exception) { }
            }
        }

        private static string GuessMediaExtension(string contentType, string url)
        {
            if (!string.IsNullOrEmpty(contentType))
            {
                string ct = contentType.ToLowerInvariant();
                if (ct.Contains("webm"))
                    return ".webm";
                if (ct.Contains("mp4") || ct.Contains("m4v"))
                    return ".mp4";
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                string path = uri.AbsolutePath ?? string.Empty;
                if (path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
                    return ".webm";
                if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    return ".mp4";
            }

            return ".mp4";
        }

        /// <summary>
        /// Light URL cleanup / Vimeo player rewrite. Prefer <see cref="YtDlpUrlHelper.NormalizeDownloadUrl"/>.
        /// </summary>
        internal static string NormalizeDownloadUrl(string url) => YtDlpUrlHelper.NormalizeDownloadUrl(url);

        private void AppendCommonArgs(
            List<string> args,
            string downloadUrl,
            string originalUrl,
            bool directMedia,
            string referer,
            out string cookiesPath)
        {
            cookiesPath = null;
            args.Add("--user-agent");
            args.Add(YtDlpUrlHelper.BrowserUserAgent);

            SettingsModel settings = null;
            try
            {
                settings = _settingsService?.LoadSettingsOrDefault();
            }
            catch (Exception)
            {
            }

            if (settings != null && settings.Socks5Enabled && settings.HasSocks5Config)
            {
                if (!YtDlpUrlHelper.TryProbeSocks5Tcp(settings.Socks5Host, settings.Socks5Port))
                {
                    AnoteFileLog.Append(
                        "ytdlp",
                        "SOCKS5 proxy unreachable (connection refused): "
                        + settings.Socks5Host + ":" + settings.Socks5Port
                        + " — skipping --proxy for this run");
                }
                else
                {
                    string proxy = YtDlpUrlHelper.BuildSocks5ProxyArgument(
                        settings.Socks5Host,
                        settings.Socks5Port,
                        settings.Socks5Username,
                        settings.Socks5Password);
                    if (!string.IsNullOrEmpty(proxy))
                    {
                        args.Add("--proxy");
                        args.Add(proxy);
                        AnoteFileLog.Append("ytdlp", "Using SOCKS5 proxy " + settings.Socks5Host + ":" + settings.Socks5Port);
                    }
                }
            }

            bool needCookies = !directMedia && (
                YtDlpUrlHelper.IsRedditUrl(originalUrl)
                || YtDlpUrlHelper.IsVimeoUrl(originalUrl)
                || YtDlpUrlHelper.IsVkUrl(originalUrl));

            if (needCookies)
            {
                cookiesPath = TryWriteWebViewCookiesFile(originalUrl);
                if (!string.IsNullOrEmpty(cookiesPath) && File.Exists(cookiesPath))
                {
                    args.Add("--cookies");
                    args.Add(cookiesPath);
                    AnoteFileLog.Append("ytdlp", "Attached WebView cookies for " + HostOf(originalUrl));
                }
                else if (YtDlpUrlHelper.IsRedditUrl(originalUrl) || YtDlpUrlHelper.IsVimeoUrl(originalUrl))
                {
                    AnoteFileLog.Append(
                        "ytdlp",
                        "No WebView cookies for " + HostOf(originalUrl)
                        + " — open the site once in Abro browser (logged in if needed), then retry.");
                }
            }

            if (!string.IsNullOrEmpty(referer))
            {
                args.Add("--referer");
                args.Add(referer);
            }
            else if (YtDlpUrlHelper.IsVimeoUrl(originalUrl) || YtDlpUrlHelper.IsVimeoUrl(downloadUrl))
            {
                args.Add("--referer");
                args.Add("https://vimeo.com/");
            }

            args.Add(downloadUrl);
        }

        private static void SetOutputTemplate(List<string> args, string template)
        {
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (string.Equals(args[i], "-o", StringComparison.Ordinal)
                    || string.Equals(args[i], "--output", StringComparison.Ordinal))
                {
                    args[i + 1] = template;
                    return;
                }
            }

            args.Insert(0, template);
            args.Insert(0, "-o");
        }

        private static void SetFormatSelector(List<string> args, string format)
        {
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (string.Equals(args[i], "-f", StringComparison.Ordinal)
                    || string.Equals(args[i], "--format", StringComparison.Ordinal))
                {
                    args[i + 1] = format;
                    return;
                }
            }

            args.Add("-f");
            args.Add(format);
        }
    }
}
