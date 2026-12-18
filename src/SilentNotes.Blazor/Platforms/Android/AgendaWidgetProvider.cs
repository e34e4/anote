// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;

namespace SilentNotes
{
    /// <summary>
    /// Home-screen widget listing today's calendar events, due notes, and contact follow-ups.
    /// </summary>
    [BroadcastReceiver(
        Name = "app.anote.AgendaWidgetProvider",
        Label = "@string/widget_agenda_label",
        Exported = true)]
    [IntentFilter(new[] { AppWidgetManager.ActionAppwidgetUpdate })]
    [MetaData("android.appwidget.provider", Resource = "@xml/widget_agenda_info")]
    public class AgendaWidgetProvider : AppWidgetProvider
    {
        /// <inheritdoc/>
        public override void OnUpdate(Context context, AppWidgetManager appWidgetManager, int[] appWidgetIds)
        {
            PendingResult pending = GoAsync();
            Task.Run(async () =>
            {
                try
                {
                    await AgendaWidgetRefresh.RefreshAsync(context, runAutomations: true, showDailyNotification: false)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                finally
                {
                    try
                    {
                        pending.Finish();
                    }
                    catch (Exception)
                    {
                    }
                }
            });
        }

        /// <summary>Refreshes every agenda widget.</summary>
        public static void RefreshAll(Context context)
        {
            AgendaWidgetRefresh.Refresh(context, runAutomations: false, showDailyNotification: false);
        }
    }
}
