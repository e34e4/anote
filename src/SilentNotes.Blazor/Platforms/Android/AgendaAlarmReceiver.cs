// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;

namespace SilentNotes
{
    /// <summary>Handles the daily agenda notification and the background automation check.</summary>
    [BroadcastReceiver(Enabled = true, Exported = false)]
    [IntentFilter(new[] { AgendaAlarmScheduler.ActionDaily, AgendaAlarmScheduler.ActionTick })]
    public class AgendaAlarmReceiver : BroadcastReceiver
    {
        /// <inheritdoc/>
        public override void OnReceive(Context context, Intent intent)
        {
            if (context == null || intent?.Action == null)
                return;

            try
            {
                bool daily = string.Equals(intent.Action, AgendaAlarmScheduler.ActionDaily, StringComparison.Ordinal);
                bool tick = string.Equals(intent.Action, AgendaAlarmScheduler.ActionTick, StringComparison.Ordinal);
                if (!daily && !tick)
                    return;

                // Arm the next alarm before the refresh, so a failure there does not drop the schedule.
                if (daily)
                    AgendaAlarmScheduler.ScheduleNextDaily(context);
                if (tick)
                    AgendaAlarmScheduler.ScheduleNextTick(context);

                // Hold the process until Telegram, mail, or AI actions finish.
                PendingResult pending = GoAsync();
                Task.Run(async () =>
                {
                    try
                    {
                        await AgendaWidgetRefresh.RefreshAsync(context, runAutomations: true, showDailyNotification: daily)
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
            catch (Exception)
            {
            }
        }
    }
}
