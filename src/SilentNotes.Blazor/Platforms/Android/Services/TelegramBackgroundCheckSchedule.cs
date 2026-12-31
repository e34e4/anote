// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Android.Content;
using Android.Runtime;
using AndroidX.Concurrent.Futures;
using AndroidX.Work;
using Google.Common.Util.Concurrent;
using Java.Util.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Services;

namespace SilentNotes.Platforms.Services
{
    /// <summary>
    /// Registers a periodic Android WorkManager job that wakes up Telegram briefly to fetch
    /// missed updates and post system notifications for mentions/replies and unmuted chats.
    /// </summary>
    internal sealed class AndroidTelegramBackgroundCheckSchedule : TelegramBackgroundCheckSchedule
    {
        /// <summary>Unique WorkManager name for the periodic Telegram background check.</summary>
        public const string WorkName = "anote-telegram-background-check";

        private readonly IAppContextService _appContext;
        private readonly ISettingsService _settingsService;

        public AndroidTelegramBackgroundCheckSchedule(IAppContextService appContext, ISettingsService settingsService)
        {
            _appContext = appContext;
            _settingsService = settingsService;
            try
            {
                EnsureScheduled();
            }
            catch (Exception)
            {
            }
        }

        /// <inheritdoc/>
        public override void EnsureScheduled()
        {
            UpdateWork(resetBackgroundWork: false);
        }

        /// <inheritdoc/>
        public override void Reschedule()
        {
            UpdateWork(resetBackgroundWork: true);
        }

        private void UpdateWork(bool resetBackgroundWork)
        {
            Context context = _appContext?.Context;
            if (context == null)
                return;

            WorkManager manager = WorkManager.GetInstance(context);
            int configuredMinutes = _settingsService?.LoadSettingsOrDefault()?.TelegramBackgroundCheckIntervalMinutes
                ?? DefaultIntervalMinutes;
            int minutes = NormalizeIntervalMinutes(configuredMinutes);
            if (minutes <= 0)
            {
                manager.CancelUniqueWork(WorkName);
                return;
            }

            PeriodicWorkRequest request = new PeriodicWorkRequest.Builder(
                    typeof(TelegramBackgroundCheckWorker),
                    minutes,
                    TimeUnit.Minutes)
                .AddTag(WorkName)
                .SetConstraints(new Constraints.Builder().SetRequiredNetworkType(NetworkType.Connected).Build())
                .Build();

            ExistingPeriodicWorkPolicy policy = resetBackgroundWork
                ? ExistingPeriodicWorkPolicy.Update
                : ExistingPeriodicWorkPolicy.Keep;
            manager.EnqueueUniquePeriodicWork(WorkName, policy, request);
        }
    }

    /// <summary>
    /// Periodic worker that runs a short Telegram background update check and posts notifications.
    /// </summary>
    public sealed class TelegramBackgroundCheckWorker : ListenableWorker, CallbackToFutureAdapter.IResolver
    {
        private readonly Context _appContext;

        public TelegramBackgroundCheckWorker(IntPtr javaReference, JniHandleOwnership transfer)
            : base(javaReference, transfer)
        {
        }

        public TelegramBackgroundCheckWorker(Context appContext, WorkerParameters workerParams)
            : base(appContext, workerParams)
        {
            _appContext = appContext;
        }

        public override IListenableFuture StartWork()
        {
            return CallbackToFutureAdapter.GetFuture(this);
        }

        public Java.Lang.Object AttachCompleter(CallbackToFutureAdapter.Completer completer)
        {
            Task.Run(async () =>
            {
                try
                {
                    if (_appContext != null)
                    {
                        await RunCheckAsync(_appContext).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                    // Always signal success so WorkManager does not retry in a tight loop.
                }

                completer.Set(Result.InvokeSuccess());
            });
            return AndroidTelegramBackgroundCheckSchedule.WorkName;
        }

        private static async Task RunCheckAsync(Context context)
        {
            ServiceCollection services = new ServiceCollection();
            MauiProgram.RegisterSharedServices(services);
            MauiProgram.RegisterPlatformServices(services);
            using ServiceProvider serviceProvider = services.BuildServiceProvider();
            serviceProvider.GetService<IAppContextService>()?.InitializeWithContextOnly(context);

            int configuredMinutes = serviceProvider.GetService<ISettingsService>()?.LoadSettingsOrDefault()?.TelegramBackgroundCheckIntervalMinutes
                ?? TelegramBackgroundCheckSchedule.DefaultIntervalMinutes;
            if (TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(configuredMinutes) <= 0)
                return;

            ITelegramService telegramService = serviceProvider.GetService<ITelegramService>();
            if (telegramService != null)
                await telegramService.CheckBackgroundUpdatesAsync().ConfigureAwait(false);
        }
    }
}
