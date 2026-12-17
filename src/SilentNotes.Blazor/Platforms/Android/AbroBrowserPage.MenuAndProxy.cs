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
        // ----- menu -----

        private async Task ShowMenuAsync()
        {
            const string ai = "AI";
            const string settings = "Settings";
            const string downloads = "Downloads";
            const string sync = "Sync";
            const string history = "History";
            const string bookmarks = "Bookmarks";
            const string addBookmark = "Add bookmark";
            const string bookyOpen = "Open from Booky";
            const string bookyAdd = "Add to Booky";
            const string passwords = "Passwords";
            const string proxy = "Proxy";
            const string blockImages = "Block images";
            const string savePdf = "Save webpage as PDF";
            const string clearCookies = "Clear cookies";
            const string clearCache = "Clear cache";
            const string openFiles = "Open files folder";
            const string readerMode = "Reader mode";
            const string translatePage = "Translate page";

            string choice = await ShowTwoColumnMenuAsync(
                "Abro",
                ai,
                settings,
                downloads,
                sync,
                history,
                bookmarks,
                addBookmark,
                bookyOpen,
                bookyAdd,
                passwords,
                proxy,
                blockImages,
                readerMode,
                translatePage,
                savePdf,
                clearCookies,
                clearCache,
                openFiles).ConfigureAwait(true);
            switch (choice)
            {
                case ai:
                    await ShowAiMenuAsync().ConfigureAwait(true);
                    break;
                case settings:
                    await ShowSettingsMenuAsync().ConfigureAwait(true);
                    break;
                case downloads:
                    await OpenSettingsPageAsync(() => new AbroDownloadsPage(), "Downloads").ConfigureAwait(true);
                    break;
                case sync:
                    await ShowSyncMenuAsync().ConfigureAwait(true);
                    break;
                case history:
                    await ShowHistoryAsync().ConfigureAwait(true);
                    break;
                case bookmarks:
                    await ShowBookmarksAsync().ConfigureAwait(true);
                    break;
                case addBookmark:
                    AddCurrentBookmark();
                    break;
                case bookyOpen:
                    await ShowBookyAsync().ConfigureAwait(true);
                    break;
                case bookyAdd:
                    AddCurrentToBooky();
                    break;
                case passwords:
                    await ShowPasswordPickerAsync().ConfigureAwait(true);
                    break;
                case proxy:
                    await ShowProxyMenuAsync().ConfigureAwait(true);
                    break;
                case blockImages:
                    await OpenSettingsPageAsync(() => new AbroBlockImagesSettingsPage(), "Block images").ConfigureAwait(true);
                    RefreshBlockImagesOnAllTabs();
                    break;
                case readerMode:
                    ToggleReaderMode();
                    break;
                case translatePage:
                    await TranslatePageAsync().ConfigureAwait(true);
                    break;
                case savePdf:
                    await OpenSettingsPageAsync(
                        () => new AbroSavedPagesPage(_pagesDir, SaveCurrentPageAsPdfAsync),
                        "Saved pages").ConfigureAwait(true);
                    break;
                case clearCookies:
                    ClearCookies();
                    break;
                case clearCache:
                    ClearCache();
                    break;
                case openFiles:
                    await OpenFilesFolderAsync().ConfigureAwait(true);
                    break;
            }
        }

        private void RefreshBlockImagesOnAllTabs()
        {
            try
            {
                foreach (BrowserTab tab in _tabs)
                {
                    ApplyBlockImagesSetting(tab);
                    InjectBlockImagesIfNeeded(tab);
                }

                if (_current?.Native != null)
                    _current.Native.Reload();
            }
            catch
            {
            }
        }

        private void ToggleReaderMode()
        {
            try
            {
                AWebView native = _current?.Native;
                if (native == null)
                {
                    ShowToast("No page loaded");
                    return;
                }

                native.EvaluateJavascript(ReaderModeToggleScript, new AbroJsResultCallback(result =>
                {
                    string state = UnwrapJsString(result);
                    if (state == "off")
                        ShowToast("Reader mode off");
                    else if (state == "on")
                        ShowToast("Reader mode on");
                    else if (state != null && state.StartsWith("err", StringComparison.Ordinal))
                        ShowToast("Reader mode failed");
                    else
                        ShowToast("No readable content found");
                }));
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }
        }

        private async Task TranslatePageAsync()
        {
            AWebView native = _current?.Native;
            if (native == null)
            {
                ShowToast("No page loaded");
                return;
            }

            string language = await DisplayActionSheetAsync(
                "Translate page into",
                "Cancel",
                null,
                "English",
                "Russian",
                "German",
                "French",
                "Spanish",
                "Italian",
                "Portuguese",
                "Ukrainian",
                "Chinese").ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(language) || language == "Cancel")
                return;

            ShowToast("Translating…");
            native.EvaluateJavascript(PageTextScript, new AbroJsResultCallback(result =>
            {
                string text = UnwrapJsString(result);
                _ = TranslatePageTextAsync(text, language);
            }));
        }

        private async Task TranslatePageTextAsync(string text, string language)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowToast("No text found on this page");
                return;
            }

            try
            {
                IAiActionService aiActionService = Ioc.Instance.GetService<IAiActionService>();
                if (aiActionService == null || !aiActionService.IsConfigured)
                {
                    ShowToast("Configure an AI provider in aNote Settings first");
                    return;
                }

                string translated = await aiActionService.RunAsync(AiTextAction.Translate, text, language).ConfigureAwait(true);
                await ShowTextResultPageAsync("Translation — " + language, translated).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }
        }

        private async Task ShowTextResultPageAsync(string title, string text)
        {
            var page = new ContentPage { BackgroundColor = Colors.Black };

            var rootGrid = new Grid { Padding = new Thickness(10) };
            rootGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            rootGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            var header = new Grid { ColumnSpacing = 8, HeightRequest = 48 };
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            var backButton = new Button
            {
                Text = "←",
                TextColor = Colors.White,
                BackgroundColor = Colors.Transparent,
                FontSize = 20,
            };
            backButton.Clicked += async (_, __) => await Navigation.PopModalAsync();

            var titleLabel = new Label
            {
                Text = title,
                TextColor = Colors.White,
                FontSize = 16,
                VerticalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.TailTruncation,
            };

            var copyButton = new Button
            {
                Text = "Copy",
                TextColor = Colors.White,
                BackgroundColor = Color.FromArgb("#2481cc"),
                FontSize = 13,
            };
            copyButton.Clicked += async (_, __) =>
            {
                try
                {
                    await Ioc.Instance.GetService<IClipboardService>().SetTextAsync(text);
                    ShowToast("Copied");
                }
                catch (Exception)
                {
                }
            };

            header.Add(backButton, 0, 0);
            header.Add(titleLabel, 1, 0);
            header.Add(copyButton, 2, 0);

            var contentLabel = new Label
            {
                Text = text,
                TextColor = Colors.White,
                FontSize = 15,
                LineBreakMode = LineBreakMode.WordWrap,
            };
            var scrollView = new ScrollView { Content = contentLabel };

            rootGrid.Add(header, 0, 0);
            rootGrid.Add(scrollView, 0, 1);
            page.Content = rootGrid;

            await Navigation.PushModalAsync(page);
        }

        private static string UnwrapJsString(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            try
            {
                if (value.Length > 1 && value[0] == '"')
                    return JsonSerializer.Deserialize<string>(value) ?? string.Empty;
            }
            catch (JsonException)
            {
            }
            return value;
        }

        private async Task SaveCurrentPageAsPdfAsync()
        {
            try
            {
                AWebView native = _current?.Native;
                if (native == null)
                {
                    ShowToast("No page loaded");
                    return;
                }

                Directory.CreateDirectory(_pagesDir);
                string title = SanitizeFileName(_current?.Title);
                if (string.IsNullOrWhiteSpace(title))
                    title = "page";
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string path = Path.Combine(_pagesDir, title + "_" + stamp + ".pdf");

                ShowToast("Saving PDF…");
                bool ok = await AbroWebViewPdfExporter.TryExportAsync(native, path).ConfigureAwait(true);
                ShowToast(ok ? ("Saved " + Path.GetFileName(path)) : "Could not save PDF");
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }
        }

        private static string SanitizeFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;
            var builder = new StringBuilder(value.Length);
            foreach (char c in value.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                    builder.Append(c);
                else if (char.IsWhiteSpace(c))
                    builder.Append('_');
                if (builder.Length >= 40)
                    break;
            }
            return builder.ToString().Trim('_');
        }

        private async Task ShowProxyMenuAsync()
        {
            SettingsModel settings = null;
            try
            {
                settings = LoadAnoteSocksSettings(migrateFromAbro: true);
            }
            catch
            {
            }

            bool enabled = settings?.Socks5Enabled == true && settings.HasSocks5Config;
            string status = settings == null || !settings.HasSocks5Config
                ? "Not configured"
                : ((enabled ? "On · " : "Off · ") + settings.Socks5Host + ":" + settings.Socks5Port);

            const string edit = "Add / edit SOCKS5…";
            const string remove = "Remove proxy";
            string toggle = enabled ? "Disable proxy" : "Enable proxy";

            string choice = await DisplayActionSheetAsync(
                "Proxy (aNote) · " + status,
                "Cancel",
                null,
                edit,
                toggle,
                remove).ConfigureAwait(true);

            switch (choice)
            {
                case edit:
                    await EditSocks5ProxyAsync().ConfigureAwait(true);
                    break;
                case var _ when choice == toggle:
                    await ToggleSocks5ProxyAsync().ConfigureAwait(true);
                    break;
                case remove:
                    await RemoveSocks5ProxyAsync().ConfigureAwait(true);
                    break;
            }
        }

        /// <summary>
        /// Loads SOCKS from aNote settings. Optionally copies a legacy Abro-only proxy once
        /// when aNote has none configured.
        /// </summary>
        private static SettingsModel LoadAnoteSocksSettings(bool migrateFromAbro)
        {
            ISettingsService anote = Ioc.Instance.GetService<ISettingsService>();
            SettingsModel settings = anote?.LoadSettingsOrDefault();
            if (settings == null)
                return null;

            if (!migrateFromAbro || settings.HasSocks5Config)
                return settings;

            try
            {
                AbroBrowserSettingsModel abro = Ioc.Instance.GetService<IAbroBrowserSettingsService>()?.LoadOrDefault();
                if (abro == null || !abro.HasSocks5Config)
                    return settings;

                settings.Socks5Host = abro.Socks5Host?.Trim() ?? string.Empty;
                settings.Socks5Port = abro.Socks5Port;
                settings.Socks5Username = abro.Socks5Username ?? string.Empty;
                settings.Socks5Password = abro.Socks5Password ?? string.Empty;
                settings.Socks5Enabled = abro.Socks5Enabled && settings.HasSocks5Config;
                anote.TrySaveSettingsToLocalDevice(settings);

                // Clear duplicate Abro copy so enable/host stay owned by aNote settings.
                abro.Socks5Enabled = false;
                abro.Socks5Host = string.Empty;
                abro.Socks5Port = 1080;
                abro.Socks5Username = string.Empty;
                abro.Socks5Password = string.Empty;
                abro.Touch();
                Ioc.Instance.GetService<IAbroBrowserSettingsService>()?.TrySave(abro);

                AnoteFileLog.Append(
                    "ytdlp",
                    "Migrated Abro SOCKS5 → aNote settings "
                    + settings.Socks5Host + ":" + settings.Socks5Port
                    + (settings.Socks5Enabled ? " (enabled)" : " (disabled)"));
            }
            catch (Exception ex)
            {
                AnoteFileLog.Append("ytdlp", "Abro→aNote SOCKS migrate failed: " + ex.Message);
            }

            return settings;
        }

        private async Task EditSocks5ProxyAsync()
        {
            try
            {
                ISettingsService service = Ioc.Instance.GetService<ISettingsService>();
                if (service == null)
                {
                    ShowToast("Settings unavailable");
                    return;
                }

                SettingsModel settings = LoadAnoteSocksSettings(migrateFromAbro: true) ?? service.LoadSettingsOrDefault();
                string host = await DisplayPromptAsync(
                    "SOCKS5 host",
                    "Saved in aNote Settings",
                    "Next",
                    "Cancel",
                    "127.0.0.1",
                    -1,
                    Keyboard.Url,
                    settings.Socks5Host ?? string.Empty).ConfigureAwait(true);
                if (host == null)
                    return;

                string portText = await DisplayPromptAsync(
                    "SOCKS5 port",
                    "Port (1–65535)",
                    "Next",
                    "Cancel",
                    "1080",
                    -1,
                    Keyboard.Numeric,
                    settings.Socks5Port > 0 ? settings.Socks5Port.ToString(CultureInfo.InvariantCulture) : "1080")
                    .ConfigureAwait(true);
                if (portText == null)
                    return;
                if (!int.TryParse(portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port)
                    || port <= 0 || port > 65535)
                {
                    ShowToast("Invalid port");
                    return;
                }

                string user = await DisplayPromptAsync(
                    "SOCKS5 username",
                    "Optional",
                    "Next",
                    "Cancel",
                    string.Empty,
                    -1,
                    Keyboard.Text,
                    settings.Socks5Username ?? string.Empty).ConfigureAwait(true);
                if (user == null)
                    return;

                string pass = await DisplayPromptAsync(
                    "SOCKS5 password",
                    "Optional",
                    "Save",
                    "Cancel",
                    string.Empty,
                    -1,
                    Keyboard.Text,
                    settings.Socks5Password ?? string.Empty).ConfigureAwait(true);
                if (pass == null)
                    return;

                settings.Socks5Host = host.Trim();
                settings.Socks5Port = port;
                settings.Socks5Username = user.Trim();
                settings.Socks5Password = pass;
                settings.Socks5Enabled = settings.HasSocks5Config;
                if (!service.TrySaveSettingsToLocalDevice(settings))
                {
                    ShowToast("Could not save proxy");
                    return;
                }

                ApplySocks5Proxy(settings);
                ShowToast(settings.Socks5Enabled
                    ? "SOCKS5 enabled: " + settings.Socks5Host + ":" + settings.Socks5Port
                    : "Proxy saved");
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }
        }

        private async Task ToggleSocks5ProxyAsync()
        {
            try
            {
                ISettingsService service = Ioc.Instance.GetService<ISettingsService>();
                if (service == null)
                {
                    ShowToast("Settings unavailable");
                    return;
                }

                SettingsModel settings = LoadAnoteSocksSettings(migrateFromAbro: true) ?? service.LoadSettingsOrDefault();
                if (!settings.HasSocks5Config)
                {
                    await EditSocks5ProxyAsync().ConfigureAwait(true);
                    return;
                }

                settings.Socks5Enabled = !settings.Socks5Enabled;
                if (!service.TrySaveSettingsToLocalDevice(settings))
                {
                    ShowToast("Could not save proxy");
                    return;
                }

                ApplySocks5Proxy(settings);
                ShowToast(settings.Socks5Enabled ? "SOCKS5 proxy enabled" : "SOCKS5 proxy disabled");
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }
        }

        private async Task RemoveSocks5ProxyAsync()
        {
            try
            {
                ISettingsService service = Ioc.Instance.GetService<ISettingsService>();
                if (service == null)
                {
                    ShowToast("Settings unavailable");
                    return;
                }

                SettingsModel settings = service.LoadSettingsOrDefault();
                settings.Socks5Enabled = false;
                settings.Socks5Host = string.Empty;
                settings.Socks5Port = 1080;
                settings.Socks5Username = string.Empty;
                settings.Socks5Password = string.Empty;
                if (!service.TrySaveSettingsToLocalDevice(settings))
                {
                    ShowToast("Could not remove proxy");
                    return;
                }

                ApplySocks5Proxy(settings);
                ShowToast("Proxy removed");
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message);
            }

            await Task.CompletedTask;
        }

        private void ApplySocks5Proxy(SettingsModel settings, bool notifyUnsupported = true)
        {
            try
            {
                if (!AndroidX.WebKit.WebViewFeature.IsFeatureSupported(AndroidX.WebKit.WebViewFeature.ProxyOverride))
                {
                    if (notifyUnsupported)
                        ShowToast("WebView proxy override not supported on this device");
                    return;
                }

                _ = WebViewSocksProxy.ApplyAsync(settings);
            }
            catch (Exception ex)
            {
                ShowToast("Proxy apply failed: " + ex.Message);
            }
        }

        private Task<string> ShowTwoColumnMenuAsync(string title, params string[] items)
        {
            var tcs = new TaskCompletionSource<string>();
            try
            {
                DismissMenuOverlay();

                var grid = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(GridLength.Star),
                        new ColumnDefinition(GridLength.Star),
                    },
                    ColumnSpacing = 8,
                    RowSpacing = 8,
                };

                for (int i = 0; i < items.Length; i++)
                {
                    string label = items[i];
                    int row = i / 2;
                    int col = i % 2;
                    if (row >= grid.RowDefinitions.Count)
                        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

                    var button = new Button
                    {
                        Text = label,
                        TextColor = Colors.White,
                        BackgroundColor = Color.FromArgb("#3a3a3c"),
                        CornerRadius = 10,
                        FontSize = 14,
                        HeightRequest = 44,
                        Padding = new Thickness(8, 0),
                        HorizontalOptions = LayoutOptions.Fill,
                    };
                    button.Clicked += (s, e) =>
                    {
                        DismissMenuOverlay();
                        tcs.TrySetResult(label);
                    };
                    grid.Add(button, col, row);
                }

                var titleLabel = new Label
                {
                    Text = title,
                    TextColor = Colors.White,
                    FontSize = 16,
                    FontAttributes = FontAttributes.Bold,
                    HorizontalOptions = LayoutOptions.Center,
                    Margin = new Thickness(0, 0, 0, 12),
                };

                var cancelButton = new Button
                {
                    Text = "Cancel",
                    TextColor = Colors.White,
                    BackgroundColor = Color.FromArgb("#2c2c2e"),
                    CornerRadius = 10,
                    HeightRequest = 44,
                    Margin = new Thickness(0, 12, 0, 0),
                };
                cancelButton.Clicked += (s, e) =>
                {
                    DismissMenuOverlay();
                    tcs.TrySetResult(null);
                };

                var panel = new Border
                {
                    StrokeThickness = 0,
                    BackgroundColor = Color.FromArgb("#1c1c1e"),
                    Padding = new Thickness(16),
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 16 },
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                    WidthRequest = 340,
                    MaximumWidthRequest = 360,
                    Content = new VerticalStackLayout
                    {
                        Spacing = 0,
                        Children = { titleLabel, grid, cancelButton },
                    },
                };

                var dimTap = new TapGestureRecognizer();
                dimTap.Tapped += (s, e) =>
                {
                    DismissMenuOverlay();
                    tcs.TrySetResult(null);
                };

                var dim = new BoxView
                {
                    Color = Color.FromRgba(0, 0, 0, 160),
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill,
                };
                dim.GestureRecognizers.Add(dimTap);

                _menuOverlay = new Border
                {
                    StrokeThickness = 0,
                    BackgroundColor = Colors.Transparent,
                    Padding = new Thickness(16),
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill,
                    Content = new Grid
                    {
                        Children = { dim, panel },
                    },
                };

                _contentHost.Add(_menuOverlay);
            }
            catch
            {
                tcs.TrySetResult(null);
            }

            return tcs.Task;
        }

        private void DismissMenuOverlay()
        {
            try
            {
                if (_menuOverlay != null)
                {
                    _contentHost.Children.Remove(_menuOverlay);
                    _menuOverlay = null;
                }
            }
            catch
            {
            }
        }

    }
}
