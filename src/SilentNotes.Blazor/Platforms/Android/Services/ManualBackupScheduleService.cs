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
using SilentNotes;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace SilentNotes.Platforms.Services
{
    /// <summary>
    /// Runs scheduled backups while aNote is open and registers an Android WorkManager job
    /// so a due backup can also run after the process has been closed.
    /// </summary>
    internal sealed class AndroidManualBackupScheduleService : ManualBackupScheduleService
    {
        /// <summary>Unique WorkManager name for the periodic backup.</summary>
        public const string WorkName = "anote-manual-backup";

        private readonly IAppContextService _appContext;
        private readonly ISettingsService _settingsService;

        public AndroidManualBackupScheduleService(
            IAppContextService appContext,
            ISettingsService settingsService,
            IManualBackupService backupService)
            : base(settingsService, backupService)
        {
            _appContext = appContext;
            _settingsService = settingsService;
            EnsureScheduled();
        }

        /// <inheritdoc/>
        protected override void Apply(bool resetBackgroundWork)
        {
            base.Apply(resetBackgroundWork);
            try
            {
                UpdateWork(resetBackgroundWork);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Backup", "Could not update the backup schedule", ex);
            }
        }

        private void UpdateWork(bool resetBackgroundWork)
        {
            Context context = _appContext?.Context;
            if (context == null)
                return;

            WorkManager manager = WorkManager.GetInstance(context);
            SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
            if (settings == null || !settings.ManualBackupScheduleEnabled)
            {
                manager.CancelUniqueWork(WorkName);
                return;
            }

            int hours = settings.ManualBackupIntervalHours < 1 ? 24 : settings.ManualBackupIntervalHours;
            int minutes = Math.Max(15, hours * 60);
            PeriodicWorkRequest request = new PeriodicWorkRequest.Builder(
                    typeof(ManualBackupWorker),
                    minutes,
                    TimeUnit.Minutes)
                .AddTag(WorkName)
                .Build();

            // Update replaces a previous interval. Keep leaves a job that is already counting down.
            ExistingPeriodicWorkPolicy policy = resetBackgroundWork
                ? ExistingPeriodicWorkPolicy.Update
                : ExistingPeriodicWorkPolicy.Keep;
            manager.EnqueueUniquePeriodicWork(WorkName, policy, request);
        }
    }

    /// <summary>
    /// WorkManager worker that creates a local backup when the saved schedule says one is due.
    /// </summary>
    public sealed class ManualBackupWorker : ListenableWorker, CallbackToFutureAdapter.IResolver
    {
        private readonly Context _appContext;

        public ManualBackupWorker(IntPtr javaReference, JniHandleOwnership transfer)
            : base(javaReference, transfer)
        {
        }

        public ManualBackupWorker(Context appContext, WorkerParameters workerParams)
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
                        await RunScheduledBackupAsync(_appContext);
                }
                catch (Exception)
                {
                    // Always signal success so WorkManager does not retry a user-configuration failure.
                }

                completer.Set(Result.InvokeSuccess());
            });
            return AndroidManualBackupScheduleService.WorkName;
        }

        private static async Task RunScheduledBackupAsync(Context appContext)
        {
            ServiceCollection services = new ServiceCollection();
            MauiProgram.RegisterSharedServices(services);
            MauiProgram.RegisterPlatformServices(services);
            using (ServiceProvider serviceProvider = services.BuildServiceProvider())
            {
                IAppContextService appContextService = serviceProvider.GetService<IAppContextService>();
                appContextService?.InitializeWithContextOnly(appContext);

                IManualBackupService backup = serviceProvider.GetService<IManualBackupService>();
                if (backup == null)
                    return;
                await backup.RunScheduledBackupIfDueAsync();
            }
        }
    }
}
