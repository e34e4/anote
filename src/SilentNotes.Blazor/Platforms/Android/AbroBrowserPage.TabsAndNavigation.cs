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
        // ----- tabs -----

        private BrowserTab AddTab(string url, bool select)
        {
            string target = string.IsNullOrWhiteSpace(url) ? HomeUrl : url;
            bool isBookmarks = AbroBookmarkHtmlWriter.IsEditorUrl(target) || IsLegacyBookmarksFileUrl(target);
            if (isBookmarks)
                target = AbroBookmarkHtmlWriter.EditorUrl;
            return AddTabCore(target, select, isBookmarks);
        }

        private BrowserTab AddBookmarksTab(bool select)
        {
            return AddTabCore(AbroBookmarkHtmlWriter.EditorUrl, select, isBookmarks: true);
        }

        private BrowserTab AddTabCore(string url, bool select, bool isBookmarks)
        {
            var tab = new BrowserTab
            {
                PendingUrl = url,
                Url = url,
                IsBookmarks = isBookmarks,
                View = new MauiWebView
                {
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill,
                    BackgroundColor = Colors.Black,
                    IsVisible = false,
                },
            };
            tab.View.HandlerChanged += (s, e) => ConfigureAndroidWebView(tab);
            _tabs.Add(tab);
            _webHost.Add(tab.View);

            if (select || _current == null)
                SelectTab(tab);
            else
                RebuildTabStrip();

            SaveTabs();
            return tab;
        }

        private void SelectTab(BrowserTab tab)
        {
            if (tab == null)
                return;

            _current = tab;
            foreach (BrowserTab t in _tabs)
                t.View.IsVisible = ReferenceEquals(t, tab);

            LoadPendingUrl(tab);
            _addressEntry.Text = tab.Url;
            RebuildTabStrip();
            UpdateNavigationButtons();
            SaveTabs();
        }

        private void CloseTab(BrowserTab tab)
        {
            if (tab == null)
                return;

            int index = _tabs.IndexOf(tab);
            if (index < 0)
                return;

            if (_tabs.Count == 1)
            {
                if (tab.IsBookmarks)
                {
                    _tabs.RemoveAt(index);
                    try
                    {
                        tab.Native?.StopLoading();
                        _webHost.Remove(tab.View);
                    }
                    catch
                    {
                    }

                    AddTab(HomeUrl, select: true);
                    return;
                }

                // Always keep one tab open: reset it to the home page.
                tab.PendingUrl = HomeUrl;
                tab.Url = HomeUrl;
                tab.Title = null;
                tab.Loaded = false;
                LoadPendingUrl(tab);
                _addressEntry.Text = tab.Url;
                RebuildTabStrip();
                SaveTabs();
                return;
            }

            _tabs.RemoveAt(index);
            try
            {
                tab.Native?.StopLoading();
                _webHost.Remove(tab.View);
            }
            catch
            {
            }

            if (ReferenceEquals(_current, tab))
                SelectTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
            else
            {
                RebuildTabStrip();
                SaveTabs();
            }
        }

        private void RebuildTabStrip()
        {
            _tabStrip.Children.Clear();
            foreach (BrowserTab tab in _tabs)
            {
                BrowserTab captured = tab;
                bool active = ReferenceEquals(tab, _current);

                var select = new Button
                {
                    Text = GetTabTitle(tab),
                    TextColor = active ? Colors.White : Color.FromArgb("#8e8e93"),
                    BackgroundColor = active ? Color.FromArgb("#2c2c2e") : Colors.Transparent,
                    FontSize = 13,
                    HeightRequest = 38,
                    MinimumWidthRequest = 60,
                    Padding = new Thickness(10, 0, 2, 0),
                    CornerRadius = 8,
                };
                select.Clicked += (s, e) => SelectTab(captured);

                var close = new Button
                {
                    Text = "✕",
                    TextColor = Color.FromArgb("#8e8e93"),
                    BackgroundColor = active ? Color.FromArgb("#2c2c2e") : Colors.Transparent,
                    FontSize = 12,
                    HeightRequest = 38,
                    WidthRequest = 32,
                    Padding = new Thickness(0),
                    CornerRadius = 8,
                };
                close.Clicked += (s, e) => CloseTab(captured);

                var item = new HorizontalStackLayout { Spacing = 0 };
                item.Children.Add(select);
                item.Children.Add(close);
                _tabStrip.Children.Add(item);
            }
        }

        private static string GetTabTitle(BrowserTab tab)
        {
            string text = tab.Title;
            if (string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    text = new Uri(tab.Url ?? string.Empty).Host;
                }
                catch
                {
                }
            }

            if (string.IsNullOrWhiteSpace(text))
                text = "New tab";
            return text.Length > 14 ? text.Substring(0, 13) + "…" : text;
        }

        // ----- navigation -----

        private void NavigateFromAddressBar()
        {
            string target = NormalizeAddress(_addressEntry.Text);
            if (target == null)
                return;

            HideSuggestions();
            _addressEntry.Unfocus();
            if (_current == null || _current.IsBookmarks)
            {
                AddTab(target, select: true);
                return;
            }

            _current.PendingUrl = target;
            _current.Url = target;
            _current.Loaded = false;
            LoadPendingUrl(_current);
            SaveTabs();
        }

        private static string NormalizeAddress(string input)
        {
            string text = input?.Trim();
            if (string.IsNullOrEmpty(text))
                return null;

            if (text.Contains("://") || text.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return text;
            }

            bool looksLikeHost = !text.Contains(' ') && (text.Contains('.') || text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));
            return looksLikeHost ? "https://" + text : BuildSearchUrl(text);
        }

        private static string BuildSearchUrl(string query)
        {
            try
            {
                IAbroBrowserSettingsService settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
                if (settings != null)
                    return settings.BuildSearchUrl(query);
            }
            catch
            {
            }

            return "https://duckduckgo.com/?q=" + Uri.EscapeDataString(query ?? string.Empty);
        }

        private void OnAddressTextChanged(string text)
        {
            _ = RefreshSuggestionsAsync(text);
        }

        private async Task RefreshSuggestionsAsync(string text)
        {
            int seq = Interlocked.Increment(ref _suggestSeq);
            _suggestCts?.Cancel();
            var cts = new CancellationTokenSource();
            _suggestCts = cts;

            text = text?.Trim() ?? string.Empty;
            if (text.Length < 2
                || text.Contains("://", StringComparison.Ordinal)
                || LooksLikeHost(text))
            {
                HideSuggestions();
                return;
            }

            IAbroBrowserSettingsService settings;
            try
            {
                settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
            }
            catch
            {
                HideSuggestions();
                return;
            }

            if (settings == null || !settings.SearchSuggestionsEnabled)
            {
                HideSuggestions();
                return;
            }

            try
            {
                await Task.Delay(280, cts.Token).ConfigureAwait(true);
                IReadOnlyList<string> suggestions = await settings.GetSuggestionsAsync(text, cts.Token).ConfigureAwait(true);
                if (seq != _suggestSeq || cts.IsCancellationRequested)
                    return;

                ShowSuggestions(suggestions);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (seq == _suggestSeq)
                    HideSuggestions();
            }
        }

        private void ShowSuggestions(IReadOnlyList<string> suggestions)
        {
            _suggestionsStack.Children.Clear();
            if (suggestions == null || suggestions.Count == 0)
            {
                HideSuggestions();
                return;
            }

            foreach (string suggestion in suggestions)
            {
                string captured = suggestion;
                var label = new Label
                {
                    Text = captured,
                    TextColor = Colors.White,
                    FontSize = 14,
                    Padding = new Thickness(14, 12),
                    LineBreakMode = LineBreakMode.TailTruncation,
                };
                var tap = new TapGestureRecognizer();
                tap.Tapped += (s, e) => ApplySuggestion(captured);
                label.GestureRecognizers.Add(tap);
                _suggestionsStack.Children.Add(label);
                _suggestionsStack.Children.Add(new BoxView { HeightRequest = 1, Color = Color.FromArgb("#3a3a3c") });
            }

            _suggestionsPanel.IsVisible = true;
        }

        private void HideSuggestions()
        {
            _suggestionsPanel.IsVisible = false;
            _suggestionsStack.Children.Clear();
        }

        private void ApplySuggestion(string suggestion)
        {
            HideSuggestions();
            _addressEntry.Text = suggestion;
            string target = BuildSearchUrl(suggestion);
            _addressEntry.Unfocus();
            if (_current == null || _current.IsBookmarks)
            {
                AddTab(target, select: true);
                return;
            }

            _current.PendingUrl = target;
            _current.Url = target;
            _current.Loaded = false;
            LoadPendingUrl(_current);
            SaveTabs();
        }

        private static bool LooksLikeHost(string text)
        {
            return !text.Contains(' ')
                && (text.Contains('.') || text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));
        }

        private void LoadPendingUrl(BrowserTab tab)
        {
            if (tab?.Native == null || tab.Loaded || string.IsNullOrEmpty(tab.PendingUrl))
                return;

            tab.Loaded = true;
            string url = tab.PendingUrl;
            if (tab.IsBookmarks)
            {
                url = AbroBookmarkHtmlWriter.EditorUrl;
                tab.Url = url;
            }
            tab.PendingUrl = null;
            tab.Native.LoadUrl(url);
        }

        private void GoBack()
        {
            TryGoBackInWebView();
            UpdateNavigationButtons();
        }

        private void GoForward()
        {
            try
            {
                if (_current?.Native != null && _current.Native.CanGoForward())
                    _current.Native.GoForward();
            }
            catch
            {
            }

            UpdateNavigationButtons();
        }

        private void Reload()
        {
            try
            {
                if (_current?.Native == null)
                    return;
                if (!_current.Loaded)
                    LoadPendingUrl(_current);
                else
                    _current.Native.Reload();
            }
            catch
            {
            }
        }

        private bool TryGoBackInWebView()
        {
            try
            {
                if (_current?.Native != null && _current.Native.CanGoBack())
                {
                    _current.Native.GoBack();
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private void UpdateNavigationButtons()
        {
            try
            {
                bool canBack = _current?.Native?.CanGoBack() == true;
                bool canForward = _current?.Native?.CanGoForward() == true;
                _backButton.Opacity = canBack ? 1.0 : 0.4;
                _forwardButton.Opacity = canForward ? 1.0 : 0.4;
            }
            catch
            {
            }
        }

        private void OnPageStarted(BrowserTab tab, string url)
        {
            if (string.IsNullOrEmpty(url))
                return;

            tab.Url = url;
            if (ReferenceEquals(tab, _current))
            {
                _addressEntry.Text = url;
                UpdateNavigationButtons();
            }
        }

        private void OnPageFinished(BrowserTab tab, string url, string title)
        {
            if (!string.IsNullOrEmpty(url))
                tab.Url = url;
            if (!string.IsNullOrWhiteSpace(title))
                tab.Title = title;

            AppendHistory(url, title);
            DumpCookies(url);
            SaveTabs();
            if (ReferenceEquals(tab, _current))
            {
                _addressEntry.Text = tab.Url;
                UpdateNavigationButtons();
                RefreshPasswordSuggestions();
            }

            RebuildTabStrip();
            InjectCustomFontIfNeeded(tab);
            InjectBlackModeIfNeeded(tab);
            InjectBlockImagesIfNeeded(tab);
            ApplyBlockImagesSetting(tab);
        }

        private void InjectCustomFontIfNeeded(BrowserTab tab)
        {
            try
            {
                IAbroBrowserSettingsService settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
                if (settings == null || !settings.UseCustomFont)
                    return;
                AWebView native = tab?.Native;
                if (native == null)
                    return;
                native.EvaluateJavascript(CustomFontInjectScript, null);
            }
            catch
            {
            }
        }

        private void InjectBlackModeIfNeeded(BrowserTab tab)
        {
            try
            {
                IAbroBrowserSettingsService settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
                if (settings == null)
                    return;
                string url = tab?.Url ?? tab?.PendingUrl;
                if (!settings.ShouldApplyBlackMode(url))
                    return;
                AWebView native = tab?.Native;
                if (native == null)
                    return;
                native.EvaluateJavascript(BlackModeInjectScript, null);
            }
            catch
            {
            }
        }

        private void InjectBlockImagesIfNeeded(BrowserTab tab)
        {
            try
            {
                if (!ShouldBlockImagesForTab(tab))
                    return;
                AWebView native = tab?.Native;
                if (native == null)
                    return;
                native.EvaluateJavascript(BlockImagesInjectScript, null);
            }
            catch
            {
            }
        }

        private void ApplyBlockImagesSetting(BrowserTab tab)
        {
            try
            {
                AWebView native = tab?.Native;
                if (native == null)
                    return;
                // Selective mode relies on request intercept + JS; only force WebSettings when enabled everywhere.
                bool blockEverywhere = GetBlockImagesMode() == AbroBlockImagesMode.Enable;
                native.Settings.BlockNetworkImage = blockEverywhere;
                native.Settings.LoadsImagesAutomatically = !blockEverywhere;
            }
            catch
            {
            }
        }

        private static AbroBlockImagesMode GetBlockImagesMode()
        {
            try
            {
                IAbroBrowserSettingsService settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
                return settings?.LoadOrDefault()?.BlockImagesMode ?? AbroBlockImagesMode.Disable;
            }
            catch
            {
                return AbroBlockImagesMode.Disable;
            }
        }

        private static bool ShouldBlockImagesForTab(BrowserTab tab)
        {
            try
            {
                IAbroBrowserSettingsService settings = Ioc.Instance.GetService<IAbroBrowserSettingsService>();
                string url = tab?.Url;
                if (string.IsNullOrEmpty(url))
                    url = tab?.View?.Source?.ToString();
                return settings?.ShouldApplyBlockImages(url) == true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsImageRequest(IWebResourceRequest request)
        {
            if (request == null)
                return false;
            try
            {
                string accept = null;
                if (request.RequestHeaders != null
                    && request.RequestHeaders.TryGetValue("Accept", out string header))
                    accept = header;
                if (!string.IsNullOrEmpty(accept)
                    && accept.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    return true;

                string path = request.Url?.Path;
                if (string.IsNullOrEmpty(path))
                    return false;
                string lower = path.ToLowerInvariant();
                return lower.EndsWith(".png", StringComparison.Ordinal)
                    || lower.EndsWith(".jpg", StringComparison.Ordinal)
                    || lower.EndsWith(".jpeg", StringComparison.Ordinal)
                    || lower.EndsWith(".gif", StringComparison.Ordinal)
                    || lower.EndsWith(".webp", StringComparison.Ordinal)
                    || lower.EndsWith(".svg", StringComparison.Ordinal)
                    || lower.EndsWith(".ico", StringComparison.Ordinal)
                    || lower.EndsWith(".avif", StringComparison.Ordinal)
                    || lower.EndsWith(".bmp", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private void OnTitleChanged(BrowserTab tab, string title)
        {
            if (string.IsNullOrWhiteSpace(title) || title == tab.Title)
                return;

            tab.Title = title;
            RebuildTabStrip();
        }

        private void OnVisitedUrl(BrowserTab tab, string url)
        {
            if (string.IsNullOrEmpty(url))
                return;

            tab.Url = url;
            if (ReferenceEquals(tab, _current))
            {
                _addressEntry.Text = url;
                UpdateNavigationButtons();
            }

            SaveTabs();
        }

    }
}
