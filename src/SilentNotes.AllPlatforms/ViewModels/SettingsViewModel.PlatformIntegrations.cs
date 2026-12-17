using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Stories;
using SilentNotes.Stories.SynchronizationStory;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

using Color = System.Drawing.Color;

namespace SilentNotes.ViewModels
{
    internal partial class SettingsViewModel
    {
        /// <summary>Gets status text for the installed ffmpeg binary.</summary>
        public string FfmpegStatus => _mediaToolsService?.FfmpegStatus ?? string.Empty;

        /// <summary>Gets status text for the installed yt-dlp binary.</summary>
        public string YtDlpStatus => _mediaToolsService?.YtDlpStatus ?? string.Empty;

        /// <summary>Gets a transient message after media-tool update actions.</summary>
        public string MediaToolsMessage
        {
            get { return _mediaToolsMessage; }
            private set { SetProperty(ref _mediaToolsMessage, value); }
        }

        /// <summary>Gets a value indicating whether a media-tool update is running.</summary>
        public bool MediaToolsBusy => _mediaToolsService?.IsBusy ?? false;

        /// <summary>Gets the command to download/update ffmpeg.</summary>
        public ICommand UpdateFfmpegCommand { get; }

        /// <summary>Gets the command to download/update yt-dlp.</summary>
        public ICommand UpdateYtDlpCommand { get; }


        private async Task UpdateFfmpegAsync()
        {
            if (_mediaToolsService == null)
                return;
            MediaToolsMessage = Language["settings_mediatools_updating_ffmpeg"];
            OnPropertyChanged(nameof(MediaToolsBusy));
            OnPropertyChanged(nameof(FfmpegStatus));
            bool ok = await _mediaToolsService.UpdateFfmpegAsync().ConfigureAwait(true);
            MediaToolsMessage = ok
                ? Language["settings_mediatools_ffmpeg_updated"]
                : Language["settings_mediatools_ffmpeg_failed"];
            OnPropertyChanged(nameof(MediaToolsBusy));
            OnPropertyChanged(nameof(FfmpegStatus));
            OnPropertyChanged(nameof(YtDlpStatus));
        }

        private async Task UpdateYtDlpAsync()
        {
            if (_mediaToolsService == null)
                return;
            MediaToolsMessage = Language["settings_mediatools_updating_ytdlp"];
            OnPropertyChanged(nameof(MediaToolsBusy));
            OnPropertyChanged(nameof(YtDlpStatus));
            bool ok = await _mediaToolsService.UpdateYtDlpAsync().ConfigureAwait(true);
            MediaToolsMessage = ok
                ? Language["settings_mediatools_ytdlp_updated"]
                : Language["settings_mediatools_ytdlp_failed"];
            OnPropertyChanged(nameof(MediaToolsBusy));
            OnPropertyChanged(nameof(FfmpegStatus));
            OnPropertyChanged(nameof(YtDlpStatus));
        }

        /// <summary>
        /// Gets a value indicating whether the operating system supports setting aNote as the
        /// default web browser (URLCheck mode).
        /// </summary>
        public bool CanSetDefaultBrowser
        {
            get { return _nativeBrowserService != null && _nativeBrowserService.CanSetDefaultBrowser; }
        }

        /// <summary>Gets a value indicating whether aNote is currently the default web browser.</summary>
        public bool IsDefaultBrowserApp
        {
            get { return _nativeBrowserService?.IsDefaultBrowserApp ?? false; }
        }

        /// <summary>Gets the command which asks the system to make aNote the default web browser.</summary>
        public ICommand SetDefaultBrowserAppCommand { get; }

        private async Task SetDefaultBrowserApp()
        {
            if (_nativeBrowserService == null)
                return;
            await _nativeBrowserService.RequestDefaultBrowserAppAsync();
            OnPropertyChanged(nameof(IsDefaultBrowserApp), nameof(CanSetDefaultBrowser));
        }

        /// <summary>
        /// Gets a value indicating whether the OS supports choosing a default digital assistant.
        /// </summary>
        public bool CanSetDefaultAssistant
        {
            get { return _assistantService != null && _assistantService.IsSupported; }
        }

        /// <summary>Gets a value indicating whether aNote is currently the default assistant.</summary>
        public bool IsDefaultAssistantApp
        {
            get { return _assistantService?.IsDefaultAssistant ?? false; }
        }

        /// <summary>Gets the command which asks the system to make aNote the default assistant.</summary>
        public ICommand SetDefaultAssistantAppCommand { get; }

