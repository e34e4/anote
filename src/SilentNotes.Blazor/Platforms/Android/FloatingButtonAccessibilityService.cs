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
    /// <summary>
    /// An accessibility service which draws a small floating button on top of other applications.
    /// Tapping the button opens a popup grid menu of all aNote tabs plus a Keyboard Switcher button.
    /// Swiping up/down/left/right, long-pressing, or double-clicking the button executes user-configured
    /// app launches or built-in actions.
    /// </summary>
    [Service(
        Exported = true,
        Label = "aNote",
        Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE")]
    [IntentFilter(new[] { "android.accessibilityservice.AccessibilityService" })]
    [MetaData("android.accessibilityservice", Resource = "@xml/accessibility_service_config")]
    public partial class FloatingButtonAccessibilityService : AccessibilityService
    {
        /// <summary>Intent extra specifying which zero-based tab index to open in MainActivity.</summary>
        public const string ExtraOpenTab = "aNoteOpenTab";

        /// <summary>Intent extra requesting navigation to a Blazor route (e.g. /system).</summary>
        public const string ExtraOpenRoute = "aNoteOpenRoute";

        /// <summary>Intent extra requesting a screen-recording toggle (start or stop).</summary>
        public const string ExtraToggleScreenRecord = "aNoteToggleScreenRecord";

        /// <summary>Intent extra specifying which SMS thread id to open in the SMS tab.</summary>
        public const string ExtraOpenSmsThreadId = "aNoteOpenSmsThreadId";

        /// <summary>Intent extra specifying the SMS phone number/address to open in the SMS tab.</summary>
        public const string ExtraOpenSmsAddress = "aNoteOpenSmsAddress";

        private const string PreferencesName = "anote_floating_button";
        private const string PreferenceKeyX = "x";
        private const string PreferenceKeyY = "y";
        private const string PreferenceKeyMenuX = "menu_x";
        private const string PreferenceKeyMenuY = "menu_y";
        private const string PreferenceKeyMenuWidth = "menu_w";
        private const string PreferenceKeyMenuHeight = "menu_h";
        private const string PreferenceKeyMiniPadX = "minipad_x";
        private const string PreferenceKeyMiniPadY = "minipad_y";
        private const string PreferenceKeyMiniPadWidth = "minipad_w";
        private const string PreferenceKeyMiniPadHeight = "minipad_h";
        private const string PreferenceKeyImageX = "img_x";
        private const string PreferenceKeyImageY = "img_y";
        private const string PreferenceKeyImageWidth = "img_w";
        private const string PreferenceKeyImageHeight = "img_h";
        private const string PreferenceKeyVideoX = "vid_x";
        private const string PreferenceKeyVideoY = "vid_y";
        private const string PreferenceKeyVideoWidth = "vid_w";
        private const string PreferenceKeyVideoHeight = "vid_h";
        private const string PreferenceKeySmsX = "sms_x";
        private const string PreferenceKeySmsY = "sms_y";
        private const string PreferenceKeySmsWidth = "sms_w";
        private const string PreferenceKeySmsHeight = "sms_h";
        private const string LogTag = "aNoteFloating";
        private const int LongPressDelayMs = 600;
        private const int DoubleTapTimeoutMs = 260;
        private const int SwipeMaxDurationMs = 480;
        private const int SelectionMaxAgeSeconds = 120;

        private static readonly (int Index, string Icon, string Key, string Fallback)[] TabDefinitions = new[]
        {
            (20, "🎤", "tab_voice", "Voice"),
            (0, "📝", "tab_notes", "Notes"),
            (1, "📋", "tab_clipboard", "Clip"),
            (2, "🔖", "tab_booky", "Booky"),
            (3, "👤", "tab_phone", "Contacts"),
            (18, "📰", "tab_rss", "RSS"),
            (4, "🧮", "tab_calc", "Calc"),
            (5, "📅", "tab_cald", "Cald"),
            (6, "⏰", "tab_clock", "Clock"),
            (7, "💬", "tab_sms", "Sms"),
            (8, "🔳", "tab_qr", "QR"),
            (9, "🎙️", "tab_rec", "Rec"),
            (10, "📁", "tab_file", "File"),
            (11, "📞", "tab_dialer", "Dialer"),
            (12, "📷", "tab_camera", "Camera"),
            (13, "✉️", "tab_mail", "Mail"),
            (14, "▶️", "tab_player", "Player"),
            (15, "📖", "tab_reader", "Reader"),
            (16, "🔑", "tab_password", "Password"),
            (17, "✈", "tab_tg", "TG"),
            (19, "🌐", "tab_abro", "Abro"),
        };

        private const string PreferenceKeyShortcuts = "menu_shortcuts";
        private const string ShortcutTypeApp = "a";
        private const string ShortcutTypeFolder = "f";
        private const string DefaultFolderPath = "/storage/emulated/0/";

        private sealed class MenuShortcut
        {
            public string Type { get; set; }
            public string Value { get; set; }
            public string Label { get; set; }
        }

        private static readonly string[] BrowserPackages = new[]
        {
            "com.brave.browser",
            "com.brave.browser_beta",
            "com.brave.browser_nightly",
            "com.android.chrome",
            "com.chrome.beta",
            "com.chrome.dev",
            "com.microsoft.emmx",
            "com.opera.browser",
            "com.vivaldi.browser",
            "org.mozilla.firefox",
            "org.mozilla.firefox_beta",
        };

        private static readonly string[] UrlViewIds = new[]
        {
            "url_bar",
            "url_bar_title",
            "search_box_text",
            "omnibox_url_bar",
            "mozac_browser_toolbar_url_view",
            "toolbar_url_bar",
        };

        private IWindowManager _windowManager;
        private ImageView _overlayView;
        private WindowManagerLayoutParams _overlayParams;
        private global::Android.Views.View _menuOverlayView;
        private WindowManagerLayoutParams _menuLayoutParams;
        private global::Android.Views.View _imageOverlayView;
        private WindowManagerLayoutParams _imageLayoutParams;
        private ImageView _imageOverlayImageView;
        private Bitmap _imageOverlayBitmap;
        private string _imageOverlayPath;
        private global::Android.Views.View _videoOverlayView;
        private WindowManagerLayoutParams _videoLayoutParams;
        private TextureView _videoOverlayTexture;
        private MediaPlayer _videoOverlayPlayer;
        private TextView _videoPlayPauseBtn;
        private string _videoOverlayPath;
        private List<string> _videoOverlayPlaylist;
        private int _videoOverlayIndex;
        private bool _videoOverlayPlaying;
        private bool _captureEnabled;
        private bool _menuShowingApps;
        private bool _menuLaunchAsFloating;
        private global::Android.Views.View _miniPadOverlayView;
        private WindowManagerLayoutParams _miniPadLayoutParams;
        private bool _miniPadCollapsed;
        private LinearLayout _miniPadBodyContainer;
        private TextView _miniPadPreviewView;
        private global::Android.Views.View _smsOverlayView;
        private WindowManagerLayoutParams _smsLayoutParams;

        private IServiceProvider _serviceProvider;
        private ClipboardCapture _clipboardCapture;
        private ClipboardManager _clipboardManager;
        private ClipboardChangedListener _clipboardListener;
        private Handler _gestureHandler;
        private ScreenshotCapture _screenshotCapture;
        private string _lastSelectionText;
        private DateTime _lastSelectionTime;

        /// <summary>
        /// Gets the currently connected instance of the service, or null if the service is not
        /// enabled by the user.
        /// </summary>
        internal static FloatingButtonAccessibilityService Instance { get; private set; }

        /// <inheritdoc/>
        protected override void OnServiceConnected()
        {
            base.OnServiceConnected();
            Instance = this;
            _windowManager = ResolveWindowManager();

            _captureEnabled = ShouldCaptureBrowserUrl();
            BrowserUrlTracker.ServiceEnabled = true;
            BrowserUrlTracker.CaptureEnabled = _captureEnabled;

            // Keep root watchdog's component hint in sync (CRC class names change per build).
            AccessibilityServiceWatchdog.PublishComponentHint(this);

            EnsureOverlayMatchesSettings();

            if (_captureEnabled)
                RefreshFromActiveWindow();

            _gestureHandler = new Handler(Looper.MainLooper);
            RefreshClipboardSettings();

            // WindowManager can be briefly unavailable right after bind; retry overlay once.
            if (ShouldShowFloatingButton() && _overlayView == null && _gestureHandler != null)
            {
                _gestureHandler.PostDelayed(() =>
                {
                    try
                    {
                        if (Instance != this)
                            return;
                        if (_windowManager == null)
                            _windowManager = ResolveWindowManager();
                        EnsureOverlayMatchesSettings();
                    }
                    catch (Exception ex)
                    {
                        global::Android.Util.Log.Error(LogTag, "Overlay retry failed: " + ex);
                    }
                }, 750);
            }
        }

        /// <summary>
        /// Shows or hides the floating button according to current settings.
        /// Safe to call when the service is connected after a root heal.
        /// </summary>
        internal void EnsureOverlayMatchesSettings()
        {
            try
            {
                if (ShouldShowFloatingButton())
                    ShowOverlay();
                else
                    HideOverlay();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "EnsureOverlayMatchesSettings failed: " + ex);
            }
        }


        private IWindowManager ResolveWindowManager()
        {
            try
            {
                Java.Lang.Object systemService = GetSystemService(Context.WindowService);
                if (systemService == null)
                {
                    global::Android.Util.Log.Error(LogTag, "WindowManager service is not available");
                    return null;
                }
                return systemService.JavaCast<IWindowManager>();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Resolving WindowManager failed: " + ex);
                return null;
            }
        }

        private long _lastUrlRefreshMs;
        private string _lastUrlRefreshPackage;

        /// <inheritdoc/>
        public override void OnAccessibilityEvent(AccessibilityEvent e)
        {
            // Uncaught exceptions here disable the accessibility service (and often kill the process).
            try
            {
                if (e == null)
                    return;

                RememberTextSelection(e);

                if (!_captureEnabled)
                    return;

                // Skip noisy content-change floods; window state changes are enough for URL capture.
                if (e.EventType == EventTypes.ViewTextChanged ||
                    e.EventType == EventTypes.ViewTextSelectionChanged)
                    return;

                string packageName = e.PackageName?.ToString();
                if (string.IsNullOrEmpty(packageName) || !BrowserPackages.Contains(packageName))
                    return;

                // Throttle tree walks — OEMs disable the service when event handling is too heavy.
                long now = Java.Lang.JavaSystem.CurrentTimeMillis();
                if (packageName == _lastUrlRefreshPackage && (now - _lastUrlRefreshMs) < 400)
                    return;
                _lastUrlRefreshMs = now;
                _lastUrlRefreshPackage = packageName;

                RefreshFromPackage(packageName);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "OnAccessibilityEvent failed: " + ex);
                AnoteFileLog.Error("Accessibility", "OnAccessibilityEvent failed", ex);
            }
        }


        /// <inheritdoc/>
        public override void OnInterrupt()
        {
        }

        /// <inheritdoc/>
        public override bool OnUnbind(Intent intent)
        {
            StopClipboardCapture();
            HideSmsOverlay();
            HideImageOverlay();
            HideVideoOverlay();
            HideMenuOverlay();
            HideMiniPadOverlay();
            HideOverlay();
            Instance = null;
            BrowserUrlTracker.ServiceEnabled = false;
            BrowserUrlTracker.CaptureEnabled = false;
            return base.OnUnbind(intent);
        }

        /// <inheritdoc/>
        public override void OnDestroy()
        {
            StopClipboardCapture();
            HideSmsOverlay();
            HideImageOverlay();
            HideVideoOverlay();
            HideMenuOverlay();
            HideMiniPadOverlay();
            HideOverlay();
            Instance = null;
            BrowserUrlTracker.ServiceEnabled = false;
            BrowserUrlTracker.CaptureEnabled = false;
            base.OnDestroy();
        }


        /// <summary>
        /// Adds the floating button to the window manager, if it is not yet shown.
        /// </summary>
        internal void ShowOverlay()
        {
            if (_overlayView != null)
                return;
            if (_windowManager == null)
                _windowManager = ResolveWindowManager();
            if (_windowManager == null)
            {
                global::Android.Util.Log.Error(LogTag, "Cannot show the floating button, the window manager is not available");
                return;
            }

            try
            {
                float density = Resources.DisplayMetrics.Density;
                int size = (int)(48 * density);
                int iconPadding = (int)(12 * density);

                _overlayView = new ImageView(this);
                _overlayView.SetImageResource(Resource.Drawable.floating_button_pencil);
                _overlayView.SetBackgroundResource(Resource.Drawable.floating_button_background);
                _overlayView.SetScaleType(ImageView.ScaleType.Center);
                _overlayView.SetPadding(iconPadding, iconPadding, iconPadding, iconPadding);
                _overlayView.Alpha = 0.7f;

                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                _overlayParams = new WindowManagerLayoutParams(
                    size,
                    size,
                    WindowManagerTypes.AccessibilityOverlay,
                    WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal,
                    Format.Translucent)
                {
                    Gravity = GravityFlags.Top | GravityFlags.Start,
                    X = preferences.GetInt(PreferenceKeyX, 0),
                    Y = preferences.GetInt(PreferenceKeyY, (int)(200 * density)),
                };

                _overlayView.SetOnTouchListener(new OverlayTouchListener(this));
                _windowManager.AddView(_overlayView, _overlayParams);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show the floating button: " + ex);
                _overlayView = null;
                _overlayParams = null;
            }
        }

        /// <summary>
        /// Removes the floating button from the window manager, if it is shown.
        /// </summary>
        internal void HideOverlay()
        {
            HideMenuOverlay();
            if (_overlayView == null || _windowManager == null)
                return;

            try
            {
                _windowManager.RemoveView(_overlayView);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not hide the floating button: " + ex);
            }
            _overlayView = null;
            _overlayParams = null;
        }


        private global::Android.Content.Context CreateDialogContext()
        {
            return new ContextThemeWrapper(this, global::Android.Resource.Style.ThemeDeviceDefaultDialogAlert);
        }

        private void ShowOverlayDialog(AlertDialog dialog)
        {
            try
            {
                dialog.Window?.SetType(WindowManagerTypes.AccessibilityOverlay);
                dialog.Show();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show the dialog: " + ex);
            }
        }


        private bool ShouldShowFloatingButton()
        {
            return LoadSettings()?.ShowFloatingButton ?? false;
        }

        private bool ShouldCaptureBrowserUrl()
        {
            return LoadSettings()?.BookyUrlCaptureEnabled ?? false;
        }

        private bool ShouldMonitorClipboard()
        {
            return LoadSettings()?.ClipboardMonitoringEnabled ?? false;
        }

        internal SettingsModel LoadSettings()
        {
            try
            {
                return GetServiceProvider()?.GetService<ISettingsService>()?.LoadSettingsOrDefault();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not read the settings: " + ex);
                return null;
            }
        }


        /// <summary>
        /// Temporarily hides the floating button so it is not included in screenshots.
        /// When un-hiding, recreates the overlay if it was lost (e.g. service rebound during capture).
        /// </summary>
        internal void SetFloatingButtonTemporarilyHidden(bool hidden)
        {
            try
            {
                if (hidden)
                {
                    if (_overlayView != null)
                        _overlayView.Visibility = ViewStates.Gone;
                    return;
                }

                if (!ShouldShowFloatingButton())
                {
                    if (_overlayView != null)
                        _overlayView.Visibility = ViewStates.Gone;
                    return;
                }

                // Recreate when the overlay was removed while the screenshot ran.
                if (_overlayView == null)
                {
                    ShowOverlay();
                    return;
                }

                _overlayView.Visibility = ViewStates.Visible;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not restore floating button visibility: " + ex);
                try
                {
                    if (!hidden && ShouldShowFloatingButton())
                        ShowOverlay();
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Exposes the service provider for screenshot localization without widening other APIs.
        /// </summary>
        internal IServiceProvider GetServiceProviderForScreenshot()
        {
            return GetServiceProvider();
        }

        private IServiceProvider GetServiceProvider()
        {
            if (_serviceProvider != null)
                return _serviceProvider;

            try
            {
                ServiceCollection services = new ServiceCollection();
                MauiProgram.RegisterSharedServices(services);
                MauiProgram.RegisterPlatformServices(services);
                ServiceProvider serviceProvider = services.BuildServiceProvider();
                serviceProvider.GetService<IAppContextService>().InitializeWithContextOnly(this);
                _serviceProvider = serviceProvider;
                return _serviceProvider;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not build the service provider: " + ex);
                return null;
            }
        }

    }
}
