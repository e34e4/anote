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
    /// Registers a periodic Android WorkManager job that syncs notes (when auto-sync allows it)
    /// plus Booky, the password vault, Abro tabs, and RSS on an unmetered network.
    /// </summary>
    internal sealed class AndroidSecondaryBackgroundSyncSchedule : SecondaryBackgroundSyncSchedule
    {
        /// <summary>Unique WorkManager name for the periodic secondary sync.</summary>
        public const string WorkName = "anote-secondary-sync";

        private readonly IAppContextService _appContext;
        private readonly ISettingsService _settingsService;

        public AndroidSecondaryBackgroundSyncSchedule(IAppContextService appContext, ISettingsService settingsService)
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
            bool enabled = _settingsService?.LoadSettingsOrDefault()?.BackgroundSyncSecondaryStores ?? false;
            if (!enabled)
            {
                manager.CancelUniqueWork(WorkName);
                return;
            }

            int minutes = Math.Max(15, BackgroundSecondarySync.IntervalHours * 60);
            PeriodicWorkRequest request = new PeriodicWorkRequest.Builder(
                    typeof(SecondaryBackgroundSyncWorker),
                    minutes,
                    TimeUnit.Minutes)
                .AddTag(WorkName)
                .SetConstraints(new Constraints.Builder().SetRequiredNetworkType(NetworkType.Unmetered).Build())
                .Build();

            ExistingPeriodicWorkPolicy policy = resetBackgroundWork
                ? ExistingPeriodicWorkPolicy.Update
                : ExistingPeriodicWorkPolicy.Keep;
            manager.EnqueueUniquePeriodicWork(WorkName, policy, request);
        }
    }

    /// <summary>
    /// Builds the independent service container used by Android background sync.
    /// </summary>
    internal static class AndroidBackgroundSyncHost
    {
        public static async Task RunAsync(Context context, bool syncNotes, bool releaseSynchronizationState)
        {
            if (context == null)
                return;

            ServiceCollection services = new ServiceCollection();
            MauiProgram.RegisterSharedServices(services);
            MauiProgram.RegisterPlatformServices(services);
            ServiceProvider serviceProvider = services.BuildServiceProvider();
            ISynchronizationState synchronizationState = serviceProvider.GetService<ISynchronizationState>();
            try
            {
                serviceProvider.GetService<IAppContextService>()?.InitializeWithContextOnly(context);
                await BackgroundSecondarySync.RunAsync(serviceProvider, syncNotes).ConfigureAwait(false);
            }
            finally
            {
                // Only the shutdown path owns the running flag. A periodic pass must not clear
                // a synchronization the open app started.
                if (releaseSynchronizationState)
                    synchronizationState?.StopSynchronizationState();
            }
        }
    }

    /// <summary>
    /// Periodic worker. It syncs notes when auto-sync allows it, then the secondary stores on Wi-Fi.
    /// </summary>
    public sealed class SecondaryBackgroundSyncWorker : ListenableWorker, CallbackToFutureAdapter.IResolver
    {
        private readonly Context _appContext;

        public SecondaryBackgroundSyncWorker(IntPtr javaReference, JniHandleOwnership transfer)
            : base(javaReference, transfer)
        {
        }

        public SecondaryBackgroundSyncWorker(Context appContext, WorkerParameters workerParams)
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
                        await AndroidBackgroundSyncHost.RunAsync(_appContext, syncNotes: true, releaseSynchronizationState: false).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Always signal success so WorkManager does not retry a user-visible failure in a loop.
                }

                completer.Set(Result.InvokeSuccess());
            });
            return AndroidSecondaryBackgroundSyncSchedule.WorkName;
        }
    }
}
