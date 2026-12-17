// Copyright © 2024 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.Provider;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Views.Accessibility;
using Android.Views.InputMethods;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Models;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;
using SilentNotes.ViewModels;
using SilentNotes.Workers;
using RouteNames = SilentNotes.RouteNames;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using Uri = Android.Net.Uri;


namespace SilentNotes.Platforms
{
    public partial class FloatingButtonAccessibilityService
    {
        /// <summary>
        /// Toggles the popup grid menu containing buttons for all aNote tabs and the Keyboard Switcher.
        /// </summary>
        internal void ToggleMenuOverlay()
        {
            if (_menuOverlayView != null)
                HideMenuOverlay();
            else
                ShowMenuOverlay();
        }

        internal void ShowMenuOverlay()
        {
            if (_menuOverlayView != null || _windowManager == null)
                return;

            try
            {
                float density = Resources.DisplayMetrics.Density;
                int screenW = Resources.DisplayMetrics.WidthPixels;
                int screenH = Resources.DisplayMetrics.HeightPixels;
                ILanguageService language = GetServiceProvider()?.GetService<ILanguageService>();

                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                int defaultWidth = (int)Math.Min(screenW * 0.90f, 340 * density);
                int defaultHeight = Math.Max((int)(240 * density), screenH / 2);
                int minWidth = (int)(200 * density);
                int minHeight = (int)(160 * density);

                int winWidth = Math.Clamp(preferences.GetInt(PreferenceKeyMenuWidth, defaultWidth), minWidth, screenW);
                int winHeight = Math.Clamp(preferences.GetInt(PreferenceKeyMenuHeight, defaultHeight), minHeight, screenH);
                int defaultX = Math.Max(0, (screenW - winWidth) / 2);
                int defaultY = Math.Max(0, (screenH - winHeight) / 2);
                int winX = Math.Clamp(preferences.GetInt(PreferenceKeyMenuX, defaultX), 0, Math.Max(0, screenW - minWidth / 2));
                int winY = Math.Clamp(preferences.GetInt(PreferenceKeyMenuY, defaultY), 0, Math.Max(0, screenH - minHeight / 2));

                var card = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical,
                    Clickable = true,
                };
                int cardPad = (int)(10 * density);
                card.SetPadding(cardPad, cardPad, cardPad, (int)(6 * density));

                var cardBg = new GradientDrawable();
                cardBg.SetColor(Color.ParseColor("#F2101010"));
                cardBg.SetCornerRadius(16 * density);
                cardBg.SetStroke((int)(1.5f * density), Color.ParseColor("#38BDF8"));
                card.Background = cardBg;

                // Header row (draggable): Title + optional Apps/Float controls + Reset Size + Close
                var headerRow = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                };
                headerRow.SetGravity(GravityFlags.CenterVertical);
                headerRow.SetPadding((int)(4 * density), (int)(2 * density), (int)(4 * density), (int)(6 * density));
                int btnPad = (int)(6 * density);

                if (_menuShowingApps)
                {
                    var backBtn = new TextView(this)
                    {
                        Text = "←",
                        TextSize = 16f,
                        Gravity = GravityFlags.Center,
                    };
                    backBtn.SetTextColor(Color.ParseColor("#38BDF8"));
                    backBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                    backBtn.Click += (s, e) =>
                    {
                        _menuShowingApps = false;
                        RebuildMenuOverlay();
                    };
                    headerRow.AddView(backBtn);
                }

                var titleView = new TextView(this)
                {
                    Text = _menuShowingApps ? "Apps" : "⠿ aNote Quick Menu",
                    TextSize = 13.5f,
                };
                titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                titleView.SetTextColor(Color.White);
                headerRow.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                if (_menuShowingApps)
                {
                    var floatBtn = new TextView(this)
                    {
                        Text = _menuLaunchAsFloating ? "🪟 On" : "🪟",
                        TextSize = 12f,
                        Gravity = GravityFlags.Center,
                    };
                    floatBtn.SetTextColor(Color.ParseColor(_menuLaunchAsFloating ? "#38BDF8" : "#BDBDBD"));
                    floatBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                    floatBtn.Click += (s, e) =>
                    {
                        _menuLaunchAsFloating = !_menuLaunchAsFloating;
                        RebuildMenuOverlay();
                    };
                    headerRow.AddView(floatBtn);
                }

