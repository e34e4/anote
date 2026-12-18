// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using Android.Provider;
using Android.Telecom;
using AndroidX.Core.Content;
using SilentNotes.Models;
using SilentNotes.Services;

namespace SilentNotes
{
    /// <summary>
    /// BroadcastReceiver invoked by Android Telecom when aNote is the default Phone (dialer) app
    /// and a missed call occurs (or when missed call notifications should be cleared).
    /// Tapping the notification opens aNote directly to the Phone tab's Call History and scrolls
    /// to that missed call without placing a call.
    /// </summary>
    [BroadcastReceiver(Enabled = true, Exported = true)]
    [IntentFilter(new[] { "android.telecom.action.SHOW_MISSED_CALLS_NOTIFICATION" })]
    public class MissedCallReceiver : BroadcastReceiver
    {
        public const string ExtraOpenCallHistory = "anote_open_call_history";
        public const string ExtraCallLogId = "anote_call_log_id";
        public const string ExtraCallNumber = "anote_call_number";

        /// <inheritdoc/>
        public override void OnReceive(Context context, Intent intent)
        {
            if (context == null || intent == null)
                return;

            if (!string.Equals(intent.Action, TelecomManager.ActionShowMissedCallsNotification, StringComparison.Ordinal))
                return;

            try
            {
                int count = intent.GetIntExtra(TelecomManager.ExtraNotificationCount, 0);
                if (count <= 0)
                {
                    AppNotifications.GetManager(context)?.Cancel(AppNotifications.MissedCallNotificationId);
                    return;
                }

                string number = intent.GetStringExtra(TelecomManager.ExtraNotificationPhoneNumber);
                long callLogId = 0;
                string cachedName = null;

                TryLookupLatestMissedCall(context, number, out callLogId, out string logNumber, out cachedName);
                if (string.IsNullOrWhiteSpace(number) && !string.IsNullOrWhiteSpace(logNumber))
                    number = logNumber;

                string displayName = FindContactNameInRepository(number);
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = cachedName;

                ShowMissedCallNotification(context, count, callLogId, number, displayName);
                RunMissedCallAutomation(number, displayName);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Cancels aNote's missed call notification and notifies Telecom (when aNote is default dialer)
        /// so the system missed call counter stays cleared.
        /// </summary>
        internal static void DismissMissedCallNotification(Context context)
        {
            if (context == null)
                return;

            try
            {
                AppNotifications.GetManager(context)?.Cancel(AppNotifications.MissedCallNotificationId);
            }
            catch (Exception)
            {
            }

            try
            {
                var telecom = (TelecomManager)context.GetSystemService(Context.TelecomService);
                if (telecom != null &&
                    string.Equals(telecom.DefaultDialerPackage, context.PackageName, StringComparison.OrdinalIgnoreCase))
                {
                    telecom.CancelMissedCallsNotification();
                }
            }
            catch (Exception)
            {
            }
        }

        private static void ShowMissedCallNotification(
            Context context,
            int count,
            long callLogId,
            string number,
            string displayName)
        {
            NotificationChannels.CreateAll(context);

            string title = (count > 1) ? $"{count} missed calls" : "Missed call";
            string contentText;
            if (!string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(number))
                contentText = $"{displayName} ({number})";
            else if (!string.IsNullOrWhiteSpace(displayName))
                contentText = displayName;
            else if (!string.IsNullOrWhiteSpace(number))
                contentText = number;
            else
                contentText = "Tap to view call history";

            PendingIntent openIntent = BuildOpenCallHistoryIntent(context, callLogId, number);

            Notification.Builder builder = AppNotifications.CreateBuilder(context, NotificationChannels.MissedCallChannelId);
            builder.SetContentTitle(title);
            builder.SetContentText(contentText);
            builder.SetSmallIcon(AppNotifications.SmallIcon(context));
            builder.SetCategory(Notification.CategoryCall);
            builder.SetPriority((int)NotificationPriority.High);
            builder.SetAutoCancel(true);
            builder.SetContentIntent(openIntent);

            AppNotifications.GetManager(context)?.Notify(AppNotifications.MissedCallNotificationId, builder.Build());
        }

        private static PendingIntent BuildOpenCallHistoryIntent(Context context, long callLogId, string number)
        {
            var intent = new Intent(context, typeof(MainActivity));
            intent.SetAction(Intent.ActionView);
            intent.PutExtra(ExtraOpenCallHistory, true);
            if (callLogId > 0)
                intent.PutExtra(ExtraCallLogId, callLogId);
            if (!string.IsNullOrWhiteSpace(number))
                intent.PutExtra(ExtraCallNumber, number);
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);

            var flags = PendingIntentFlags.UpdateCurrent;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                flags |= PendingIntentFlags.Immutable;
            return PendingIntent.GetActivity(context, AppNotifications.MissedCallNotificationId, intent, flags);
        }

        private static void TryLookupLatestMissedCall(
            Context context,
            string preferredNumber,
            out long callLogId,
            out string number,
            out string cachedName)
        {
            callLogId = 0;
            number = null;
            cachedName = null;

            if (ContextCompat.CheckSelfPermission(context, global::Android.Manifest.Permission.ReadCallLog) != Permission.Granted)
                return;

            try
            {
                using ICursor cursor = context.ContentResolver.Query(
                    CallLog.Calls.ContentUri,
                    new[]
                    {
                        CallLog.Calls.InterfaceConsts.Id,
                        CallLog.Calls.Number,
                        CallLog.Calls.CachedName,
                    },
                    CallLog.Calls.Type + "=?",
                    new[] { ((int)global::Android.Provider.CallType.Missed).ToString() },
                    CallLog.Calls.Date + " DESC");

                if (cursor == null)
                    return;

                int idIdx = cursor.GetColumnIndex(CallLog.Calls.InterfaceConsts.Id);
                int numIdx = cursor.GetColumnIndex(CallLog.Calls.Number);
                int nameIdx = cursor.GetColumnIndex(CallLog.Calls.CachedName);
                string preferredNorm = NormalizePhoneDigits(preferredNumber);

                int scanned = 0;
                while (cursor.MoveToNext() && scanned < 15)
                {
                    scanned++;
                    long rowId = (idIdx >= 0) ? cursor.GetLong(idIdx) : 0;
                    string rowNum = (numIdx >= 0) ? cursor.GetString(numIdx) : null;
                    string rowName = (nameIdx >= 0) ? cursor.GetString(nameIdx) : null;

                    if (callLogId == 0)
                    {
                        callLogId = rowId;
                        number = rowNum;
                        cachedName = rowName;
                    }

                    if (!string.IsNullOrEmpty(preferredNorm))
                    {
                        string rowNorm = NormalizePhoneDigits(rowNum);
                        if (!string.IsNullOrEmpty(rowNorm) && rowNorm == preferredNorm)
                        {
                            callLogId = rowId;
                            number = rowNum;
                            cachedName = rowName;
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static void RunMissedCallAutomation(string number, string displayName)
        {
            try
            {
                IAutomationRulesEngine engine = Ioc.Instance.GetService<IAutomationRulesEngine>();
                string who = string.IsNullOrWhiteSpace(displayName) ? number : displayName;
                engine?.Evaluate(
                    AutomationTriggerTypes.MissedCall,
                    new AutomationRuleContext
                    {
                        SmsPhone = number,
                        CallerName = displayName,
                        Source = who,
                        AppendText = string.IsNullOrWhiteSpace(number) ? (who ?? "Missed call") : (who + "\n" + number),
                    });
            }
            catch (Exception)
            {
            }
        }

        private static string FindContactNameInRepository(string number)
        {
            try
            {
                string norm = NormalizePhoneDigits(number);
                if (string.IsNullOrEmpty(norm))
                    return null;

                var repoService = Ioc.Instance.GetService<IRepositoryStorageService>();
                if (repoService == null)
                    return null;

                repoService.LoadRepositoryOrDefault(out NoteRepositoryModel repo);
                if (repo?.Contacts == null)
                    return null;

                foreach (ContactModel contact in repo.Contacts)
                {
                    foreach (string phone in contact.Phones)
                    {
                        string phoneNorm = NormalizePhoneDigits(phone);
                        if (!string.IsNullOrEmpty(phoneNorm) && phoneNorm == norm)
                            return string.IsNullOrWhiteSpace(contact.Name) ? null : contact.Name.Trim();
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static string NormalizePhoneDigits(string number)
        {
            if (string.IsNullOrWhiteSpace(number))
                return null;
            string digits = new string(number.Where(char.IsDigit).ToArray());
            if (digits.Length > 9)
                digits = digits.Substring(digits.Length - 9);
            return string.IsNullOrEmpty(digits) ? null : digits;
        }
    }
}