        /// <summary>Gets the command which opens system assistant / voice-input settings (home long-press).</summary>
        public ICommand OpenAssistantSettingsCommand { get; }

        /// <summary>Gets the command which publishes launcher long-press shortcuts.</summary>
        public ICommand PublishLauncherShortcutsCommand { get; }

        private async Task SetDefaultAssistantApp()
        {
            if (_assistantService == null)
                return;
            await _assistantService.RequestDefaultAssistantAsync();
            OnPropertyChanged(nameof(IsDefaultAssistantApp), nameof(CanSetDefaultAssistant));
        }

        private void OpenAssistantSettings()
        {
            _assistantService?.OpenAssistantSettings();
        }

        private void PublishLauncherShortcuts()
        {
            if (_assistantService == null)
                return;
            bool ok = _assistantService.PublishLauncherShortcuts();
            _feedbackService?.ShowToast(ok
                ? Language["assistant_shortcuts_published"]
                : Language["assistant_shortcuts_failed"]);
        }

        /// <summary>Gets the command to display the system keyboard switcher dialog.</summary>
        public ICommand ShowKeyboardSwitcherCommand { get; }

        /// <summary>
        /// Gets a value indicating whether the operating system supports choosing a default Phone app.
        /// </summary>
        public bool CanSetDefaultPhone
        {
            get { return _devicePhoneService != null && _devicePhoneService.IsSupported; }
        }

        /// <summary>Gets a value indicating whether aNote is currently the default Phone app.</summary>
        public bool IsDefaultPhoneApp
        {
            get { return _devicePhoneService?.IsDefaultDialerApp ?? false; }
        }

        /// <summary>Gets the command which asks the system to make aNote the default Phone app.</summary>
        public ICommand SetDefaultPhoneAppCommand { get; }

        private async Task SetDefaultPhoneApp()
        {
            if (_devicePhoneService == null)
                return;
            await _devicePhoneService.RequestPermissionsAsync();
            await _devicePhoneService.RequestDefaultDialerAppAsync();
            OnPropertyChanged(nameof(IsDefaultPhoneApp), nameof(CanSetDefaultPhone));
        }

        /// <summary>
        /// Gets a value indicating whether the operating system supports choosing a default SMS app.
        /// </summary>
        public bool CanSetDefaultSms
        {
            get { return _deviceSmsService != null && _deviceSmsService.IsSupported; }
        }

        /// <summary>Gets a value indicating whether aNote is currently the default SMS app.</summary>
        public bool IsDefaultSmsApp
        {
            get { return _deviceSmsService?.IsDefaultSmsApp ?? false; }
        }

        /// <summary>Gets the command which asks the system to make aNote the default SMS app.</summary>
        public ICommand SetDefaultSmsAppCommand { get; }

        private async Task SetDefaultSmsApp()
        {
            if (_deviceSmsService == null)
                return;
            await _deviceSmsService.RequestPermissionsAsync();
            await _deviceSmsService.RequestDefaultSmsAppAsync();
            OnPropertyChanged(nameof(IsDefaultSmsApp), nameof(CanSetDefaultSms));
        }