                var halfBtn = new TextView(this)
                {
                    Text = "½",
                    TextSize = 12f,
                    Gravity = GravityFlags.Center,
                };
                halfBtn.SetTextColor(Color.ParseColor("#38BDF8"));
                halfBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                halfBtn.Click += (s, e) => ResetMenuToHalfScreen(defaultWidth, defaultHeight, screenW, screenH);
                headerRow.AddView(halfBtn);

                var closeBtn = new TextView(this)
                {
                    Text = "✕",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                closeBtn.SetTextColor(Color.ParseColor("#BDBDBD"));
                closeBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                closeBtn.Click += (s, e) => HideMenuOverlay();
                headerRow.AddView(closeBtn);

                headerRow.SetOnTouchListener(new MenuDragTouchListener(this));
                card.AddView(headerRow);

                var scrollView = new global::Android.Widget.ScrollView(this)
                {
                    FillViewport = true,
                };

                if (_menuShowingApps)
                {
                    PopulateAppsList(scrollView, density);
                }
                else
                {
                    PopulateMainMenuGrid(scrollView, language, density);
                }

                card.AddView(scrollView, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, 0, 1f));

                // Bottom resize bar: vertical drag bar + bottom-right 2D corner grip
                var footerRow = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                };
                footerRow.SetGravity(GravityFlags.CenterVertical);
                footerRow.SetPadding(0, (int)(4 * density), 0, 0);

                var bottomResizePill = new TextView(this)
                {
                    Text = "═══",
                    TextSize = 11f,
                    Gravity = GravityFlags.Center,
                };
                bottomResizePill.SetTextColor(Color.ParseColor("#757575"));
                bottomResizePill.SetOnTouchListener(new MenuResizeTouchListener(this, resizeWidth: false, resizeHeight: true, minWidth, minHeight, screenW, screenH));
                footerRow.AddView(bottomResizePill, new LinearLayout.LayoutParams(0, (int)(22 * density), 1f));

                var cornerGrip = new TextView(this)
                {
                    Text = "◢",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                cornerGrip.SetTextColor(Color.ParseColor("#38BDF8"));
                cornerGrip.SetPadding((int)(8 * density), 0, (int)(4 * density), 0);
                cornerGrip.SetOnTouchListener(new MenuResizeTouchListener(this, resizeWidth: true, resizeHeight: true, minWidth, minHeight, screenW, screenH));
                footerRow.AddView(cornerGrip, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, (int)(22 * density)));

