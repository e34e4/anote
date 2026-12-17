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
        /// Starts or stops the local LAN bridge from the quick menu and remembers the setting.
        /// </summary>
        private void ToggleLanBridge()
        {
            try
            {
                ILanBridgeService lanBridge = Ioc.Instance.GetService<ILanBridgeService>();
                ISettingsService settingsService = Ioc.Instance.GetService<ISettingsService>();
                if ((lanBridge == null) || (settingsService == null))
                    return;

                SettingsModel settings = settingsService.LoadSettingsOrDefault();
                if (lanBridge.IsRunning)
                {
                    lanBridge.Stop();
                    settings.LanBridgeEnabled = false;
                    settingsService.TrySaveSettingsToLocalDevice(settings);
                    Toast.MakeText(this, "LAN bridge stopped", ToastLength.Short)?.Show();
                    return;
                }

                string token = settings.LanBridgeAccessToken;
                if (string.IsNullOrEmpty(token))
                {
                    token = SilentNotes.ViewModels.LanBridgeViewModel.CreateToken();
                    settings.LanBridgeAccessToken = token;
                }
                settings.LanBridgeEnabled = true;
                settingsService.TrySaveSettingsToLocalDevice(settings);

                string url = lanBridge.Start(settings.LanBridgePort, token, settings.LanBridgeAllowWrites);
                string message = string.IsNullOrEmpty(url) ? "LAN bridge could not start" : "LAN bridge: " + url;
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
            }
            catch (Exception)
            {
            }
        }


        /// <summary>
        /// Displays the system keyboard switcher dialog (like Kunzisoft's KeyboardSwitcher app).
        /// </summary>
        internal void ShowKeyboardSwitcher()
        {
            try
            {
                // First attempt direct InputMethodManager call, then open KeyboardSwitcherActivity
                // which acquires foreground window focus required on Android 9+ to show the picker.
                var imm = GetSystemService(InputMethodService) as InputMethodManager;
                imm?.ShowInputMethodPicker();
            }
            catch (Exception)
            {
            }

            try
            {
                var intent = new Intent(this, typeof(KeyboardSwitcherActivity));
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.NoAnimation);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not launch KeyboardSwitcherActivity: " + ex);
            }
        }

        /// <summary>
        /// Executes a gesture action configured in Settings (swipe up/down/left/right, long press,
        /// or double click).
        /// </summary>
        internal bool ExecuteConfiguredGesture(string actionValue)
        {
            if (string.IsNullOrWhiteSpace(actionValue) || string.Equals(actionValue, ":none", StringComparison.OrdinalIgnoreCase))
                return false;

            string trimmed = actionValue.Trim();
            try
            {
                if (string.Equals(trimmed, ":capture_text", StringComparison.OrdinalIgnoreCase))
                {
                    CaptureSelectedText();
                    return true;
                }
                if (string.Equals(trimmed, ":screenshot_full", StringComparison.OrdinalIgnoreCase))
                {
                    StartScreenshot(partial: false);
                    return true;
                }
                if (string.Equals(trimmed, ":screenshot_partial", StringComparison.OrdinalIgnoreCase))
                {
                    StartScreenshot(partial: true);
                    return true;
                }
                if (string.Equals(trimmed, ":open_anote", StringComparison.OrdinalIgnoreCase))
                {
                    OpenApplication();
                    return true;
                }
                if (string.Equals(trimmed, ":show_menu", StringComparison.OrdinalIgnoreCase))
                {
                    ToggleMenuOverlay();
                    return true;
                }
                if (string.Equals(trimmed, ":mini_pad", StringComparison.OrdinalIgnoreCase))
                {
                    ToggleMiniPadOverlay();
                    return true;
                }
                if (string.Equals(trimmed, ":keyboard_switcher", StringComparison.OrdinalIgnoreCase))
                {
                    ShowKeyboardSwitcher();
                    return true;
                }
                if (string.Equals(trimmed, ":search", StringComparison.OrdinalIgnoreCase))
                {
                    OpenGlobalSearch();
                    return true;
                }
                if (trimmed.StartsWith(":tab:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(trimmed.Substring(":tab:".Length), out int tabIdx))
                    {
                        if (tabIdx == AbroViewModel.TabIndex)
                            OpenAbroBrowser();
                        else if (tabIdx == VoiceViewModel.TabIndex)
                            OpenVoiceCapture();
                        else
                            OpenApplicationAtTab(tabIdx);
                        return true;
                    }
                }

                return LaunchInstalledApp(trimmed);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not execute gesture action '" + trimmed + "': " + ex);
                return false;
            }
        }

        private bool LaunchInstalledApp(string packageName, bool asFloating = false)
        {
            try
            {
                PackageManager pm = PackageManager;
                if (pm == null)
                    return false;

                Intent launchIntent = pm.GetLaunchIntentForPackage(packageName);
                if (launchIntent == null)
                {
                    var queryIntent = new Intent(Intent.ActionMain, null);
                    queryIntent.AddCategory(Intent.CategoryLauncher);
                    queryIntent.SetPackage(packageName);
                    #pragma warning disable CS0618
                    IList<ResolveInfo> matches = pm.QueryIntentActivities(queryIntent, 0);
                    #pragma warning restore CS0618
                    ActivityInfo act = matches?.FirstOrDefault()?.ActivityInfo;
                    if (act != null)
                    {
                        launchIntent = new Intent(Intent.ActionMain);
                        launchIntent.AddCategory(Intent.CategoryLauncher);
                        launchIntent.SetComponent(new ComponentName(act.PackageName, act.Name));
                    }
                }

                if (launchIntent == null)
                {
                    Toast.MakeText(this, "Cannot launch " + packageName, ToastLength.Short)?.Show();
                    return false;
                }

                launchIntent.AddFlags(ActivityFlags.NewTask);

                if (asFloating)
                {
                    if (TryStartAsFloatingWindow(launchIntent))
                        return true;

                    // Softer multi-window fallback when freeform is unavailable.
                    try
                    {
                        Intent adjacent = new Intent(launchIntent);
                        adjacent.AddFlags(ActivityFlags.LaunchAdjacent | ActivityFlags.MultipleTask);
                        StartActivity(adjacent);
                        return true;
                    }
                    catch (Exception)
                    {
                    }
                }

                StartActivity(launchIntent);
                return true;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Failed to launch app " + packageName + ": " + ex);
                return false;
            }
        }

        /// <summary>
        /// Tries to start an activity in freeform / floating window mode with launch bounds.
        /// Works on devices that support freeform (desktop mode, some OEMs, Chrome OS).
        /// </summary>
        private bool TryStartAsFloatingWindow(Intent launchIntent)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.N)
                return false;

            try
            {
                ActivityOptions options = ActivityOptions.MakeBasic();

                // Hidden API: setLaunchWindowingMode(WINDOWING_MODE_FREEFORM = 5)
                try
                {
                    Java.Lang.Reflect.Method method = options.Class.GetMethod(
                        "setLaunchWindowingMode",
                        Java.Lang.Integer.Type);
                    method.Invoke(options, new Java.Lang.Object[] { new Java.Lang.Integer(5) });
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Warn(LogTag, "setLaunchWindowingMode unavailable: " + ex.Message);
                }

                // OEM extras used by Samsung / some freeform launchers
                launchIntent.PutExtra("android.activity.windowingMode", 5);

                int w = Resources.DisplayMetrics.WidthPixels;
                int h = Resources.DisplayMetrics.HeightPixels;
                int left = w / 10;
                int top = h / 10;
                int right = w - left;
                int bottom = Math.Max(top + h / 3, (int)(h * 0.62f));
                options.SetLaunchBounds(new global::Android.Graphics.Rect(left, top, right, bottom));

                StartActivity(launchIntent, options.ToBundle());
                return true;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(LogTag, "Floating launch failed: " + ex.Message);
                return false;
            }
        }


        private bool LaunchFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string normalized = path.Trim();
            if (normalized.Length > 1)
                normalized = normalized.TrimEnd('/');

            // 1. Storage access framework document uri, understood by the system file manager
            try
            {
                string documentId = ToDocumentId(normalized);
                if (documentId != null)
                {
                    Uri documentUri = DocumentsContract.BuildDocumentUri("com.android.externalstorage.documents", documentId);
                    var intent = new Intent(Intent.ActionView);
                    intent.SetDataAndType(documentUri, "vnd.android.document/directory");
                    intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
                    StartActivity(intent);
                    return true;
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(LogTag, "Document uri folder launch failed: " + ex.Message);
            }

            // 2. Plain file uri and the legacy "resource/folder" mime type
            foreach (string mime in new[] { "resource/folder", "vnd.android.document/directory" })
            {
                try
                {
                    var intent = new Intent(Intent.ActionView);
                    intent.SetDataAndType(Uri.FromFile(new Java.IO.File(normalized)), mime);
                    intent.AddFlags(ActivityFlags.NewTask);
                    StartActivity(intent);
                    return true;
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Warn(LogTag, "Folder launch with " + mime + " failed: " + ex.Message);
                }
            }

            Toast.MakeText(this, "Cannot open " + normalized, ToastLength.Short)?.Show();
            return false;
        }

        /// <summary>
        /// Converts a path like /storage/emulated/0/Download to the document id "primary:Download".
        /// </summary>
        private static string ToDocumentId(string path)
        {
            string[] primaryRoots = new[] { "/storage/emulated/0", "/sdcard", "/storage/self/primary" };
            foreach (string root in primaryRoots)
            {
                if (path == root)
                    return "primary:";
                if (path.StartsWith(root + "/", StringComparison.Ordinal))
                    return "primary:" + path.Substring(root.Length + 1);
            }

            const string storagePrefix = "/storage/";
            if (path.StartsWith(storagePrefix, StringComparison.Ordinal))
            {
                string[] parts = path.Substring(storagePrefix.Length).Split('/', 2);
                if (parts.Length > 0 && parts[0].Length > 0)
                    return parts[0] + ":" + (parts.Length > 1 ? parts[1] : string.Empty);
            }
            return null;
        }


        /// <summary>
        /// Starts a full-screen or partial screenshot. Closes the floating menu first and hides the
        /// floating button until the capture finishes.
        /// </summary>
        internal void StartScreenshot(bool partial)
        {
            _screenshotCapture ??= new ScreenshotCapture(this);
            _screenshotCapture.Start(partial);
        }

        /// <summary>
        /// Toggles screen recording via MainActivity (MediaProjection consent needs an activity).
        /// </summary>
        private void ToggleScreenRecording()
        {
            try
            {
                if (ScreenRecordService.IsRecording)
                {
                    ScreenRecordService.RequestStop(this);
                    Toast.MakeText(this, "Screen recording stopped", ToastLength.Short)?.Show();
                    return;
                }

                TabIntentRequest.Pending = new TabIntentRequest { TabIndex = 9 };
                ScreenRecordIntentRequest.Pending = new ScreenRecordIntentRequest { Stop = false };

                Intent intent = new Intent(this, typeof(MainActivity));
                intent.PutExtra(ExtraOpenTab, 9);
                intent.PutExtra(ExtraToggleScreenRecord, true);
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront | ActivityFlags.ClearTop);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Toggle screen recording failed: " + ex);
            }
        }


        private void OpenApplication()
        {
            Intent intent = new Intent(this, typeof(MainActivity));
            intent.AddFlags(ActivityFlags.NewTask);
            StartActivity(intent);
        }

        internal void OpenApplicationAtTab(int tabIndex)
        {
            // Set pending tab in-process first: the accessibility service shares the app process,
            // so Blazor activates the tab even if the Intent extra is dropped on OEM task-reorder launches.
            TabIntentRequest.Pending = new TabIntentRequest { TabIndex = tabIndex };

            Intent intent = new Intent(this, typeof(MainActivity));
            intent.PutExtra(ExtraOpenTab, tabIndex);
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront | ActivityFlags.ClearTop);
            StartActivity(intent);
        }

        private void OpenSystemPage()
        {
            // Set pending route in-process first: the accessibility service shares the app process,
            // so Blazor can navigate even if the Intent extra is dropped on some OEM launches.
            // Do not send RouteIntentMessage here — the WebView may still be paused; MainLayout
            // navigates from AfterResume / OnNewIntent instead.
            string route = RouteNames.System;
            RouteIntentRequest.Pending = new RouteIntentRequest { Route = route };

            Intent intent = new Intent(this, typeof(MainActivity));
            intent.PutExtra(ExtraOpenRoute, route);
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront | ActivityFlags.ClearTop);
            StartActivity(intent);
        }

        private void OpenGlobalSearch()
        {
            string route = RouteNames.GlobalSearch;
            RouteIntentRequest.Pending = new RouteIntentRequest { Route = route };

            Intent intent = new Intent(this, typeof(MainActivity));
            intent.PutExtra(ExtraOpenRoute, route);
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront | ActivityFlags.ClearTop);
            StartActivity(intent);
        }

        private void OpenAbroBrowser()
        {
            try
            {
                var intent = new Intent(this, typeof(AbroBrowserActivity));
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ReorderToFront | ActivityFlags.SingleTop);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not open Abro: " + ex);
                OpenApplicationAtTab(AbroViewModel.TabIndex);
            }
        }

        private void OpenVoiceCapture()
        {
            try
            {
                var intent = new Intent(this, typeof(VoiceCaptureActivity));
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ReorderToFront | ActivityFlags.SingleTop);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not open Voice capture: " + ex);
                OpenApplicationAtTab(VoiceViewModel.TabIndex);
            }
        }

        /// <summary>
        /// Handles single tap (popup menu), double click, long press, directional swipes
        /// (up/down/left/right), and dragging of the floating button.
        /// </summary>
        private class OverlayTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private float _touchStartRawX;
            private float _touchStartRawY;
            private int _paramsStartX;
            private int _paramsStartY;
            private long _downTimestampMs;
            private bool _isDragging;
            private bool _longPressFired;
            private System.Action _longPressAction;
            private System.Action _singleTapAction;
            private long _lastTapUpTimeMs;
            private float _touchSlop;

            public OverlayTouchListener(FloatingButtonAccessibilityService service)
            {
                _service = service;
            }

            private float GetTouchSlop(global::Android.Views.View view)
            {
                if (_touchSlop <= 0f)
                    _touchSlop = global::Android.Views.ViewConfiguration.Get(view.Context).ScaledTouchSlop * 2f;
                return _touchSlop;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent motionEvent)
            {
                switch (motionEvent.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _touchStartRawX = motionEvent.RawX;
                        _touchStartRawY = motionEvent.RawY;
                        _paramsStartX = _service._overlayParams.X;
                        _paramsStartY = _service._overlayParams.Y;
                        _downTimestampMs = SystemClock.UptimeMillis();
                        _isDragging = false;
                        _longPressFired = false;
                        ScheduleLongPress();
                        return true;

                    case MotionEventActions.Move:
                        float dx = motionEvent.RawX - _touchStartRawX;
                        float dy = motionEvent.RawY - _touchStartRawY;
                        float touchSlop = GetTouchSlop(view);
                        if (Math.Abs(dx) > touchSlop || Math.Abs(dy) > touchSlop)
                        {
                            _isDragging = true;
                            CancelLongPress();
                        }

                        if (_isDragging)
                        {
                            _service._overlayParams.X = _paramsStartX + (int)dx;
                            _service._overlayParams.Y = _paramsStartY + (int)dy;
                            _service._windowManager.UpdateViewLayout(view, _service._overlayParams);
                        }
                        return true;

                    case MotionEventActions.Up:
                        CancelLongPress();
                        if (_longPressFired)
                            return true;

                        if (_isDragging)
                        {
                            float totalDx = motionEvent.RawX - _touchStartRawX;
                            float totalDy = motionEvent.RawY - _touchStartRawY;
                            long durationMs = SystemClock.UptimeMillis() - _downTimestampMs;

                            if (TryHandleSwipeGesture(view, totalDx, totalDy, durationMs))
                                return true;

                            var preferences = _service.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                            preferences.Edit()
                                .PutInt(PreferenceKeyX, _service._overlayParams.X)
                                .PutInt(PreferenceKeyY, _service._overlayParams.Y)
                                .Apply();
                        }
                        else
                        {
                            HandleTap();
                        }
                        return true;

                    case MotionEventActions.Cancel:
                        CancelLongPress();
                        return true;

                    default:
                        return true;
                }
            }

            private bool TryHandleSwipeGesture(global::Android.Views.View view, float dx, float dy, long durationMs)
            {
                if (durationMs > SwipeMaxDurationMs)
                    return false;

                float density = _service.Resources.DisplayMetrics.Density;
                float minSwipeDistance = 28f * density;
                float absX = Math.Abs(dx);
                float absY = Math.Abs(dy);
                if (Math.Max(absX, absY) < minSwipeDistance)
                    return false;

                SettingsModel settings = _service.LoadSettings();
                if (settings == null)
                    return false;

                string configuredAction = null;
                if (absX >= absY)
                {
                    configuredAction = dx > 0
                        ? settings.FloatingGestureSwipeRight
                        : settings.FloatingGestureSwipeLeft;
                }
                else
                {
                    configuredAction = dy > 0
                        ? settings.FloatingGestureSwipeDown
                        : settings.FloatingGestureSwipeUp;
                }

                if (string.IsNullOrWhiteSpace(configuredAction) ||
                    string.Equals(configuredAction, ":none", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Snap the floating button back to its position before the swipe gesture
                _service._overlayParams.X = _paramsStartX;
                _service._overlayParams.Y = _paramsStartY;
                _service._windowManager.UpdateViewLayout(view, _service._overlayParams);

                return _service.ExecuteConfiguredGesture(configuredAction);
            }

            private void HandleTap()
            {
                SettingsModel settings = _service.LoadSettings();
                string doubleClickAction = settings?.FloatingGestureDoubleClick;
                bool hasDoubleClick = !string.IsNullOrWhiteSpace(doubleClickAction) &&
                    !string.Equals(doubleClickAction, ":none", StringComparison.OrdinalIgnoreCase);

                if (!hasDoubleClick)
                {
                    _service.ToggleMenuOverlay();
                    return;
                }

                long now = SystemClock.UptimeMillis();
                if ((now - _lastTapUpTimeMs) <= DoubleTapTimeoutMs && _singleTapAction != null)
                {
                    CancelSingleTap();
                    _lastTapUpTimeMs = 0;
                    _service.ExecuteConfiguredGesture(doubleClickAction);
                    return;
                }

                _lastTapUpTimeMs = now;
                CancelSingleTap();
                _singleTapAction = () =>
                {
                    _singleTapAction = null;
                    _service.ToggleMenuOverlay();
                };
                _service._gestureHandler?.PostDelayed(_singleTapAction, DoubleTapTimeoutMs);
            }

            private void ScheduleLongPress()
            {
                CancelLongPress();
                _longPressAction = () =>
                {
                    _longPressFired = true;
                    SettingsModel settings = _service.LoadSettings();
                    string longPressAction = settings?.FloatingGestureLongPress;
                    if (string.IsNullOrWhiteSpace(longPressAction))
                        longPressAction = ":capture_text";
                    _service.ExecuteConfiguredGesture(longPressAction);
                };
                _service._gestureHandler?.PostDelayed(_longPressAction, LongPressDelayMs);
            }

            private void CancelLongPress()
            {
                if (_longPressAction != null)
                {
                    _service._gestureHandler?.RemoveCallbacks(_longPressAction);
                    _longPressAction = null;
                }
            }

            private void CancelSingleTap()
            {
                if (_singleTapAction != null)
                {
                    _service._gestureHandler?.RemoveCallbacks(_singleTapAction);
                    _singleTapAction = null;
                }
            }
        }
    }
}
