// Copyright © 2023 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Microsoft.Maui.LifecycleEvents;
using MudBlazor;
using MudBlazor.Services;
using SilentNotes.Models;
using SilentNotes.Platforms;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;
using SilentNotes.Workers;
using BarcodeScanning;
using ZXing.Net.Maui.Controls;

namespace SilentNotes;

public static class MauiProgram
{
    // Shared, even when a new service provider is created in shutdown thread on Android (messenger
    // is not used in the shutdown thread).
    private static ISynchronizationState _synchronizationState;

    // Shared between the app container and the container built by the accessibility service, so
    // the clipboard monitor and the UI work on the same instance (they run in the same process).
    private static IClipboardHistoryService _clipboardHistory;

    /// <summary>
    /// Initializes the application and its IOC.
    /// </summary>
    /// <remarks>
    /// There are other configs which can be used for development purposes:
    /// - <see cref="NoteRepositoryModel"/> The name of the repository file is different for the
    ///   "debug" and the "release" environment, so that no real notes can be damaged on the device
    ///   or in the cloud storage when developing.
    /// - <see cref="SettingsModel"/> The name of the settings file is different for the "debug"
    ///   and the "release" environment, to not interfere.
    /// - <see cref="LanguageService"/> The language is fixed to "en" for the "debug" environment,
    ///   to generate english screenshots.
    /// </remarks>
    public static MauiApp CreateMauiApp()
    {
#if ANDROID
        // Prefer logcat sink installed in MainApplication; reinforce before IOC builds clients.
        MainApplication.InstallWTelegramLogger();
#else
        // WTelegram's default logger uses Console.ForegroundColor, which throws
        // PlatformNotSupportedException (Arg_PlatformNotSupported) on mobile.
        WTelegram.Helpers.Log = (level, message) =>
            System.Diagnostics.Debug.WriteLine("[WTelegram " + level + "] " + message);
#endif

        // Workaround: Not necessary anymore since Maui .NET 9.
        // Fixes the restart problem on Android when closing the app with the back
        // button, possible since Maui 8.0.60.
        // AppContext.SetSwitch("BlazorWebView.AndroidFireAndForgetAsync", isEnabled: true);

        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseBarcodeScanning()
            .UseBarcodeReader()
            .ConfigureLifecycleEvents(events =>
            {
#if ANDROID
                // Registered LifecycleEvents are triggered not only by the MainActivity. To avoid
                // running them from other activities the MainActivity will trigger them directly.
#elif WINDOWS
                var applicationEventHandler = new ApplicationEventHandler();
                events.AddWindows(lifeCycleBuilder => lifeCycleBuilder
                    .OnWindowCreated((window) => applicationEventHandler.OnWindowCreated(window))
                    .OnClosed((window, args) => applicationEventHandler.OnClosed(window, args)));
                var thisAppInstance = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent();
                thisAppInstance.Activated += applicationEventHandler.OnRedirected;
#endif
            });

        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddMudServices(config =>
        {
            config.SnackbarConfiguration.HideTransitionDuration = 250;
            config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.TopCenter;
            config.SnackbarConfiguration.ShowCloseIcon = false;
            config.SnackbarConfiguration.ShowTransitionDuration = 200;
            config.SnackbarConfiguration.SnackbarVariant = Variant.Filled;
            config.SnackbarConfiguration.VisibleStateDuration = 3500;
            config.SnackbarConfiguration.MaxDisplayedSnackbars = 4;
        });

        RegisterSharedServices(builder.Services);
        RegisterPlatformServices(builder.Services);

#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        //builder.Logging.AddDebug().SetMinimumLevel(LogLevel.Information);
#endif

#if ANDROID
        // Sleep/resume Blazor crashes were invisible in release logcat — route them there.
        DiagnosticLogging.Install();
        builder.Logging.AddProvider(DiagnosticLogging.CreateLoggerProvider());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
#endif

        MauiApp mauiApp = builder.Build();
        Ioc.Instance.Initialize(mauiApp.Services);
        return mauiApp;
    }

