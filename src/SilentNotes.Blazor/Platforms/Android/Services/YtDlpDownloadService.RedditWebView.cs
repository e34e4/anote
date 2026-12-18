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

        private sealed class RedditMediaBridge : Java.Lang.Object
        {
            private readonly string _destPath;
            private readonly IProgress<YtDlpDownloadProgress> _progress;
            private readonly System.Action<string> _onSaved;
            private readonly System.Action<string> _onFail;
            private System.Action<string> _onMediaUrl;
            private readonly object _gate = new object();
            private FileStream _stream;
            private long _written;
            private long _total;
            private bool _closed;

            public RedditMediaBridge(
                string destPath,
                IProgress<YtDlpDownloadProgress> progress,
                System.Action<string> onSaved,
                System.Action<string> onFail)
            {
                _destPath = destPath;
                _progress = progress;
                _onSaved = onSaved;
                _onFail = onFail;
            }

            public void SetMediaHandler(System.Action<string> onMediaUrl) => _onMediaUrl = onMediaUrl;

            [global::Android.Webkit.JavascriptInterface]
            [Java.Interop.Export("onMedia")]
            public void OnMedia(string url)
            {
                try { _onMediaUrl?.Invoke(url); } catch (Exception) { }
            }

            [global::Android.Webkit.JavascriptInterface]
            [Java.Interop.Export("begin")]
            public void Begin(string path, long totalBytes)
            {
                lock (_gate)
                {
                    try
                    {
                        TryDelete(_destPath);
                        TryDelete(_destPath + ".part");
                        _stream = File.Create(_destPath + ".part");
                        _written = 0;
                        _total = totalBytes;
                        _closed = false;
                        AnoteFileLog.Append("ytdlp", "Reddit Chromium fetch begin total=" + totalBytes);
                    }
                    catch (Exception ex)
                    {
                        _onFail?.Invoke(ex.Message);
                    }
                }
            }

            [global::Android.Webkit.JavascriptInterface]
            [Java.Interop.Export("chunk")]
            public void Chunk(string base64)
            {
                lock (_gate)
                {
                    if (_stream == null || _closed || string.IsNullOrEmpty(base64))
                        return;
                    try
                    {
                        byte[] data = Convert.FromBase64String(base64);
                        _stream.Write(data, 0, data.Length);
                        _written += data.Length;
                        if (_total > 0)
                        {
                            int pct = (int)Math.Min(99, (_written * 100) / _total);
                            if (pct % 5 == 0)
                            {
                                _progress?.Report(new YtDlpDownloadProgress
                                {
                                    Percent = pct,
                                    StatusText = "Downloading… " + pct + "%",
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        CloseStream();
                        _onFail?.Invoke(ex.Message);
                    }
                }
            }

            [global::Android.Webkit.JavascriptInterface]
            [Java.Interop.Export("end")]
            public void End()
            {
                lock (_gate)
                {
                    try
                    {
                        if (_stream == null)
                        {
                            _onFail?.Invoke("no stream");
                            return;
                        }

                        _stream.Flush();
                        CloseStream();
                        string part = _destPath + ".part";
                        if (!File.Exists(part) || new FileInfo(part).Length < 1000)
                        {
                            TryDelete(part);
                            _onFail?.Invoke("empty file");
                            return;
                        }

                        if (File.Exists(_destPath))
                            File.Delete(_destPath);
                        File.Move(part, _destPath);
                        AnoteFileLog.Append(
                            "ytdlp",
                            "Reddit Chromium saved " + _destPath + " (" + new FileInfo(_destPath).Length + " bytes)");
                        _onSaved?.Invoke(_destPath);
                    }
                    catch (Exception ex)
                    {
                        CloseStream();
                        _onFail?.Invoke(ex.Message);
                    }
                }
            }

            [global::Android.Webkit.JavascriptInterface]
            [Java.Interop.Export("fail")]
            public void Fail(string message)
            {
                lock (_gate)
                {
                    CloseStream();
                    TryDelete(_destPath + ".part");
                    _onFail?.Invoke(message ?? "fail");
                }
            }

            private void CloseStream()
            {
                if (_closed)
                    return;
                _closed = true;
                try { _stream?.Dispose(); } catch (Exception) { }
                _stream = null;
            }
        }

        private sealed class RedditResolveWebViewClient : WebViewClient
        {
            private readonly AWebView _webView;
            private readonly string _pageUrl;
            private readonly bool _startedFromShare;
            private string _postId;
            private readonly System.Action<string> _onPicked;
            private readonly System.Action _onFatal;
            private bool _mediaArmed;
            private bool _pickStarted;
            private bool _fetchStarted;
            private bool _debounceScheduled;
            private bool _shareReloadScheduled;
            private string _bestUrl;
            private int _bestRank = -1;
            private int _extractAttempts;
            // Media often starts before OnPageFinished arms — keep early CDN hits.
            private readonly System.Collections.Generic.List<string> _preArmHits =
                new System.Collections.Generic.List<string>();

            /// <summary>Comments permalink discovered after a <c>/s/</c> share redirect (for yt-dlp).</summary>
            public string ResolvedCommentsUrl { get; private set; }

            /// <summary>Last accepted media CDN URL (for Java download after Chromium 403).</summary>
            public string LastPickedMediaUrl { get; private set; }

            /// <summary>Best candidate seen so far (even if <see cref="FinishPick"/> has not run yet).</summary>
            public string BestMediaUrl => !string.IsNullOrEmpty(LastPickedMediaUrl) ? LastPickedMediaUrl : _bestUrl;

            // Prefer post video URLs (v.redd.it / packaged-media). Filter out preview/thumb noise.
            // Returns newline-separated candidates (first is best guess).
            private const string ExtractJs =
                "(function(){"
                + "try{"
                + "var out=[],seen={};"
                + "function isMedia(u){"
                + "return /v\\.redd\\.it/i.test(u)||/packaged-media\\.redd\\.it/i.test(u)"
                + "||/\\.(m3u8|mpd|mp4)([?#]|$)/i.test(u);}"
                + "function add(u){if(!u)return;u=String(u).replace(/\\\\u0026/g,'&').replace(/\\\\\\//g,'/').replace(/&amp;/g,'&');"
                + "if(!isMedia(u))return; if(seen[u])return;seen[u]=1;out.push(u);}"
                + "function addJsonBlob(raw){if(!raw)return; try{"
                + "var s=typeof raw==='string'?raw:JSON.stringify(raw);"
                + "var m=s.match(/https:\\/\\/[^\\\"\\s]+/g)||[];"
                + "m.forEach(function(x){add(x.replace(/\\\\u0026/g,'&'));});"
                + "}catch(e){}}"
                + "function walk(node){if(!node)return;"
                + "try{if(node.currentSrc)add(node.currentSrc);if(node.src)add(node.src);"
                + "if(node.getAttribute){add(node.getAttribute('src'));add(node.getAttribute('data-hls-url'));"
                + "add(node.getAttribute('data-mpd-url'));"
                + "addJsonBlob(node.getAttribute('packaged-media-json'));"
                + "addJsonBlob(node.getAttribute('data-packaged-media-json'));}}"
                + "catch(e){} try{if(node.shadowRoot)walk(node.shadowRoot);}catch(e){}"
                + "var ch=node.children||node.childNodes; if(ch){for(var i=0;i<ch.length;i++)walk(ch[i]);}}"
                + "var html=document.documentElement?document.documentElement.outerHTML:'';"
                + "var m;"
                + "m=html.match(/\"fallback_url\"\\s*:\\s*\"(https:[^\"]+)\"/g)||[];"
                + "m.forEach(function(x){var y=x.match(/\"(https:[^\"]+)\"/);if(y)add(y[1]);});"
                + "m=html.match(/\"(?:dash_url|hls_url)\"\\s*:\\s*\"(https:[^\"]+)\"/g)||[];"
                + "m.forEach(function(x){var y=x.match(/\"(https:[^\"]+)\"/);if(y)add(y[1]);});"
                + "m=html.match(/https:\\/\\/v\\.redd\\.it\\/[A-Za-z0-9]+\\/(?:DASH_\\d+\\.mp4|HLSPlaylist\\.m3u8|DASHPlaylist\\.mpd)[^\\\"\\s]*/g)||[];"
                + "m.forEach(add);"
                + "m=html.match(/https:\\/\\/packaged-media\\.redd\\.it\\/[^\\\"\\s]+/g)||[];"
                + "m.forEach(add);"
                + "m=html.match(/v\\.redd\\.it\\/([A-Za-z0-9]+)/g)||[];"
                + "m.forEach(function(x){var id=x.split('/')[1];if(id)add('https://v.redd.it/'+id+'/DASH_720.mp4?source=fallback');});"
                + "var metas=document.querySelectorAll('meta[property=\"og:video\"],meta[property=\"og:video:url\"],meta[property=\"og:video:secure_url\"],meta[name=\"twitter:player:stream\"]');"
                + "for(var i=0;i<metas.length;i++)add(metas[i].content);"
                + "document.querySelectorAll('shreddit-player,shreddit-player-2,video,source').forEach(walk);"
                + "walk(document.body);"
                + "try{performance.getEntriesByType('resource').forEach(function(e){if(e&&e.name)add(e.name);});}catch(e){}"
                + "return out.join('\\n');"
                + "}catch(e){return '';}"
                + "})()";

            private const string FetchJsonJs =
                "(function(){"
                + "try{"
                + "var id=document.location.pathname.match(/comments\\/([a-z0-9]+)/i);"
                + "id=id?id[1]:'';"
                + "if(!id) return;"
                + "var urls=["
                + "'https://www.reddit.com/comments/'+id+'.json',"
                + "document.location.origin+document.location.pathname.replace(/\\/$/,'')+'.json',"
                + "'https://old.reddit.com/comments/'+id+'.json',"
                + "'https://old.reddit.com'+document.location.pathname.replace(/\\/$/,'')+'.json'"
                + "];"
                + "function pick(rv){if(!rv)return'';return rv.fallback_url||rv.dash_url||rv.hls_url||'';}"
                + "function dig(j){"
                + "try{"
                + "var d=j[0].data.children[0].data;"
                + "if(d.id&&id&&d.id!==id&&d.name!=='t3_'+id) return '';"
                + "var rv=(d.secure_media&&d.secure_media.reddit_video)||(d.media&&d.media.reddit_video);"
                + "if(!rv&&d.crosspost_parent_list&&d.crosspost_parent_list[0]){"
                + "var c=d.crosspost_parent_list[0];"
                + "rv=(c.secure_media&&c.secure_media.reddit_video)||(c.media&&c.media.reddit_video);"
                + "}"
                + "return pick(rv)||'';"
                + "}catch(e){return '';}"
                + "}"
                + "function emit(u){if(u&&window.AnoteRedditPick) window.AnoteRedditPick(u);}"
                + "function go(i){"
                + "if(i>=urls.length){tryOldHtml();return;}"
                + "fetch(urls[i],{credentials:'include',headers:{'Accept':'application/json'}})"
                + ".then(function(r){return r.ok?r.json():Promise.reject(r.status);})"
                + ".then(function(j){var u=dig(j); if(u) emit(u); else go(i+1);})"
                + ".catch(function(){go(i+1);});"
                + "}"
                // HTML fallback when JSON API is IP-blocked (common even with SOCKS).
                + "function tryOldHtml(){"
                + "var pages=["
                + "'https://old.reddit.com'+document.location.pathname,"
                + "'https://old.reddit.com/comments/'+id+'/',"
                + "document.location.href"
                + "];"
                + "function gh(i){"
                + "if(i>=pages.length)return;"
                + "fetch(pages[i],{credentials:'include',headers:{'Accept':'text/html'}})"
                + ".then(function(r){return r.ok?r.text():Promise.reject(r.status);})"
                + ".then(function(t){"
                + "var m=t.match(/\"fallback_url\"\\s*:\\s*\"(https:[^\"]+)\"/);"
                + "if(m){emit(m[1].replace(/\\\\u0026/g,'&').replace(/\\\\\\//g,'/'));return;}"
                + "m=t.match(/https:\\/\\/v\\.redd\\.it\\/[A-Za-z0-9]+\\/DASH_\\d+\\.mp4[^\\\"\\s]*/);"
                + "if(m){emit(m[0]);return;}"
                + "m=t.match(/v\\.redd\\.it\\/([A-Za-z0-9]+)/);"
                + "if(m){emit('https://v.redd.it/'+m[1]+'/DASH_720.mp4?source=fallback');return;}"
                + "gh(i+1);"
                + "}).catch(function(){gh(i+1);});"
                + "}"
                + "gh(0);"
                + "}"
                + "go(0);"
                + "}catch(e){}"
                + "})()";

            public RedditResolveWebViewClient(
                AWebView webView,
                string pageUrl,
                string postId,
                System.Action<string> onPicked,
                System.Action onFatal)
            {
                _webView = webView;
                _pageUrl = pageUrl;
                _postId = postId ?? string.Empty;
                _startedFromShare = YtDlpUrlHelper.IsRedditShareUrl(pageUrl);
                _onPicked = onPicked;
                _onFatal = onFatal;
            }

            private void RememberCommentsUrl(string url)
            {
                if (!YtDlpUrlHelper.TryExtractRedditPostId(url, out string id))
                    return;
                if (string.IsNullOrEmpty(_postId))
                    _postId = id;
                ResolvedCommentsUrl ??= YtDlpUrlHelper.BuildRedditCommentsUrl(id);
                if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri)
                    && (uri.Host ?? string.Empty).EndsWith("reddit.com", StringComparison.OrdinalIgnoreCase))
                {
                    // Prefer the full /r/sub/comments/id/… form when available.
                    string path = uri.AbsolutePath ?? string.Empty;
                    if (path.IndexOf("/comments/", StringComparison.OrdinalIgnoreCase) >= 0)
                        ResolvedCommentsUrl = "https://www.reddit.com" + path.TrimEnd('/') + "/";
                }
            }

            public void StartChromiumFetch(string mediaUrl)
            {
                if (_fetchStarted || _webView == null || string.IsNullOrEmpty(mediaUrl))
                    return;

                // JavascriptInterface callbacks run on JavaBridge — EvaluateJavascript needs main.
                if (Looper.MyLooper() != Looper.MainLooper)
                {
                    new Handler(Looper.MainLooper).Post(() => StartChromiumFetch(mediaUrl));
                    return;
                }

                if (_fetchStarted || _webView == null)
                    return;
                _fetchStarted = true;
                string escaped = mediaUrl.Replace("\\", "\\\\").Replace("'", "\\'");
                // v.redd.it uses ACAO:* → credentials must be omit. packaged-media often needs cookies.
                bool packaged = mediaUrl.IndexOf("packaged-media.redd.it", StringComparison.OrdinalIgnoreCase) >= 0;
                string primaryCreds = packaged ? "include" : "omit";
                string fallbackCreds = packaged ? "omit" : "include";
                string js =
                    "(async function(){"
                    + "try{"
                    + "var url='" + escaped + "';"
                    + "function b64(u8){var s='';for(var i=0;i<u8.length;i++)s+=String.fromCharCode(u8[i]);return btoa(s);}"
                    + "function get(c){return fetch(url,{credentials:c,mode:'cors',headers:{"
                    + "'Referer':'https://www.reddit.com/','Origin':'https://www.reddit.com','Accept':'*/*'}});}"
                    + "var r=null;"
                    + "try{r=await get('" + primaryCreds + "');}catch(e1){r=null;}"
                    + "if(!r||!r.ok){try{r=await get('" + fallbackCreds + "');}catch(e2){r=null;}}"
                    + "if(!r||!r.ok){AnoteReddit.fail('HTTP '+(r&&r.status?r.status:'fetch'));return;}"
                    + "var total=Number(r.headers.get('content-length')||0);"
                    + "AnoteReddit.begin('', total);"
                    + "var reader=r.body.getReader();"
                    + "while(true){var n=await reader.read();if(n.done)break;AnoteReddit.chunk(b64(n.value));}"
                    + "AnoteReddit.end();"
                    + "}catch(e){AnoteReddit.fail(String(e&&e.message?e.message:e));}"
                    + "})();";
                try
                {
                    AnoteFileLog.Append("ytdlp", "Reddit Chromium fetch start " + Truncate(mediaUrl, 120));
                    _webView.EvaluateJavascript(js, null);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Append("ytdlp", "Reddit Chromium fetch inject failed: " + ex.Message);
                    _onFatal?.Invoke();
                }
            }

            /// <summary>Force-complete pick using the best URL seen so far (timeout recovery).</summary>
            public void ForceFinishPick()
            {
                FinishPick();
            }

            public override WebResourceResponse ShouldInterceptRequest(AWebView view, IWebResourceRequest request)
            {
                try { OfferCandidate(request?.Url?.ToString(), fromJson: false); }
                catch (Exception) { }
                return base.ShouldInterceptRequest(view, request);
            }

            public override void OnLoadResource(AWebView view, string url)
            {
                base.OnLoadResource(view, url);
                OfferCandidate(url, fromJson: false);
            }

            public override void OnPageStarted(AWebView view, string url, global::Android.Graphics.Bitmap favicon)
            {
                base.OnPageStarted(view, url, favicon);
                // Arm as soon as we land on the comments URL so early CDN hits are kept.
                if (_pickStarted || view == null || _mediaArmed)
                    return;
                string current = url ?? string.Empty;
                RememberCommentsUrl(current);
                if (IsTargetPostUrl(current))
                    ArmMedia(view, current);
            }

            public override void OnPageFinished(AWebView view, string url)
            {
                base.OnPageFinished(view, url);
                if (_pickStarted || view == null)
                    return;

                string current = url ?? string.Empty;
                RememberCommentsUrl(current);

                if (!IsTargetPostUrl(current))
                {
                    bool onShare = YtDlpUrlHelper.IsRedditShareUrl(current)
                        || (_startedFromShare && current.IndexOf("/comments/", StringComparison.OrdinalIgnoreCase) < 0);

                    if (onShare)
                    {
                        // Share links redirect to /comments/{id}/ in Chromium — wait; do NOT
                        // reload the /s/ URL (that fights the redirect and never arms media).
                        AnoteFileLog.Append(
                            "ytdlp",
                            "Reddit share redirect pending (" + Truncate(current, 80) + ")");
                        if (!_shareReloadScheduled)
                        {
                            _shareReloadScheduled = true;
                            new Handler(Looper.MainLooper).PostDelayed(() =>
                            {
                                if (_pickStarted || _mediaArmed || view == null)
                                    return;
                                try
                                {
                                    string now = view.Url ?? string.Empty;
                                    RememberCommentsUrl(now);
                                    if (IsTargetPostUrl(now))
                                    {
                                        OnPageFinished(view, now);
                                        return;
                                    }

                                    // Still stuck on /s/ — ask JS for final location once.
                                    view.EvaluateJavascript(
                                        "(function(){return document.location.href;})()",
                                        new RedditJsCallback(result =>
                                        {
                                            string href = UnwrapJsString(result);
                                            RememberCommentsUrl(href);
                                            if (!string.IsNullOrEmpty(href) && IsTargetPostUrl(href))
                                            {
                                                try { view.LoadUrl(href); } catch (Exception) { }
                                            }
                                        }));
                                }
                                catch (Exception)
                                {
                                }
                            }, 2500);
                        }

                        return;
                    }

                    // Redirected away from the post (login/challenge) — try hard navigation once.
                    // Never reload a share URL here.
                    if (!string.IsNullOrEmpty(_pageUrl)
                        && !YtDlpUrlHelper.IsRedditShareUrl(_pageUrl)
                        && current.IndexOf("/comments/", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        AnoteFileLog.Append("ytdlp", "Reddit not on post yet (" + Truncate(current, 80) + "); reloading target");
                        new Handler(Looper.MainLooper).PostDelayed(() =>
                        {
                            if (_pickStarted || view == null || _mediaArmed)
                                return;
                            try { view.LoadUrl(_pageUrl); } catch (Exception) { }
                        }, 900);
                    }

                    return;
                }

                ArmMedia(view, current);
            }

            private void ArmMedia(AWebView view, string current)
            {
                if (_mediaArmed || _pickStarted || view == null)
                    return;

                _mediaArmed = true;
                AnoteFileLog.Append(
                    "ytdlp",
                    "Reddit media armed for post"
                    + (string.IsNullOrEmpty(_postId) ? string.Empty : " id=" + _postId)
                    + (string.IsNullOrEmpty(ResolvedCommentsUrl) ? string.Empty : " @ " + ResolvedCommentsUrl)
                    + " preArm=" + _preArmHits.Count);
                try
                {
                    view.EvaluateJavascript(
                        "window.AnoteRedditPick=function(u){if(u){AnoteReddit&&AnoteReddit.onMedia&&AnoteReddit.onMedia(u);}};",
                        null);
                }
                catch (Exception) { }

                // Replay CDN hits that arrived before arming.
                if (_preArmHits.Count > 0)
                {
                    string[] early = _preArmHits.ToArray();
                    _preArmHits.Clear();
                    foreach (string hit in early)
                        OfferCandidate(hit, fromJson: false);
                }

                ScheduleForcePlayScan(view, 400);
                ScheduleForcePlayScan(view, 1500);
                ScheduleForcePlayScan(view, 3500);
                ScheduleForcePlayScan(view, 8000);
                ScheduleExtract(view, 700);
                ScheduleExtract(view, 2000);
                ScheduleExtract(view, 4500);
                ScheduleExtract(view, 9000);
                new Handler(Looper.MainLooper).PostDelayed(() =>
                {
                    if (_pickStarted || view == null)
                        return;
                    try { view.EvaluateJavascript(FetchJsonJs, null); } catch (Exception) { }
                }, 900);
                new Handler(Looper.MainLooper).PostDelayed(() =>
                {
                    if (_pickStarted || view == null)
                        return;
                    try { view.EvaluateJavascript(FetchJsonJs, null); } catch (Exception) { }
                }, 5000);
            }

            private const string ForcePlayScanJs =
                "(function(){"
                + "try{"
                + "function poke(el){try{"
                + "if(!el)return;"
                + "if(el.tagName==='VIDEO'){el.muted=true;el.playsInline=true;el.play();return;}"
                + "el.click&&el.click();"
                + "var v=el.querySelector&&el.querySelector('video');"
                + "if(v){v.muted=true;v.playsInline=true;v.play();}"
                + "if(el.shadowRoot){var sv=el.shadowRoot.querySelector('video');"
                + "if(sv){sv.muted=true;sv.play();} var btn=el.shadowRoot.querySelector('button,[role=button],.play-button');"
                + "if(btn&&btn.click)btn.click();}"
                + "}catch(e){}}"
                + "document.querySelectorAll('video,shreddit-player,shreddit-player-2,[data-testid*=play]').forEach(poke);"
                + "var hits=[];"
                + "performance.getEntriesByType('resource').forEach(function(e){"
                + "if(e&&e.name&&(e.name.indexOf('v.redd.it')>=0||e.name.indexOf('packaged-media.redd.it')>=0||e.name.indexOf('.m3u8')>=0||e.name.indexOf('.mpd')>=0)) hits.push(e.name);"
                + "});"
                + "return hits.join('\\n');"
                + "}catch(e){return '';}"
                + "})()";

            private void ScheduleForcePlayScan(AWebView view, int delayMs)
            {
                new Handler(Looper.MainLooper).PostDelayed(() =>
                {
                    if (_pickStarted || view == null || !_mediaArmed)
                        return;
                    try
                    {
                        view.EvaluateJavascript(ForcePlayScanJs, new RedditJsCallback(result =>
                        {
                            string text = UnwrapJsString(result);
                            if (string.IsNullOrWhiteSpace(text))
                                return;
                            foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                OfferCandidate(line, fromJson: false, fromPage: true);
                        }));
                    }
                    catch (Exception ex)
                    {
                        AnoteFileLog.Append("ytdlp", "Reddit force-play scan failed: " + ex.Message);
                    }
                }, delayMs);
            }

            private bool IsTargetPostUrl(string url)
            {
                if (string.IsNullOrEmpty(url)
                    || url.IndexOf("/comments/", StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
                if (string.IsNullOrEmpty(_postId))
                    return true;
                return url.IndexOf("/comments/" + _postId, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            private void ScheduleExtract(AWebView view, int delayMs)
            {
                new Handler(Looper.MainLooper).PostDelayed(() =>
                {
                    if (_pickStarted || view == null || !_mediaArmed)
                        return;
                    _extractAttempts++;
                    try
                    {
                        view.EvaluateJavascript(ExtractJs, new RedditJsCallback(result =>
                        {
                            string media = UnwrapJsString(result);
                            if (string.IsNullOrWhiteSpace(media))
                            {
                                if (_extractAttempts == 1 || _extractAttempts == 4)
                                {
                                    AnoteFileLog.Append(
                                        "ytdlp",
                                        "Reddit JS extract empty (attempt " + _extractAttempts + ")");
                                }

                                return;
                            }

                            string[] lines = media.Split(
                                '\n',
                                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            AnoteFileLog.Append(
                                "ytdlp",
                                "Reddit JS extract hits=" + lines.Length
                                + " attempt=" + _extractAttempts
                                + " sample=" + Truncate(lines[0], 120));
                            int accepted = 0;
                            foreach (string line in lines)
                            {
                                int before = _bestRank;
                                OfferCandidate(line, fromJson: false, fromPage: true);
                                if (_bestRank > before)
                                    accepted++;
                            }

                            if (accepted == 0 && lines.Length > 0)
                            {
                                AnoteFileLog.Append(
                                    "ytdlp",
                                    "Reddit extract produced no accepted media; raw0="
                                    + Truncate(lines[0], 160));
                                // Last resort: take first URL that merely looks like media.
                                foreach (string line in lines)
                                {
                                    if (!IsRedditMediaUrl(line))
                                        continue;
                                    _bestUrl = PreferProgressiveRedditUrl(line);
                                    _bestRank = Math.Max(_bestRank, 1);
                                    AnoteFileLog.Append(
                                        "ytdlp",
                                        "Reddit force-candidate " + Truncate(_bestUrl, 140));
                                    FinishPick();
                                    break;
                                }
                            }
                            else if (!_pickStarted && !string.IsNullOrEmpty(_bestUrl))
                            {
                                FinishPick();
                            }
                        }));
                    }
                    catch (Exception ex)
                    {
                        AnoteFileLog.Append("ytdlp", "Reddit JS extract failed: " + ex.Message);
                    }
                }, delayMs);
            }

            public override void OnReceivedError(
                AWebView view,
                IWebResourceRequest request,
                WebResourceError error)
            {
                base.OnReceivedError(view, request, error);
                if (request?.IsForMainFrame == true && _mediaArmed && !_pickStarted)
                {
                    AnoteFileLog.Append("ytdlp", "Reddit WebView main-frame error: " + error?.Description);
                    _onFatal?.Invoke();
                }
            }

            public void OfferCandidate(string rawUrl, bool fromJson = false, bool fromPage = false)
            {
                if (_pickStarted || string.IsNullOrEmpty(rawUrl) || !IsRedditMediaUrl(rawUrl))
                    return;

                // Buffer CDN hits that race ahead of OnPageFinished arming.
                if (!_mediaArmed)
                {
                    if (_preArmHits.Count < 32
                        && !_preArmHits.Contains(rawUrl, StringComparer.OrdinalIgnoreCase))
                        _preArmHits.Add(rawUrl);
                    return;
                }

                string url = PreferProgressiveRedditUrl(rawUrl);
                // We no longer warm the homepage, so packaged-media on an armed comments page
                // is almost always this post's player (modern shreddit often has no v.redd.it).
                // Still prefer JSON / page-extract over incidental network prefetch.
                bool packaged = url.IndexOf("packaged-media.redd.it", StringComparison.OrdinalIgnoreCase) >= 0;
                if (packaged && !fromJson && !fromPage)
                {
                    // Keep as low-priority network candidate; do not drop.
                }

                int rank = RankRedditMediaUrl(url);
                if (rank < 0)
                    return;

                // Post JSON / in-page scrape is more trustworthy than raw network prefetch.
                if (fromJson)
                    rank += 100;
                else if (fromPage)
                    rank += 40;

                if (rank > _bestRank)
                {
                    _bestRank = rank;
                    _bestUrl = url;
                    AnoteFileLog.Append(
                        "ytdlp",
                        "Reddit candidate rank=" + rank
                        + (fromJson ? " json" : fromPage ? " page" : " net")
                        + " " + Truncate(url, 140));
                }

                // Trusted sources: pick immediately. Else short debounce.
                if (fromJson || fromPage || rank >= 150)
                {
                    FinishPick();
                    return;
                }

                if (!_debounceScheduled)
                {
                    _debounceScheduled = true;
                    new Handler(Looper.MainLooper).PostDelayed(FinishPick, 1200);
                }
            }

            private void FinishPick()
            {
                if (_pickStarted)
                    return;
                if (string.IsNullOrEmpty(_bestUrl))
                    return;
                _pickStarted = true;
                LastPickedMediaUrl = _bestUrl;
                try { ACookieManager.Instance?.Flush(); } catch (Exception) { }
                _onPicked?.Invoke(_bestUrl);
            }

            private static bool IsRedditMediaUrl(string url)
            {
                if (string.IsNullOrEmpty(url))
                    return false;
                if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    return false;
                // Exclude preview thumbnails, icons, styles, scripts
                if (url.IndexOf("/preview.", StringComparison.OrdinalIgnoreCase) >= 0
                    || url.IndexOf("/avatar", StringComparison.OrdinalIgnoreCase) >= 0
                    || url.IndexOf("/styles/", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;

                return url.IndexOf("v.redd.it", StringComparison.OrdinalIgnoreCase) >= 0
                    || url.IndexOf("packaged-media.redd.it", StringComparison.OrdinalIgnoreCase) >= 0
                    || url.IndexOf("reddit.com/media", StringComparison.OrdinalIgnoreCase) >= 0
                    || (url.IndexOf("redd.it", StringComparison.OrdinalIgnoreCase) >= 0
                        && (url.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0
                            || url.IndexOf(".mpd", StringComparison.OrdinalIgnoreCase) >= 0
                            || url.IndexOf(".mp4", StringComparison.OrdinalIgnoreCase) >= 0));
            }

            private static string UnwrapJsString(string result)
            {
                if (string.IsNullOrWhiteSpace(result) || result == "null" || result == "\"\"")
                    return null;
                result = result.Trim();
                if (result.Length >= 2 && result[0] == '"' && result[^1] == '"')
                {
                    try
                    {
                        return System.Text.Json.JsonSerializer.Deserialize<string>(result);
                    }
                    catch (Exception)
                    {
                        return result.Substring(1, result.Length - 2);
                    }
                }

                return result;
            }
        }

        private sealed class RedditJsCallback : Java.Lang.Object, IValueCallback
        {
            private readonly System.Action<string> _onResult;

            public RedditJsCallback(System.Action<string> onResult)
            {
                _onResult = onResult;
            }

            public void OnReceiveValue(Java.Lang.Object value)
            {
                _onResult?.Invoke(value?.ToString());
            }
        }
    }
}