        /// <summary>
        /// Gets or sets a value indicating whether a floating button should be shown, which opens
        /// the application. This is only supported on Android.
        /// </summary>
        public bool ShowFloatingButton
        {
            get { return Model.ShowFloatingButton; }
            set
            {
                if (SetProperty(Model.ShowFloatingButton, value, (bool v) => Model.ShowFloatingButton = v))
                {
                    _environmentService.FloatingButton?.SetFloatingButtonVisible(value);
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether the operating system supports the floating button.
        /// </summary>
        public bool CanShowFloatingButton
        {
            get { return _environmentService.FloatingButton != null; }
        }

        /// <summary>
        /// Gets the list of available actions and installed apps for floating button gestures.
        /// </summary>
        public List<DropdownItemViewModel> FloatingGestureOptions { get; }

        private void FillFloatingGestureOptions(List<DropdownItemViewModel> options)
        {
            options.Add(new DropdownItemViewModel { Value = string.Empty, Description = Language["gui_floating_gesture_none"] });
            options.Add(new DropdownItemViewModel { Value = ":keyboard_switcher", Description = "⌨️ " + Language["floating_menu_keyboard"] });
            options.Add(new DropdownItemViewModel { Value = ":capture_text", Description = "📋 " + Language["gui_floating_gesture_capture_text"] });
            options.Add(new DropdownItemViewModel { Value = ":screenshot_full", Description = "📷 " + Language["gui_floating_gesture_screenshot_full"] });
            options.Add(new DropdownItemViewModel { Value = ":screenshot_partial", Description = "✂️ " + Language["gui_floating_gesture_screenshot_partial"] });
            options.Add(new DropdownItemViewModel { Value = ":open_anote", Description = "📝 " + Language["gui_floating_gesture_open_anote"] });
            options.Add(new DropdownItemViewModel { Value = ":show_menu", Description = "🎛️ " + Language["gui_floating_gesture_show_menu"] });
            options.Add(new DropdownItemViewModel { Value = ":mini_pad", Description = "📓 Mini-pad" });
            options.Add(new DropdownItemViewModel { Value = ":search", Description = "🔎 " + Language["global_search_title"] });

            foreach (MainViewTabCatalog.TabDescriptor tab in MainViewTabCatalog.AllTabs)
            {
                options.Add(new DropdownItemViewModel
                {
                    Value = ":tab:" + tab.Index,
                    Description = "aNote → " + Language[tab.LanguageKey],
                });
            }

            IReadOnlyList<InstalledAppInfoModel> apps = _environmentService?.FloatingButton?.GetInstalledApps();
            if (apps != null)
            {
                foreach (InstalledAppInfoModel app in apps)
                {
                    options.Add(new DropdownItemViewModel
                    {
                        Value = app.PackageName,
                        Description = string.Format("{0} ({1})", app.Label, app.PackageName),
                    });
                }
            }
        }

        public string FloatingGestureSwipeUp
        {
            get { return Model.FloatingGestureSwipeUp ?? string.Empty; }
            set
            {
                if (SetProperty(Model.FloatingGestureSwipeUp ?? string.Empty, value ?? string.Empty, (string v) => Model.FloatingGestureSwipeUp = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        public string FloatingGestureSwipeDown
        {
            get { return Model.FloatingGestureSwipeDown ?? string.Empty; }
            set
            {
                if (SetProperty(Model.FloatingGestureSwipeDown ?? string.Empty, value ?? string.Empty, (string v) => Model.FloatingGestureSwipeDown = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        public string FloatingGestureSwipeLeft
        {
            get { return Model.FloatingGestureSwipeLeft ?? string.Empty; }
            set
            {
                if (SetProperty(Model.FloatingGestureSwipeLeft ?? string.Empty, value ?? string.Empty, (string v) => Model.FloatingGestureSwipeLeft = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        public string FloatingGestureSwipeRight
        {
            get { return Model.FloatingGestureSwipeRight ?? string.Empty; }
            set
            {
                if (SetProperty(Model.FloatingGestureSwipeRight ?? string.Empty, value ?? string.Empty, (string v) => Model.FloatingGestureSwipeRight = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        public string FloatingGestureLongPress
        {
            get { return Model.FloatingGestureLongPress ?? string.Empty; }
            set
            {
                if (SetProperty(Model.FloatingGestureLongPress ?? string.Empty, value ?? string.Empty, (string v) => Model.FloatingGestureLongPress = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        public string FloatingGestureDoubleClick
        {
            get { return Model.FloatingGestureDoubleClick ?? string.Empty; }
            set
            {
                if (SetProperty(Model.FloatingGestureDoubleClick ?? string.Empty, value ?? string.Empty, (string v) => Model.FloatingGestureDoubleClick = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether the system clipboard should be monitored in the
        /// background. This is only supported on Android.
        /// </summary>
        public bool ClipboardMonitoringEnabled
        {
            get { return Model.ClipboardMonitoringEnabled; }
            set
            {
                if (SetProperty(Model.ClipboardMonitoringEnabled, value, (bool v) => Model.ClipboardMonitoringEnabled = v))
                {
                    IClipboardMonitorService monitor = _environmentService.ClipboardMonitor;
                    if (monitor == null)
                        return;
                    if (value && !monitor.IsAccessibilityServiceEnabled)
                        monitor.RequestAccessibilityPermission();
                    monitor.SetMonitoringEnabled(value);
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether the operating system supports monitoring the clipboard.
        /// </summary>
        public bool CanMonitorClipboard
        {
            get { return _environmentService.ClipboardMonitor != null; }
        }

        /// <summary>
        /// Gets or sets a value indicating whether text clipboard history is uploaded to WebDAV
        /// for the desktop clipmon reader.
        /// </summary>
        public bool ClipboardWebdavSyncEnabled
        {
            get { return Model.ClipboardWebdavSyncEnabled; }
            set
            {
                if (SetProperty(Model.ClipboardWebdavSyncEnabled, value, (bool v) => Model.ClipboardWebdavSyncEnabled = v) && value)
                    _clipboardWebdavSyncService?.ScheduleUpload();
            }
        }

        /// <summary>
        /// Gets or sets the maximum number of non-favorite clipboard items to keep.
        /// </summary>
        public int ClipboardHistorySize
        {
            get { return Model.ClipboardHistorySize; }
            set { SetProperty(Model.ClipboardHistorySize, value, (int v) => Model.ClipboardHistorySize = v); }
        }

        /// <summary>
        /// Gets a value indicating whether the accessibility service which is required to read the
        /// clipboard in the background is enabled.
        /// </summary>
        public bool IsAccessibilityServiceEnabled
        {
            get { return _environmentService.ClipboardMonitor?.IsAccessibilityServiceEnabled ?? false; }
        }

        /// <summary>
        /// Gets a value indicating whether the background monitor is currently running.
        /// </summary>
        public bool IsClipboardMonitoringActive
        {
            get { return _environmentService.ClipboardMonitor?.IsMonitoringActive ?? false; }
        }


        /// <summary>
        /// Gets or sets the screenshot file format ("jpg", "png", or "webp").
        /// </summary>
        public string ScreenshotFormat
        {
            get
            {
                string fmt = (Model.ScreenshotFormat ?? "jpg").Trim().ToLowerInvariant();
                return (fmt == "png" || fmt == "webp") ? fmt : "jpg";
            }
            set
            {
                string normalized = (value ?? "jpg").Trim().ToLowerInvariant();
                if (normalized != "png" && normalized != "webp")
                    normalized = "jpg";
                if (SetProperty(ScreenshotFormat, normalized, (string v) => Model.ScreenshotFormat = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        /// <summary>
        /// Gets or sets the screenshot compression quality percentage (1..100).
        /// </summary>
        public int ScreenshotQuality
        {
            get { return Math.Clamp(Model.ScreenshotQuality <= 0 ? 70 : Model.ScreenshotQuality, 1, 100); }
            set
            {
                int clamped = Math.Clamp(value, 1, 100);
                if (SetProperty(ScreenshotQuality, clamped, (int v) => Model.ScreenshotQuality = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        /// <summary>
        /// Gets installed apps that can be chosen as the screenshot editor.
        /// </summary>
        public List<DropdownItemViewModel> ScreenshotEditorOptions { get; }

        /// <summary>
        /// Gets or sets the package name of the preferred screenshot editor (empty = system chooser).
        /// </summary>
        public string ScreenshotEditorPackageName
        {
            get { return Model.ScreenshotEditorPackageName ?? string.Empty; }
            set
            {
                if (SetProperty(Model.ScreenshotEditorPackageName ?? string.Empty, value ?? string.Empty, (string v) => Model.ScreenshotEditorPackageName = v))
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
            }
        }

        private void FillScreenshotEditorOptions(List<DropdownItemViewModel> options)
        {
            options.Add(new DropdownItemViewModel
            {
                Value = string.Empty,
                Description = Language["gui_screenshot_editor_system"],
            });
            IReadOnlyList<InstalledAppInfoModel> apps = _environmentService?.FloatingButton?.GetInstalledApps();
            if (apps == null)
                return;
            foreach (InstalledAppInfoModel app in apps)
            {
                options.Add(new DropdownItemViewModel
                {
                    Value = app.PackageName,
                    Description = string.Format("{0} ({1})", app.Label, app.PackageName),
                });
            }
        }


        /// <summary>
        /// Gets the command to open the accessibility settings of the operating system, where the
        /// user can enable or disable the floating button.
        /// </summary>
        public ICommand OpenAccessibilitySettingsCommand { get; private set; }

        private void OpenAccessibilitySettings()
        {
            _environmentService.FloatingButton?.OpenAccessibilitySettings();
        }

        /// <summary>
        /// Gets the command to open the accessibility settings, where the user can enable the
        /// service which monitors the clipboard.
        /// </summary>
        public ICommand GrantAccessibilityPermissionCommand { get; private set; }

        private void GrantAccessibilityPermission()
        {
            _environmentService.ClipboardMonitor?.RequestAccessibilityPermission();
        }

        /// <summary>
        /// Gets the command to open the accessibility settings, where the service which monitors
        /// the clipboard can be enabled manually.
        /// </summary>
        public ICommand OpenOverlayPermissionSettingsCommand { get; private set; }

        private void OpenOverlayPermissionSettings()
        {
            _environmentService.ClipboardMonitor?.OpenAccessibilitySettings();
        }

    }
}