    internal static void RegisterSharedServices(IServiceCollection services)
    {
#if ANDROID
        MainApplication.InstallWTelegramLogger();
#else
        WTelegram.Helpers.Log = (level, message) =>
            System.Diagnostics.Debug.WriteLine("[WTelegram " + level + "] " + message);
#endif

        services.AddSingleton<ISynchronizationState>((serviceProvider) => _synchronizationState ?? (_synchronizationState = new SynchronizationState(
            serviceProvider.GetService<IMessengerService>())));

        services.AddSingleton<IMessengerService>((serviceProvider) => new MessengerService());
        services.AddSingleton<ISvgIconService>((serviceProvider) => new SvgIconService());
        services.AddSingleton<ILanguageService>((serviceProvider) => new LanguageService(
            new LanguageServiceResourceReader(), "SilentNotes", new LanguageCodeService().GetSystemLanguageCode()));
        services.AddSingleton<INoteRepositoryUpdater>((serviceProvider) => new NoteRepositoryUpdater());
        services.AddSingleton<IThemeService>((serviceProvider) => new ThemeService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IEnvironmentService>()));
        services.AddSingleton<IVersionService>((serviceProvider) => new VersionService());
        services.AddSingleton<ICloudStorageClientFactory>((serviceProvider) => new CloudStorageClientFactory());
        services.AddSingleton<IClipboardService>((serviceProvider) => new ClipboardService());
        services.AddSingleton<IClipboardSyncService>((serviceProvider) => new ClipboardSyncService(
            serviceProvider.GetService<IClipboardHistoryService>()));
        services.AddSingleton<IClipboardWebdavSyncService>((serviceProvider) => new ClipboardWebdavSyncService(
            serviceProvider.GetService<IClipboardHistoryService>(),
            serviceProvider.GetService<IWebdavFileService>(),
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IMessengerService>()));
        services.AddSingleton<IBookySyncService>((serviceProvider) => new BookySyncService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>(),
            serviceProvider.GetService<IMessengerService>()));
        services.AddSingleton<ISecretMigrationService>((serviceProvider) => new SecretMigrationService(
            serviceProvider.GetService<IDataProtectionService>()));
        services.AddSingleton<IAbroAiStoreService>((serviceProvider) => new AbroAiStoreService(
            serviceProvider.GetService<IDataProtectionService>()));
        services.AddSingleton<IAbroAiSyncService>((serviceProvider) => new AbroAiSyncService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IAbroAiStoreService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IAbroBookmarkStoreService>((serviceProvider) => new AbroBookmarkStoreService());
        services.AddSingleton<IAbroBookmarkSyncService>((serviceProvider) => new AbroBookmarkSyncService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IAbroBookmarkStoreService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IAbroHistoryStoreService>((serviceProvider) => new AbroHistoryStoreService());
        services.AddSingleton<IAbroHistorySyncService>((serviceProvider) => new AbroHistorySyncService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IAbroHistoryStoreService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IAbroTabsSyncService>((serviceProvider) => new AbroTabsSyncService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IAiActionService>((serviceProvider) => new AiActionService(
            serviceProvider.GetService<AbroAiChatClient>(),
            serviceProvider.GetService<IAbroAiStoreService>()));
        services.AddSingleton<INoteAttachmentService>((serviceProvider) => new NoteAttachmentService(
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<ISafeKeyService>(),
            serviceProvider.GetService<IDataProtectionService>(),
            serviceProvider.GetService<ICryptoRandomService>(),
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<INoteSnapshotService>((serviceProvider) => new NoteSnapshotService(
            serviceProvider.GetService<IDataProtectionService>(),
            serviceProvider.GetService<ICryptoRandomService>()));
        services.AddSingleton<AbroAiChatClient>((serviceProvider) => new AbroAiChatClient(
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<IAbroAdBlockService>((serviceProvider) => new AbroAdBlockService());
        services.AddSingleton<IAbroBrowserSettingsService>((serviceProvider) => new AbroBrowserSettingsService(
            serviceProvider.GetService<IDataProtectionService>()));
        services.AddSingleton<IAbroDownloadService>((serviceProvider) => new AbroDownloadService());
        services.AddSingleton<IWebdavQuickSaveService>((serviceProvider) => new WebdavQuickSaveService(
            serviceProvider.GetService<IWebdavFileService>(),
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<IInternetStateService>((serviceProvider) => new InternetStateService());
        services.AddSingleton<ISafeKeyService>((serviceProvider) => new SafeKeyService());
        services.AddSingleton<IPasswordVaultService>((serviceProvider) => new PasswordVaultService(
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<ICryptoRandomService>()));
        services.AddSingleton<IPasswordVaultSyncService>((serviceProvider) => new PasswordVaultSyncService(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IPasswordVaultService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IBiometricUnlockService>((serviceProvider) => new BiometricUnlockService(
            serviceProvider.GetService<IBiometricSecretStore>(),
            serviceProvider.GetService<IPasswordVaultService>()));
        services.AddSingleton<IFontService>((serviceProvider) => new FontService());
        services.AddSingleton<IPhoneSpamService>((serviceProvider) => new PhoneSpamService(
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<IAutomationRulesEngine>((serviceProvider) => new AutomationRulesEngine(
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<IMessengerService>(),
            serviceProvider.GetService<ITelegramService>(),
            serviceProvider.GetService<IMailService>(),
            serviceProvider.GetService<IAiActionService>()));
        services.AddSingleton<IAgendaService>((serviceProvider) => new AgendaService(
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<IDeviceCalendarService>(),
            serviceProvider.GetService<ISafeKeyService>()));
        services.AddSingleton<IMediaToolsService>((serviceProvider) => new SilentNotes.Services.MediaToolsService());

        services.AddSingleton<IManualBackupService>((serviceProvider) => new ManualBackupService(
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<IClipboardHistoryService>(),
            serviceProvider.GetService<IRssArticleCacheService>(),
            serviceProvider.GetService<IPasswordVaultService>(),
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<ICryptoRandomService>()));
        services.AddSingleton<ILanBridgeService>((serviceProvider) => new LanBridgeService(
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<IClipboardHistoryService>()));

        // Scoped services (some Blazor services like NavigationManager or IJSRuntime are scoped)
        // Workaround: It seems that scoped services are recreated when gotten from Ioc, therefore
        // we have to add them dynamically in MainLayout.razor.
        services.AddScoped<INavigationService>((serviceProvider) => new NavigationService(
            serviceProvider.GetService<NavigationManager>(),
            RouteNames.NoteRepository,
            serviceProvider.GetService<IMessengerService>()));
        services.AddScoped<INotificationService>((serviceProvider) => new NotificationService(
            serviceProvider.GetService<IFeedbackService>(),
            serviceProvider.GetService<ILanguageService>(),
            serviceProvider.GetService<ISettingsService>()));
    }

#if WINDOWS

    internal static void RegisterPlatformServices(IServiceCollection services)
    {
        services.AddSingleton<ICryptoRandomService>((serviceProvider) => new CryptoRandomService());
        services.AddSingleton<IBiometricSecretStore>((serviceProvider) => new UnsupportedBiometricSecretStore());
        services.AddSingleton<IDataProtectionService>((serviceProvider) => new DataProtectionService());
        services.AddSingleton<IXmlFileService>((serviceProvider) => new XmlFileService());
        services.AddSingleton<IEnvironmentService>((serviceProvider) => new EnvironmentService());
        services.AddSingleton<IClipboardHistoryService>((serviceProvider) => _clipboardHistory ??= new ClipboardHistoryService(
            serviceProvider.GetService<IXmlFileService>()));
        services.AddSingleton<IRssArticleCacheService>((serviceProvider) => new RssArticleCacheService());
        services.AddSingleton<IOcrService>((serviceProvider) => new NullOcrService());
        services.AddSingleton<IRepositoryStorageService>((serviceProvider) => new RepositoryStorageService(
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<ILanguageService>()));
        services.AddSingleton<ISettingsService>((serviceProvider) => new SettingsService(
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<IDataProtectionService>()));
        services.AddSingleton<INativeBrowserService>((serviceProvider) => new NativeBrowserService());
        services.AddSingleton<IAssistantService>((serviceProvider) => new AssistantService());
        services.AddSingleton<IFolderPickerService>((serviceProvider) => new FolderPickerService());
        services.AddSingleton<IFilePickerService>((serviceProvider) => new FilePickerService());
        services.AddSingleton<ISynchronizationService>((serviceProvider) => new SynchronizationService(
            serviceProvider.GetService<ISynchronizationState>()));
        services.AddSingleton<IBookmarkLinkCheckService>((serviceProvider) => new NullBookmarkLinkCheckService());
        services.AddSingleton<IManualBackupScheduleService>((serviceProvider) =>
        {
            var schedule = new ManualBackupScheduleService(
                serviceProvider.GetService<ISettingsService>(),
                serviceProvider.GetService<IManualBackupService>());
            schedule.EnsureScheduled();
            return schedule;
        });
        services.AddSingleton<ISecondaryBackgroundSyncSchedule>((serviceProvider) => new SecondaryBackgroundSyncSchedule());
        services.AddSingleton<ITelegramBackgroundCheckSchedule>((serviceProvider) => new TelegramBackgroundCheckSchedule());
        services.AddSingleton<IAgendaScheduleService>((serviceProvider) => new AgendaScheduleService());
        services.AddSingleton<ISharingService>((serviceProvider) => new SharingService());
        services.AddSingleton<IAttachmentFileService>((serviceProvider) => new AttachmentFileService());
        services.AddSingleton<IDeviceCalendarService>((serviceProvider) => new DeviceCalendarService());
        services.AddSingleton<IClockService>((serviceProvider) => new ClockService(
            serviceProvider.GetService<IXmlFileService>()));
        services.AddSingleton<IDeviceSmsService>((serviceProvider) => new DeviceSmsService());
        services.AddSingleton<IImageFileService>((serviceProvider) => new ImageFileService());
        services.AddSingleton<IImageEditorService>((serviceProvider) => new ImageEditorService());
        services.AddSingleton<IDocumentCropService>((serviceProvider) => new DocumentCropService());
        services.AddSingleton<IQrService>((serviceProvider) => new QrService());
        services.AddSingleton<IQrHistoryService>((serviceProvider) => new QrHistoryService(
            serviceProvider.GetService<IXmlFileService>()));
        services.AddSingleton<IAudioRecorderService>((serviceProvider) => new AudioRecorderService());
        services.AddSingleton<IScreenRecorderService>((serviceProvider) => new ScreenRecorderService());
        services.AddSingleton<IScreenshotGalleryService>((serviceProvider) => new ScreenshotGalleryService());
        services.AddSingleton<ICompassService>((serviceProvider) => new CompassService());
        services.AddSingleton<ISystemInfoService>((serviceProvider) => new SystemInfoService());
        services.AddSingleton<IWebdavFileService>((serviceProvider) => new WebdavFileService());
        services.AddSingleton<IDevicePhoneService>((serviceProvider) => new DevicePhoneService());
        services.AddSingleton<ICameraService>((serviceProvider) => new CameraService());
        services.AddSingleton<IMailService>((serviceProvider) => new MailService(
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<IDataProtectionService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IMediaPlayerService>((serviceProvider) => new MediaPlayerService());
        services.AddSingleton<IYtDlpDownloadService>((serviceProvider) => new YtDlpDownloadService());
        services.AddSingleton<IYtDlpDownloadPromptService>((serviceProvider) => new YtDlpDownloadPromptService());
        services.AddSingleton<IAbroBrowserService>((serviceProvider) => new AbroBrowserService());
        services.AddSingleton<IAbroAiChatLauncher>((serviceProvider) => new AbroAiChatLauncher());
        services.AddSingleton<IRecVoiceMemoLauncher>((serviceProvider) => new RecVoiceMemoLauncher());
        services.AddSingleton<IDocumentReaderService>((serviceProvider) => new DocumentReaderService());
        services.AddSingleton<ITelegramService>((serviceProvider) => new TelegramService(
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<IDataProtectionService>(),
            serviceProvider.GetService<IInternetStateService>()));

        services.AddScoped<IFeedbackService>((serviceProvider) => new FeedbackService(
            serviceProvider.GetService<ISnackbar>(),
            serviceProvider.GetService<ILanguageService>()));
    }

#elif ANDROID

    internal static void RegisterPlatformServices(IServiceCollection services)
    {
        services.AddSingleton<IAppContextService>((serviceProvider) => new AppContextService());
        services.AddSingleton<IBiometricSecretStore>((serviceProvider) => new BiometricSecretStore(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<ICryptoRandomService>((serviceProvider) => new CryptoRandomService());
        services.AddSingleton<IDataProtectionService>((serviceProvider) => new DataProtectionService(
            serviceProvider.GetService<ICryptoRandomService>()));
        services.AddSingleton<IXmlFileService>((serviceProvider) => new XmlFileService());
        services.AddSingleton<IEnvironmentService>((serviceProvider) => new EnvironmentService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IMessengerService>()));
        services.AddSingleton<IClipboardHistoryService>((serviceProvider) => _clipboardHistory ??= new ClipboardHistoryService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>()));
        services.AddSingleton<IRssArticleCacheService>((serviceProvider) => new RssArticleCacheService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IOcrService>((serviceProvider) => new OcrService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IRepositoryStorageService>((serviceProvider) => new RepositoryStorageService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<ILanguageService>()));
        services.AddSingleton<ISettingsService>((serviceProvider) => new SettingsService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<IDataProtectionService>()));
        services.AddSingleton<IActivityResultAwaiter>((ServiceProvider) => new ActivityResultAwaiter());
        services.AddSingleton<INativeBrowserService>((serviceProvider) => new NativeBrowserService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<IAssistantService>((serviceProvider) => new AssistantService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<IFolderPickerService>((serviceProvider) => new FolderPickerService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<IFilePickerService>((serviceProvider) => new FilePickerService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<ISynchronizationService>((serviceProvider) => new SynchronizationService(
            serviceProvider.GetService<ISynchronizationState>()));
        services.AddSingleton<IBookmarkLinkCheckService>((serviceProvider) => new BookmarkLinkCheckService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IManualBackupScheduleService>((serviceProvider) => new AndroidManualBackupScheduleService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<ISettingsService>(),
            serviceProvider.GetService<IManualBackupService>()));
        services.AddSingleton<ISecondaryBackgroundSyncSchedule>((serviceProvider) => new AndroidSecondaryBackgroundSyncSchedule(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<ITelegramBackgroundCheckSchedule>((serviceProvider) => new AndroidTelegramBackgroundCheckSchedule(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<IRssKeywordNotifier>((serviceProvider) => new RssKeywordNotifier(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IAgendaScheduleService>((serviceProvider) => new AndroidAgendaScheduleService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<ISharingService>((serviceProvider) => new SharingService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IAttachmentFileService>((serviceProvider) => new AttachmentFileService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IDeviceCalendarService>((serviceProvider) => new DeviceCalendarService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IClockService>((serviceProvider) => new ClockService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>()));
        services.AddSingleton<IDeviceSmsService>((serviceProvider) => new DeviceSmsService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<IImageFileService>((serviceProvider) => new ImageFileService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IImageEditorService>((serviceProvider) => new ImageEditorService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IDocumentCropService>((serviceProvider) => new DocumentCropService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<IQrService>((serviceProvider) => new QrService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IQrHistoryService>((serviceProvider) => new QrHistoryService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>()));
        services.AddSingleton<IAudioRecorderService>((serviceProvider) => new AudioRecorderService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IScreenRecorderService>((serviceProvider) => new ScreenRecorderService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<IScreenshotGalleryService>((serviceProvider) => new ScreenshotGalleryService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<ICompassService>((serviceProvider) => new CompassService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<ISystemInfoService>((serviceProvider) => new SystemInfoService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IWebdavFileService>((serviceProvider) => new WebdavFileService(
            serviceProvider.GetService<IAppContextService>()));
        services.AddSingleton<IDevicePhoneService>((serviceProvider) => new DevicePhoneService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IRepositoryStorageService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<ICameraService>((serviceProvider) => new CameraService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>(),
            serviceProvider.GetService<IQrService>(),
            serviceProvider.GetService<IQrHistoryService>()));
        services.AddSingleton<IMailService>((serviceProvider) => new MailService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<IDataProtectionService>(),
            serviceProvider.GetService<ICloudStorageClientFactory>()));
        services.AddSingleton<IMediaPlayerService>((serviceProvider) => new MediaPlayerService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>(),
            serviceProvider.GetService<IEnvironmentService>()));
        services.AddSingleton<IYtDlpDownloadService>((serviceProvider) => new YtDlpDownloadService(
            serviceProvider.GetService<IMediaToolsService>(),
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<ISettingsService>()));
        services.AddSingleton<IYtDlpDownloadPromptService>((serviceProvider) => new YtDlpDownloadPromptService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IYtDlpDownloadService>()));
        services.AddSingleton<IAbroBrowserService>((serviceProvider) => new AbroBrowserService());
        services.AddSingleton<IAbroAiChatLauncher>((serviceProvider) => new AbroAiChatLauncher());
        services.AddSingleton<IRecVoiceMemoLauncher>((serviceProvider) => new RecVoiceMemoLauncher());
        services.AddSingleton<IDocumentReaderService>((serviceProvider) => new DocumentReaderService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IActivityResultAwaiter>()));
        services.AddSingleton<ITelegramService>((serviceProvider) => new TelegramService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<IXmlFileService>(),
            serviceProvider.GetService<IDataProtectionService>(),
            serviceProvider.GetService<IInternetStateService>()));

        services.AddScoped<IFeedbackService>((serviceProvider) => new FeedbackService(
            serviceProvider.GetService<IAppContextService>(),
            serviceProvider.GetService<ISnackbar>(),
            serviceProvider.GetService<ILanguageService>()));
    }

#endif
}
