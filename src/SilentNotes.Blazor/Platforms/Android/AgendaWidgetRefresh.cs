// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Android.App;
using Microsoft.Extensions.DependencyInjection;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Android.Widget;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace SilentNotes
{
    /// <summary>Paints the agenda widget, posts the daily notification, and runs agenda automations.</summary>
    internal static class AgendaWidgetRefresh
    {
        public static void Refresh(Context context, bool runAutomations, bool showDailyNotification)
        {
            try
            {
                RefreshAsync(context, runAutomations, showDailyNotification).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Paints widgets, optionally posts the daily notification, and waits for agenda rules.
        /// The host stays alive until network actions finish.
        /// </summary>
        public static async Task RefreshAsync(Context context, bool runAutomations, bool showDailyNotification)
        {
            if (context == null)
                return;

            try
            {
                using AgendaAndroidHost host = AgendaAndroidHost.Open(context);
                IServiceProvider provider = host?.Provider;
                IAgendaService agenda = provider?.GetService<IAgendaService>();
                ISettingsService settingsService = provider?.GetService<ISettingsService>();
                SettingsModel settings = settingsService?.LoadSettingsOrDefault();
                IReadOnlyList<AgendaItem> items = agenda == null
                    ? Array.Empty<AgendaItem>()
                    : await agenda.GetTodayAsync(includeOpenSafeNotes: false).ConfigureAwait(false)
                        ?? Array.Empty<AgendaItem>();

                UpdateWidgets(context, AgendaComposer.FormatWidgetText(items));
                if (showDailyNotification
                    && settings != null
                    && settings.AgendaDailyNotificationEnabled
                    && items.Count > 0)
                {
                    ShowNotification(context, items);
                }

                if (runAutomations)
                {
                    await AgendaAutomationRunner.DispatchAsync(
                        settingsService,
                        provider?.GetService<IAutomationRulesEngine>(),
                        items,
                        DateTime.Now).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
        }

        private static void UpdateWidgets(Context context, string text)
        {
            var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(AgendaWidgetProvider)));
            AppWidgetManager manager = AppWidgetManager.GetInstance(context);
            int[] ids = manager?.GetAppWidgetIds(component);
            if (ids == null || ids.Length == 0)
                return;

            foreach (int id in ids)
            {
                var views = new RemoteViews(context.PackageName, Resource.Layout.widget_agenda);
                views.SetTextViewText(Resource.Id.agenda_title, DateTime.Now.ToString("ddd d MMM"));
                views.SetTextViewText(Resource.Id.agenda_body, text ?? string.Empty);
                PendingIntent open = OpenAgenda(context, id);
                views.SetOnClickPendingIntent(Resource.Id.agenda_root, open);
                views.SetOnClickPendingIntent(Resource.Id.agenda_title, open);
                views.SetOnClickPendingIntent(Resource.Id.agenda_body, open);
                manager.UpdateAppWidget(id, views);
            }
        }

        private static void ShowNotification(Context context, IReadOnlyList<AgendaItem> items)
        {
            NotificationChannels.CreateAll(context);
            string summary = AgendaComposer.FormatNotificationSummary(items);
            string body = AgendaComposer.FormatWidgetText(items, 8);
            Notification.Builder builder = AppNotifications.CreateBuilder(context, NotificationChannels.AgendaChannelId);
            builder.SetContentTitle("Agenda");
            builder.SetContentText(summary);
            builder.SetStyle(new Notification.BigTextStyle().BigText(body));
            builder.SetSmallIcon(AppNotifications.SmallIcon(context));
            builder.SetAutoCancel(true);
            builder.SetContentIntent(OpenAgenda(context, AppNotifications.AgendaNotificationId));
            AppNotifications.GetManager(context)?.Notify(AppNotifications.AgendaNotificationId, builder.Build());
        }

        private static PendingIntent OpenAgenda(Context context, int requestCode)
        {
            var intent = new Intent(context, typeof(MainActivity));
            intent.PutExtra(Platforms.FloatingButtonAccessibilityService.ExtraOpenRoute, RouteNames.Agenda);
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop | ActivityFlags.ReorderToFront);
            PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                flags |= PendingIntentFlags.Immutable;
            return PendingIntent.GetActivity(context, 7600 + requestCode, intent, flags);
        }
    }
}
