// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.OS;
using SilentNotes.Services;

namespace SilentNotes.Platforms.Services
{
    /// <summary>
    /// Shows a notification for RSS articles that matched a keyword during background refresh.
    /// </summary>
    internal sealed class RssKeywordNotifier : IRssKeywordNotifier
    {
        /// <summary>How many articles from one refresh are posted. The rest stay in the RSS tab.</summary>
        public const int MaxNotifications = 5;

        private readonly IAppContextService _appContext;

        public RssKeywordNotifier(IAppContextService appContext)
        {
            _appContext = appContext;
        }

        /// <inheritdoc/>
        public void Notify(IReadOnlyList<RssKeywordHit> hits)
        {
            Context context = _appContext?.Context;
            if (context == null || hits == null || hits.Count == 0)
                return;

            try
            {
                NotificationChannels.CreateAll(context);
                NotificationManager manager = AppNotifications.GetManager(context);
                if (manager == null)
                    return;

                int posted = 0;
                foreach (RssKeywordHit hit in hits)
                {
                    if (hit == null || posted >= MaxNotifications)
                        break;

                    int id = NotificationId(hit.ItemKey);
                    string title = string.IsNullOrWhiteSpace(hit.Title) ? "RSS" : hit.Title;
                    string detail = string.IsNullOrWhiteSpace(hit.Keyword)
                        ? (hit.FeedTitle ?? "RSS")
                        : (hit.FeedTitle ?? "RSS") + " · " + hit.Keyword;

                    Notification.Builder builder = AppNotifications.CreateBuilder(context, NotificationChannels.RssChannelId);
                    builder.SetContentTitle(title);
                    builder.SetContentText(detail);
                    builder.SetStyle(new Notification.BigTextStyle().BigText(detail));
                    builder.SetSmallIcon(AppNotifications.SmallIcon(context));
                    builder.SetAutoCancel(true);
                    builder.SetContentIntent(OpenRss(context, id));
                    manager.Notify(id, builder.Build());
                    posted++;
                }
            }
            catch (Exception)
            {
            }
        }

        private static int NotificationId(string itemKey)
        {
            int hash = string.IsNullOrEmpty(itemKey) ? 0 : itemKey.GetHashCode() & 0x7fffffff;
            return AppNotifications.RssNotificationIdBase + (hash % 800);
        }

        private static PendingIntent OpenRss(Context context, int requestCode)
        {
            var intent = new Intent(context, typeof(MainActivity));
            intent.SetAction(Intent.ActionMain);
            intent.AddCategory(Intent.CategoryLauncher);
            intent.PutExtra(FloatingButtonAccessibilityService.ExtraOpenTab, 18);
            intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask);
            PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                flags |= PendingIntentFlags.Immutable;
            return PendingIntent.GetActivity(context, requestCode, intent, flags);
        }
    }
}
