// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using Android.App;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Models;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;

namespace SilentNotes
{
    /// <summary>
    /// One-shot alarms for the daily agenda notification and for calendar-start / follow-up rules.
    /// Each firing schedules the next alarm, including after reboot via <see cref="BootReceiver"/>.
    /// </summary>
    internal static class AgendaAlarmScheduler
    {
        public const string ActionDaily = "app.anote.agenda.DAILY";
        public const string ActionTick = "app.anote.agenda.TICK";

        private const int DailyRequestCode = 7410;
        private const int TickRequestCode = 7411;
        private static readonly long TickDelayMs = 15L * 60L * 1000L;

        /// <summary>Rebuilds both alarms from the settings currently on disk.</summary>
        public static void Reschedule(Context context)
        {
            if (context == null)
                return;

            SettingsModel settings = LoadSettings(context);
            AlarmManager manager = Manager(context);
            if (manager == null)
                return;

            PendingIntent daily = AlarmPending(context, ActionDaily, DailyRequestCode);
            PendingIntent tick = AlarmPending(context, ActionTick, TickRequestCode);
            if (settings != null && settings.AgendaDailyNotificationEnabled)
                SetDaily(manager, settings.AgendaNotificationHour, daily);
            else
                manager.Cancel(daily);

            if (WantsTick(settings))
                SetTick(manager, tick);
            else
                manager.Cancel(tick);
        }

        /// <summary>Arms the next daily notification after one has fired.</summary>
        public static void ScheduleNextDaily(Context context)
        {
            if (context == null)
                return;
            SettingsModel settings = LoadSettings(context);
            AlarmManager manager = Manager(context);
            if (manager == null)
                return;
            PendingIntent daily = AlarmPending(context, ActionDaily, DailyRequestCode);
            if (settings != null && settings.AgendaDailyNotificationEnabled)
                SetDaily(manager, settings.AgendaNotificationHour, daily);
            else
                manager.Cancel(daily);
        }

        /// <summary>Arms the next rules check after one has fired.</summary>
        public static void ScheduleNextTick(Context context)
        {
            if (context == null)
                return;
            SettingsModel settings = LoadSettings(context);
            AlarmManager manager = Manager(context);
            if (manager == null)
                return;
            PendingIntent tick = AlarmPending(context, ActionTick, TickRequestCode);
            if (WantsTick(settings))
                SetTick(manager, tick);
            else
                manager.Cancel(tick);
        }

        internal static bool WantsTick(SettingsModel settings)
        {
            if (settings?.AutomationRules == null)
                return false;
            foreach (AutomationRuleModel rule in settings.AutomationRules)
            {
                if (rule == null || !rule.Enabled)
                    continue;
                if (string.Equals(rule.TriggerType, AutomationTriggerTypes.CalendarEventStarting, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rule.TriggerType, AutomationTriggerTypes.ContactFollowUpDue, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static void SetDaily(AlarmManager manager, int hour, PendingIntent pending)
        {
            if (hour < 0 || hour > 23)
                hour = 8;
            DateTime now = DateTime.Now;
            DateTime next = new DateTime(now.Year, now.Month, now.Day, hour, 0, 0, DateTimeKind.Local);
            if (next <= now)
                next = next.AddDays(1);
            long when = new DateTimeOffset(next).ToUnixTimeMilliseconds();
            TrySetExact(manager, when, pending);
        }

        private static void SetTick(AlarmManager manager, PendingIntent pending)
        {
            long when = Java.Lang.JavaSystem.CurrentTimeMillis() + TickDelayMs;
            TrySetExact(manager, when, pending);
        }

        private static void TrySetExact(AlarmManager manager, long whenMs, PendingIntent pending)
        {
            try
            {
                if (Android.OS.Build.VERSION.SdkInt >= BuildVersionCodes.M)
                    manager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, whenMs, pending);
                else
                    manager.Set(AlarmType.RtcWakeup, whenMs, pending);
            }
            catch (Exception)
            {
                manager.Set(AlarmType.RtcWakeup, whenMs, pending);
            }
        }

        private static AlarmManager Manager(Context context)
        {
            return (AlarmManager)context.GetSystemService(Context.AlarmService);
        }

        private static PendingIntent AlarmPending(Context context, string action, int requestCode)
        {
            var intent = new Intent(context, typeof(AgendaAlarmReceiver));
            intent.SetAction(action);
            PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent;
            if (Android.OS.Build.VERSION.SdkInt >= BuildVersionCodes.M)
                flags |= PendingIntentFlags.Immutable;
            return PendingIntent.GetBroadcast(context, requestCode, intent, flags);
        }

        private static SettingsModel LoadSettings(Context context)
        {
            try
            {
                using AgendaAndroidHost host = AgendaAndroidHost.Open(context);
                return host?.Provider?.GetService<ISettingsService>()?.LoadSettingsOrDefault();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>Opens the running app services, or a short-lived copy when a broadcast runs alone.</summary>
    internal sealed class AgendaAndroidHost : IDisposable
    {
        private readonly ServiceProvider _owned;

        private AgendaAndroidHost(IServiceProvider provider, ServiceProvider owned)
        {
            Provider = provider;
            _owned = owned;
        }

        public IServiceProvider Provider { get; }

        public static AgendaAndroidHost Open(Context context)
        {
            try
            {
                if (Ioc.Instance.GetService<ISettingsService>() != null)
                    return new AgendaAndroidHost(Ioc.Instance, null);
            }
            catch (Exception)
            {
            }

            if (context == null)
                return new AgendaAndroidHost(null, null);

            var services = new ServiceCollection();
            MauiProgram.RegisterSharedServices(services);
            MauiProgram.RegisterPlatformServices(services);
            ServiceProvider provider = services.BuildServiceProvider();
            provider.GetService<IAppContextService>()?.InitializeWithContextOnly(context.ApplicationContext ?? context);
            return new AgendaAndroidHost(provider, provider);
        }

        public void Dispose()
        {
            _owned?.Dispose();
        }
    }
}