                card.AddView(footerRow, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                _menuLayoutParams = new WindowManagerLayoutParams(
                    winWidth,
                    winHeight,
                    WindowManagerTypes.AccessibilityOverlay,
                    WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal,
                    Format.Translucent)
                {
                    Gravity = GravityFlags.Top | GravityFlags.Start,
                    X = winX,
                    Y = winY,
                };

                _menuOverlayView = card;
                _windowManager.AddView(_menuOverlayView, _menuLayoutParams);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show floating menu overlay: " + ex);
                _menuOverlayView = null;
                _menuLayoutParams = null;
            }
        }

        private void ResetMenuToHalfScreen(int defaultWidth, int defaultHeight, int screenW, int screenH)
        {
            if (_menuOverlayView == null || _menuLayoutParams == null || _windowManager == null)
                return;

            _menuLayoutParams.Width = defaultWidth;
            _menuLayoutParams.Height = defaultHeight;
            _menuLayoutParams.X = Math.Max(0, (screenW - defaultWidth) / 2);
            _menuLayoutParams.Y = Math.Max(0, (screenH - defaultHeight) / 2);
            try
            {
                _windowManager.UpdateViewLayout(_menuOverlayView, _menuLayoutParams);
                SaveMenuBounds();
            }
            catch (Exception)
            {
            }
        }

        private void SaveMenuBounds()
        {
            if (_menuLayoutParams == null)
                return;
            try
            {
                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                preferences.Edit()
                    .PutInt(PreferenceKeyMenuX, _menuLayoutParams.X)
                    .PutInt(PreferenceKeyMenuY, _menuLayoutParams.Y)
                    .PutInt(PreferenceKeyMenuWidth, _menuLayoutParams.Width)
                    .PutInt(PreferenceKeyMenuHeight, _menuLayoutParams.Height)
                    .Apply();
            }
            catch (Exception)
            {
            }
        }

        internal void HideMenuOverlay()
        {
            if (_menuOverlayView == null || _windowManager == null)
                return;

            try
            {
                _windowManager.RemoveView(_menuOverlayView);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not hide floating menu overlay: " + ex);
            }
            _menuOverlayView = null;
            _menuLayoutParams = null;
            _menuShowingApps = false;
        }


        private class MenuDragTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private float _startRawX;
            private float _startRawY;
            private int _startX;
            private int _startY;

            public MenuDragTouchListener(FloatingButtonAccessibilityService service)
            {
                _service = service;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._menuOverlayView == null || _service._menuLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startX = _service._menuLayoutParams.X;
                        _startY = _service._menuLayoutParams.Y;
                        return true;

                    case MotionEventActions.Move:
                        int dx = (int)(e.RawX - _startRawX);
                        int dy = (int)(e.RawY - _startRawY);
                        _service._menuLayoutParams.X = Math.Max(0, _startX + dx);
                        _service._menuLayoutParams.Y = Math.Max(0, _startY + dy);
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._menuOverlayView, _service._menuLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveMenuBounds();
                        return true;
                }
                return false;
            }
        }

        private class MenuResizeTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private readonly bool _resizeWidth;
            private readonly bool _resizeHeight;
            private readonly int _minWidth;
            private readonly int _minHeight;
            private readonly int _maxWidth;
            private readonly int _maxHeight;
            private float _startRawX;
            private float _startRawY;
            private int _startWidth;
            private int _startHeight;

            public MenuResizeTouchListener(
                FloatingButtonAccessibilityService service,
                bool resizeWidth,
                bool resizeHeight,
                int minWidth,
                int minHeight,
                int maxWidth,
                int maxHeight)
            {
                _service = service;
                _resizeWidth = resizeWidth;
                _resizeHeight = resizeHeight;
                _minWidth = minWidth;
                _minHeight = minHeight;
                _maxWidth = maxWidth;
                _maxHeight = maxHeight;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._menuOverlayView == null || _service._menuLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startWidth = _service._menuLayoutParams.Width;
                        _startHeight = _service._menuLayoutParams.Height;
                        return true;

                    case MotionEventActions.Move:
                        if (_resizeWidth)
                        {
                            int dw = (int)(e.RawX - _startRawX);
                            _service._menuLayoutParams.Width = Math.Clamp(_startWidth + dw, _minWidth, _maxWidth);
                        }
                        if (_resizeHeight)
                        {
                            int dh = (int)(e.RawY - _startRawY);
                            _service._menuLayoutParams.Height = Math.Clamp(_startHeight + dh, _minHeight, _maxHeight);
                        }
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._menuOverlayView, _service._menuLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveMenuBounds();
                        return true;
                }
                return false;
            }
        }


        private void PopulateMainMenuGrid(global::Android.Widget.ScrollView scrollView, ILanguageService language, float density)
        {
            var gridContainer = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
            };

            const int columns = 4;
            var allButtons = new List<(string Icon, string Label, System.Action OnClick, bool IsAccent, System.Action OnLongClick)>();

            foreach (var tab in TabDefinitions)
            {
                int tabIdx = tab.Index;
                string label = language?[tab.Key];
                if (string.IsNullOrWhiteSpace(label) || label == tab.Key)
                    label = tab.Fallback;
                allButtons.Add((tab.Icon, label, () =>
                {
                    HideMenuOverlay();
                    if (tabIdx == AbroViewModel.TabIndex)
                        OpenAbroBrowser();
                    else if (tabIdx == VoiceViewModel.TabIndex)
                        OpenVoiceCapture();
                    else
                        OpenApplicationAtTab(tabIdx);
                }, false, null));
            }

            // Custom shortcuts (apps and folders) added by the user, long-press removes them
            foreach (MenuShortcut shortcut in LoadShortcuts())
            {
                MenuShortcut entry = shortcut;
                bool isFolder = entry.Type == ShortcutTypeFolder;
                allButtons.Add((isFolder ? "📂" : "📱", entry.Label, () =>
                {
                    HideMenuOverlay();
                    if (isFolder)
                        LaunchFolder(entry.Value);
                    else
                        LaunchInstalledApp(entry.Value);
                }, false, () =>
                {
                    RemoveShortcut(entry);
                    Toast.MakeText(this, "Removed", ToastLength.Short)?.Show();
                    RebuildMenuOverlay();
                }));
            }

            string kbLabel = language?["floating_menu_keyboard"];
            if (string.IsNullOrWhiteSpace(kbLabel) || kbLabel == "floating_menu_keyboard")
                kbLabel = "Keyboard";
            allButtons.Add(("⌨️", kbLabel, () =>
            {
                HideMenuOverlay();
                ShowKeyboardSwitcher();
            }, true, null));

            string shotFullLabel = language?["floating_menu_screenshot_full"];
            if (string.IsNullOrWhiteSpace(shotFullLabel) || shotFullLabel == "floating_menu_screenshot_full")
                shotFullLabel = "Full screen";
            allButtons.Add(("📷", shotFullLabel, () =>
            {
                HideMenuOverlay();
                StartScreenshot(partial: false);
            }, true, null));

            bool screenRecording = ScreenRecordService.IsRecording;
            string screenRecLabel = language?["floating_menu_screen_record"];
            if (string.IsNullOrWhiteSpace(screenRecLabel) || screenRecLabel == "floating_menu_screen_record")
                screenRecLabel = screenRecording ? "Stop record" : "Screen rec";
            allButtons.Add((screenRecording ? "⏹️" : "🎥", screenRecLabel, () =>
            {
                HideMenuOverlay();
                ToggleScreenRecording();
            }, true, null));

            ILanBridgeService lanBridge = Ioc.Instance.GetService<ILanBridgeService>();
            bool lanBridgeRunning = lanBridge?.IsRunning == true;
            string lanBridgeLabel = language?["floating_menu_lan_bridge"];
            if (string.IsNullOrWhiteSpace(lanBridgeLabel) || lanBridgeLabel == "floating_menu_lan_bridge")
                lanBridgeLabel = "LAN bridge";
            allButtons.Add(("🌐", lanBridgeLabel + (lanBridgeRunning ? " ●" : string.Empty), () =>
            {
                HideMenuOverlay();
                ToggleLanBridge();
            }, true, null));

            allButtons.Add(("📦", "Apps", () =>
            {
                _menuShowingApps = true;
                RebuildMenuOverlay();
            }, true, null));

            string systemLabel = language?["show_system"];
            if (string.IsNullOrWhiteSpace(systemLabel) || systemLabel == "show_system")
                systemLabel = "System";
            allButtons.Add(("🖥", systemLabel, () =>
            {
                HideMenuOverlay();
                OpenSystemPage();
            }, true, null));

            string searchLabel = language?["global_search_title"];
            if (string.IsNullOrWhiteSpace(searchLabel) || searchLabel == "global_search_title")
                searchLabel = "Search";
            allButtons.Add(("🔎", searchLabel, () =>
            {
                HideMenuOverlay();
                OpenGlobalSearch();
            }, true, null));

            allButtons.Add(("📓", "Mini-pad", () =>
            {
                HideMenuOverlay();
                ToggleMiniPadOverlay();
            }, true, null));

            allButtons.Add(("➕", "+ App", () => ShowAddAppDialog(), true, null));
            allButtons.Add(("➕", "+ Folder", () => ShowAddFolderDialog(), true, null));

            for (int i = 0; i < allButtons.Count; i += columns)
            {
                var row = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                };

                for (int col = 0; col < columns; col++)
                {
                    int idx = i + col;
                    var cellParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
                    int margin = (int)(3 * density);
                    cellParams.SetMargins(margin, margin, margin, margin);

                    if (idx < allButtons.Count)
                    {
                        var item = allButtons[idx];
                        global::Android.Views.View btnView = CreateMenuGridButton(item.Icon, item.Label, item.IsAccent, item.OnClick, density, item.OnLongClick);
                        row.AddView(btnView, cellParams);
                    }
                    else
                    {
                        row.AddView(new global::Android.Views.View(this), cellParams);
                    }
                }

                gridContainer.AddView(row, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            }

            scrollView.AddView(gridContainer, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        private void PopulateAppsList(global::Android.Widget.ScrollView scrollView, float density)
        {
            var gridContainer = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
            };

            var hint = new TextView(this)
            {
                Text = _menuLaunchAsFloating
                    ? "Floating on — tap to open as a window"
                    : "Tap to open · long-press for floating",
                TextSize = 10f,
            };
            hint.SetTextColor(Color.ParseColor("#94A3B8"));
            hint.SetPadding(0, 0, 0, (int)(4 * density));
            gridContainer.AddView(hint);

            List<(string Package, string Label, Drawable Icon)> apps = QueryLauncherApps();
            if (apps.Count == 0)
            {
                var empty = new TextView(this)
                {
                    Text = "No apps found",
                    TextSize = 13f,
                    Gravity = GravityFlags.Center,
                };
                empty.SetTextColor(Color.ParseColor("#BDBDBD"));
                empty.SetPadding(0, (int)(16 * density), 0, (int)(16 * density));
                gridContainer.AddView(empty);
            }
            else
            {
                const int columns = 4;
                for (int i = 0; i < apps.Count; i += columns)
                {
                    var row = new LinearLayout(this)
                    {
                        Orientation = Orientation.Horizontal,
                    };

                    for (int col = 0; col < columns; col++)
                    {
                        int idx = i + col;
                        var cellParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
                        int margin = (int)(2 * density);
                        cellParams.SetMargins(margin, margin, margin, margin);

                        if (idx < apps.Count)
                        {
                            var app = apps[idx];
                            string packageName = app.Package;
                            global::Android.Views.View cell = CreateAppGridButton(
                                app.Icon,
                                app.Label,
                                () =>
                                {
                                    HideMenuOverlay();
                                    LaunchInstalledApp(packageName, asFloating: _menuLaunchAsFloating);
                                },
                                () =>
                                {
                                    HideMenuOverlay();
                                    LaunchInstalledApp(packageName, asFloating: !_menuLaunchAsFloating);
                                },
                                density);
                            row.AddView(cell, cellParams);
                        }
                        else
                        {
                            row.AddView(new global::Android.Views.View(this), cellParams);
                        }
                    }

                    gridContainer.AddView(row, new LinearLayout.LayoutParams(
                        ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
                }
            }

            scrollView.AddView(gridContainer, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        }

        private global::Android.Views.View CreateAppGridButton(
            Drawable icon,
            string label,
            System.Action onClick,
            System.Action onLongClick,
            float density)
        {
            var box = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                Clickable = true,
            };
            box.SetGravity(GravityFlags.CenterHorizontal);
            int padV = (int)(6 * density);
            int padH = (int)(2 * density);
            box.SetPadding(padH, padV, padH, padV);

            var bg = new GradientDrawable();
            bg.SetCornerRadius(10 * density);
            bg.SetColor(Color.ParseColor("#1C1C1C"));
            bg.SetStroke((int)(1 * density), Color.ParseColor("#2E2E2E"));
            box.Background = bg;

            int iconSize = (int)(36 * density);
            var iconView = new ImageView(this);
            iconView.SetScaleType(ImageView.ScaleType.FitCenter);
            if (icon != null)
                iconView.SetImageDrawable(icon);
            else
                iconView.SetImageResource(global::Android.Resource.Drawable.SymDefAppIcon);
            box.AddView(iconView, new LinearLayout.LayoutParams(iconSize, iconSize));

            var labelTv = new TextView(this)
            {
                Text = label ?? string.Empty,
                TextSize = 8f,
                Gravity = GravityFlags.CenterHorizontal,
            };
            labelTv.SetTextColor(Color.White);
            labelTv.SetMaxLines(2);
            labelTv.SetLines(2);
            labelTv.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            labelTv.SetPadding(0, (int)(4 * density), 0, 0);
            box.AddView(labelTv, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            box.Click += (s, e) => onClick?.Invoke();
            if (onLongClick != null)
            {
                box.LongClick += (s, e) =>
                {
                    e.Handled = true;
                    onLongClick();
                };
            }
            return box;
        }

        private List<(string Package, string Label, Drawable Icon)> QueryLauncherApps()
        {
            var entries = new List<(string Package, string Label, Drawable Icon)>();
            try
            {
                PackageManager pm = PackageManager;
                if (pm == null)
                    return entries;

                var mainIntent = new Intent(Intent.ActionMain, null);
                mainIntent.AddCategory(Intent.CategoryLauncher);

                IList<ResolveInfo> apps;
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
                {
                    apps = pm.QueryIntentActivities(
                        mainIntent,
                        PackageManager.ResolveInfoFlags.Of((long)PackageInfoFlags.MatchAll));
                }
                else
                {
                    #pragma warning disable CS0618
                    apps = pm.QueryIntentActivities(mainIntent, PackageInfoFlags.MatchAll);
                    #pragma warning restore CS0618
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (apps != null)
                {
                    foreach (ResolveInfo info in apps)
                    {
                        string pkg = info?.ActivityInfo?.PackageName;
                        if (string.IsNullOrEmpty(pkg) || !seen.Add(pkg))
                            continue;

                        string label = info.LoadLabel(pm)?.ToString();
                        if (string.IsNullOrWhiteSpace(label))
                            label = pkg;

                        Drawable icon = null;
                        try
                        {
                            icon = info.LoadIcon(pm);
                        }
                        catch (Exception)
                        {
                        }

                        entries.Add((pkg, label, icon));
                    }
                }

                entries = entries.OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not query launcher apps: " + ex);
            }
            return entries;
        }

        private global::Android.Views.View CreateMenuGridButton(
            string icon,
            string label,
            bool isAccent,
            System.Action onClick,
            float density,
            System.Action onLongClick = null)
        {
            var box = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
            };
            box.SetGravity(GravityFlags.Center);
            int padV = (int)(8 * density);
            int padH = (int)(4 * density);
            box.SetPadding(padH, padV, padH, padV);

            var bg = new GradientDrawable();
            bg.SetCornerRadius(10 * density);
            bg.SetColor(Color.ParseColor(isAccent ? "#1E293B" : "#1C1C1C"));
            bg.SetStroke((int)(1 * density), Color.ParseColor(isAccent ? "#38BDF8" : "#2E2E2E"));
            box.Background = bg;

            var iconTv = new TextView(this)
            {
                Text = icon,
                TextSize = 18f,
                Gravity = GravityFlags.Center,
            };
            box.AddView(iconTv);

            var labelTv = new TextView(this)
            {
                Text = label,
                TextSize = 11f,
                Gravity = GravityFlags.Center,
            };
            labelTv.SetSingleLine(true);
            labelTv.SetTextColor(Color.ParseColor(isAccent ? "#38BDF8" : "#FFFFFF"));
            box.AddView(labelTv);

            box.Click += (s, e) => onClick?.Invoke();
            if (onLongClick != null)
            {
                box.LongClick += (s, e) =>
                {
                    e.Handled = true;
                    onLongClick();
                };
            }
            return box;
        }


        private List<MenuShortcut> LoadShortcuts()
        {
            var result = new List<MenuShortcut>();
            try
            {
                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                string json = preferences.GetString(PreferenceKeyShortcuts, null);
                if (string.IsNullOrWhiteSpace(json))
                    return result;

                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Array)
                        return result;

                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;

                        string type = item.TryGetProperty("t", out JsonElement t) ? t.GetString() : null;
                        string value = item.TryGetProperty("v", out JsonElement v) ? v.GetString() : null;
                        string label = item.TryGetProperty("l", out JsonElement l) ? l.GetString() : null;
                        if (string.IsNullOrWhiteSpace(value) || (type != ShortcutTypeApp && type != ShortcutTypeFolder))
                            continue;

                        result.Add(new MenuShortcut
                        {
                            Type = type,
                            Value = value,
                            Label = string.IsNullOrWhiteSpace(label) ? value : label,
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not load the menu shortcuts: " + ex);
            }
            return result;
        }

        private void SaveShortcuts(IList<MenuShortcut> shortcuts)
        {
            try
            {
                using (var stream = new System.IO.MemoryStream())
                {
                    using (var writer = new Utf8JsonWriter(stream))
                    {
                        writer.WriteStartArray();
                        foreach (MenuShortcut shortcut in shortcuts)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("t", shortcut.Type);
                            writer.WriteString("v", shortcut.Value);
                            writer.WriteString("l", shortcut.Label);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                    }

                    string json = System.Text.Encoding.UTF8.GetString(stream.ToArray());
                    var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                    preferences.Edit().PutString(PreferenceKeyShortcuts, json).Apply();
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not save the menu shortcuts: " + ex);
            }
        }

        private void AddShortcut(string type, string value, string label)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            List<MenuShortcut> shortcuts = LoadShortcuts();
            if (!shortcuts.Any(x => x.Type == type && string.Equals(x.Value, value, StringComparison.Ordinal)))
            {
                shortcuts.Add(new MenuShortcut
                {
                    Type = type,
                    Value = value,
                    Label = string.IsNullOrWhiteSpace(label) ? value : label,
                });
                SaveShortcuts(shortcuts);
            }
        }

        private void RemoveShortcut(MenuShortcut shortcut)
        {
            if (shortcut == null)
                return;

            List<MenuShortcut> shortcuts = LoadShortcuts();
            shortcuts.RemoveAll(x => x.Type == shortcut.Type && string.Equals(x.Value, shortcut.Value, StringComparison.Ordinal));
            SaveShortcuts(shortcuts);
        }

        private void RebuildMenuOverlay()
        {
            bool showingApps = _menuShowingApps;
            bool launchFloating = _menuLaunchAsFloating;
            HideMenuOverlay();
            _menuShowingApps = showingApps;
            _menuLaunchAsFloating = launchFloating;
            ShowMenuOverlay();
        }


        private void ShowAddAppDialog()
        {
            try
            {
                var entries = QueryLauncherApps();
                if (entries.Count == 0)
                    return;

                var builder = new AlertDialog.Builder(CreateDialogContext());
                builder.SetTitle("+ App");
                builder.SetItems(entries.Select(x => x.Label).ToArray(), (s, e) =>
                {
                    if (e.Which < 0 || e.Which >= entries.Count)
                        return;
                    var picked = entries[e.Which];
                    AddShortcut(ShortcutTypeApp, picked.Package, picked.Label);
                    RebuildMenuOverlay();
                });
                builder.SetNegativeButton(global::Android.Resource.String.Cancel, (s, e) => { });
                ShowOverlayDialog(builder.Create());
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show the add app dialog: " + ex);
            }
        }

        private void ShowAddFolderDialog()
        {
            try
            {
                Context dialogContext = CreateDialogContext();
                float density = Resources.DisplayMetrics.Density;

                var input = new EditText(dialogContext)
                {
                    Text = DefaultFolderPath,
                };
                input.SetSingleLine(true);
                input.SetSelection(input.Text.Length);

                var container = new FrameLayout(dialogContext);
                int pad = (int)(20 * density);
                container.SetPadding(pad, pad / 2, pad, 0);
                container.AddView(input, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                var builder = new AlertDialog.Builder(dialogContext);
                builder.SetTitle("+ Folder");
                builder.SetView(container);
                builder.SetPositiveButton(global::Android.Resource.String.Ok, (s, e) =>
                {
                    string path = input.Text?.Trim();
                    if (string.IsNullOrEmpty(path))
                        return;
                    if (path.Length > 1)
                        path = path.TrimEnd('/');

                    string label = path.Substring(path.LastIndexOf('/') + 1);
                    if (string.IsNullOrWhiteSpace(label))
                        label = path;
                    AddShortcut(ShortcutTypeFolder, path, label);
                    RebuildMenuOverlay();
                });
                builder.SetNegativeButton(global::Android.Resource.String.Cancel, (s, e) => { });
                ShowOverlayDialog(builder.Create());
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show the add folder dialog: " + ex);
            }
        }

    }
}
