// Copyright © 2023 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Widget;
using SilentNotes.Models;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;
using SilentNotes.Stories.SynchronizationStory;
using SilentNotes.ViewModels;
using SilentNotes.Workers;

namespace SilentNotes.Platforms
{
    /// <summary>
    /// Handles application lifecycle events for the Android platform.
    /// Possible events are listed here: https://learn.microsoft.com/en-us/dotnet/maui/fundamentals/app-lifecycle
    /// </summary>
    internal class ApplicationEventHandler
    {
        private const string LogTag = "aNoteSharedText";
        private DateTime? _lastPauseTime; // The (UTC) time the application was sent to the background the last time.

        internal void OnCreate(Activity activity)
        {
            System.Diagnostics.Debug.WriteLine("*** ApplicationEventHandler.OnCreate() " + GetId(activity));

            bool isAndroid15Plus = System.OperatingSystem.IsAndroidVersionAtLeast(35);
            if (!isAndroid15Plus)
            {
                // Workaround: Android soft keyboard hides the lower part of the content,
                // see https://learn.microsoft.com/en-us/dotnet/maui/android/platform-specifics/soft-keyboard-input-mode
                // Seems that from Android 15 onwards this won't be required anymore, because it is handled
                // correctly by the 'SafeAreaEdges' attribute.
                Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.Application.UseWindowSoftInputModeAdjust(
                    Microsoft.Maui.Controls.Application.Current.On<Microsoft.Maui.Controls.PlatformConfiguration.Android>(),
                    Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.WindowSoftInputModeAdjust.Resize);
            }

            // Inform services about the new main activity.
            Ioc.Instance.GetService<IAppContextService>().Initialize(activity);

            // Make sure the notification channels exist before any notification is shown.
            NotificationChannels.CreateAll(activity);

            // Check for text which was shared by another application.
            ConsumeSharedTextParameter(activity.Intent);

            // Check whether the app was started by a calendar intent of another application.
            ConsumeCalendarIntent(activity.Intent);

            // Check whether the app was started because an alarm is ringing.
            ConsumeClockIntent(activity.Intent);

            // Check whether the app was started by a phone/dial intent or incoming call.
            ConsumePhoneIntent(activity.Intent);

            // Check whether the app was started by an sms/smsto compose intent.
            ConsumeSmsIntent(activity.Intent);

            // Check whether the app was started from the floating button menu to open a specific tab.
            ConsumeTabIntent(activity.Intent);

            // Check whether the app was started from the quick menu to open a Blazor route (e.g. System).
            ConsumeRouteIntent(activity.Intent);

            // External anote:// deep links (Termux, Tasker, shortcuts).
            ConsumeAnoteDeepLink(activity.Intent);

            // Check whether the app was started to open/play an audio or video file.
            ConsumeMediaIntent(activity.Intent);

            // Check whether the app was started to open a document in the Reader tab.
            ConsumeDocumentIntent(activity.Intent);

            // Check whether a file was handed over by the share target for the Reader tab.
            ConsumeSharedDocumentPath(activity.Intent);

            // Check whether the app was started by a Telegram deep link (t.me / tg://).
            ConsumeTelegramLinkIntent(activity.Intent);

            // Prevent notes from being visible in list of recent apps and screenshots
            ISettingsService settingsService = Ioc.Instance.GetService<ISettingsService>();
            SettingsModel settings = settingsService.LoadSettingsOrDefault();
            if (settings.PreventScreenshots)
                Ioc.Instance.GetService<IEnvironmentService>().Screenshots.PreventScreenshots = true;
        }

        /// <inheritdoc/>
        internal void OnNewIntent(Intent intent)
        {
            // After reading the parameters from the passed intent, we forget about it and keep
            // the old intent running. This is called if the app was closed with the back key and
            // was not completely closed.
            ConsumeSharedTextParameter(intent);
            ConsumeCalendarIntent(intent);
            ConsumeClockIntent(intent);
            ConsumePhoneIntent(intent);
            ConsumeSmsIntent(intent);
            ConsumeTabIntent(intent);
            ConsumeRouteIntent(intent);
            ConsumeAnoteDeepLink(intent);
            ConsumeMediaIntent(intent);
            ConsumeDocumentIntent(intent);
            ConsumeSharedDocumentPath(intent);
            ConsumeTelegramLinkIntent(intent);
        }

        /// <summary>
        /// Opens a file which the share target copied into the anote share folder.
        /// </summary>
        private void ConsumeSharedDocumentPath(Intent intent)
        {
            if (intent == null)
                return;

            string path = intent.GetStringExtra(ShareTargetActions.ExtraOpenDocumentPath);
            if (string.IsNullOrWhiteSpace(path))
                return;

            string mimeType = intent.GetStringExtra(ShareTargetActions.ExtraOpenDocumentMime);
            intent.RemoveExtra(ShareTargetActions.ExtraOpenDocumentPath);
            intent.RemoveExtra(ShareTargetActions.ExtraOpenDocumentMime);

            DocumentIntentRequest.Pending = new DocumentIntentRequest
            {
                UriOrPath = path,
                MimeType = mimeType,
                DisplayName = System.IO.Path.GetFileName(path),
            };
            Ioc.Instance.GetService<IMessengerService>()?.Send(new DocumentIntentMessage());
        }

        /// <summary>
        /// Checks whether the intent opens an audio/video file (VIEW or SEND), and remembers it in
        /// <see cref="MediaIntentRequest.Pending"/> so the Player tab can play it.
        /// </summary>
        private void ConsumeMediaIntent(Intent intent)
        {
            MediaIntentRequest request = ParseMediaIntent(intent);
            if (request == null)
                return;

            MediaIntentRequest.Pending = request;
            Ioc.Instance.GetService<IMessengerService>()?.Send(new MediaIntentMessage());
        }

        private static MediaIntentRequest ParseMediaIntent(Intent intent)
        {
            if (intent == null)
                return null;

            string action = intent.Action;
            string type = intent.Type ?? string.Empty;
            bool isAudioOrVideo =
                type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                type.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

            if (action == Intent.ActionView)
            {
                global::Android.Net.Uri data = intent.Data;
                if (data == null)
                    return null;

                // Ignore calendar/tel/call_log/Telegram intents which also use VIEW.
                string scheme = data.Scheme ?? string.Empty;
                if (string.Equals(scheme, "tel", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "sms", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "smsto", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "mms", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "mmsto", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "tg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(data.Host, "com.android.calendar", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(data.Host, "call_log", StringComparison.OrdinalIgnoreCase) ||
                    type.EndsWith("/calls", StringComparison.OrdinalIgnoreCase) ||
                    SilentNotes.Workers.TelegramLinkParser.IsTelegramLink(data.ToString()))
                {
                    return null;
                }

                if (!isAudioOrVideo)
                {
                    // Fallback: detect by path extension when MIME is missing.
                    string path = data.Path ?? data.ToString();
                    var kind = Services.MediaPlayerService.DetectKind(path, type);
                    if (kind != MediaKind.Audio && kind != MediaKind.Video)
                        return null;
                }

                return new MediaIntentRequest
                {
                    UriOrPath = data.ToString(),
                    MimeType = string.IsNullOrEmpty(type) ? null : type,
                    DisplayName = data.LastPathSegment,
                };
            }

            if ((action == Intent.ActionSend) && isAudioOrVideo)
            {
                global::Android.Net.Uri stream = null;
                try
                {
                    stream = (global::Android.Net.Uri)intent.GetParcelableExtra(Intent.ExtraStream);
                }
                catch (Exception)
                {
                }
                if (stream == null)
                    return null;

                return new MediaIntentRequest
                {
                    UriOrPath = stream.ToString(),
                    MimeType = type,
                    DisplayName = stream.LastPathSegment,
                };
            }

            return null;
        }

        /// <summary>
        /// Checks whether the intent opens a document (VIEW or SEND), and remembers it in
        /// <see cref="DocumentIntentRequest.Pending"/> so the Reader tab can open it.
        /// </summary>
        private void ConsumeDocumentIntent(Intent intent)
        {
            // Prefer media intents when both could match.
            if (MediaIntentRequest.Pending != null)
                return;

            DocumentIntentRequest request = ParseDocumentIntent(intent);
            if (request == null)
                return;

            DocumentIntentRequest.Pending = request;
            Ioc.Instance.GetService<IMessengerService>()?.Send(new DocumentIntentMessage());
        }

        private static DocumentIntentRequest ParseDocumentIntent(Intent intent)
        {
            if (intent == null)
                return null;

            string action = intent.Action;
            string type = intent.Type ?? string.Empty;

            if (action == Intent.ActionView)
            {
                global::Android.Net.Uri data = intent.Data;
                if (data == null)
                    return null;

                string scheme = data.Scheme ?? string.Empty;
                if (string.Equals(scheme, "tel", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "sms", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "smsto", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "mms", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "mmsto", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, "tg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(data.Host, "com.android.calendar", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(data.Host, "call_log", StringComparison.OrdinalIgnoreCase) ||
                    type.EndsWith("/calls", StringComparison.OrdinalIgnoreCase) ||
                    SilentNotes.Workers.TelegramLinkParser.IsTelegramLink(data.ToString()))
                {
                    return null;
                }

                string path = data.Path ?? data.ToString();
                DocumentKind kind = DocumentReaderService.DetectKind(path, type);
                if (kind == DocumentKind.Other || kind == DocumentKind.Folder)
                {
                    // Also accept generic text/* MIME even if extension is unknown.
                    if (!type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
                        !type.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("epub", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("fictionbook", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("officedocument", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("msword", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("ms-excel", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("opendocument", StringComparison.OrdinalIgnoreCase) &&
                        !type.Contains("djvu", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                }

                // Skip audio/video — those belong to the Player tab.
                if (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                    type.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return new DocumentIntentRequest
                {
                    UriOrPath = data.ToString(),
                    MimeType = string.IsNullOrEmpty(type) ? null : type,
                    DisplayName = data.LastPathSegment,
                };
            }

            if (action == Intent.ActionSend)
            {
                bool looksLikeDocument =
                    type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("epub", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("fictionbook", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("officedocument", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("msword", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("ms-excel", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("opendocument", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("djvu", StringComparison.OrdinalIgnoreCase);

                if (!looksLikeDocument)
                    return null;

                global::Android.Net.Uri stream = null;
                try
                {
                    stream = (global::Android.Net.Uri)intent.GetParcelableExtra(Intent.ExtraStream);
                }
                catch (Exception)
                {
                }
                if (stream == null)
                    return null;

                return new DocumentIntentRequest
                {
                    UriOrPath = stream.ToString(),
                    MimeType = type,
                    DisplayName = stream.LastPathSegment,
                };
            }

            return null;
        }

        /// <summary>
        /// Checks whether the intent opens a Telegram deep link (https://t.me/…, tg://…), and
        /// remembers it in <see cref="TelegramLinkRequest.Pending"/> so the TG tab can open it.
        /// </summary>
        private void ConsumeTelegramLinkIntent(Intent intent)
        {
            string link = ParseTelegramLinkIntent(intent);
            if (string.IsNullOrWhiteSpace(link))
                return;

            TelegramLinkRequest.Pending = new TelegramLinkRequest { Link = link };
            Ioc.Instance.GetService<IMessengerService>()?.Send(new TelegramLinkMessage());
        }

        private static string ParseTelegramLinkIntent(Intent intent)
        {
            if (intent == null || intent.Action != Intent.ActionView)
                return null;

            global::Android.Net.Uri data = intent.Data;
            if (data == null)
                return null;

            string raw = data.ToString();
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            if (!SilentNotes.Workers.TelegramLinkParser.IsTelegramLink(raw))
                return null;

            return raw;
        }

        private void ConsumeTabIntent(Intent intent)
        {
            if (intent == null || !intent.HasExtra(FloatingButtonAccessibilityService.ExtraOpenTab))
                return;

            int tabIndex = intent.GetIntExtra(FloatingButtonAccessibilityService.ExtraOpenTab, -1);
            intent.RemoveExtra(FloatingButtonAccessibilityService.ExtraOpenTab);
            if (tabIndex < 0)
                return;

            TabIntentRequest.Pending = new TabIntentRequest { TabIndex = tabIndex };
            Ioc.Instance.GetService<IMessengerService>()?.Send(new TabIntentMessage());

            if (intent.GetBooleanExtra(FloatingButtonAccessibilityService.ExtraToggleScreenRecord, false))
            {
                intent.RemoveExtra(FloatingButtonAccessibilityService.ExtraToggleScreenRecord);
                ScreenRecordIntentRequest.Pending = new ScreenRecordIntentRequest { Stop = false };
                Ioc.Instance.GetService<IMessengerService>()?.Send(new ScreenRecordIntentMessage());
            }
        }

        private void ConsumeRouteIntent(Intent intent)
        {
            if (intent == null || !intent.HasExtra(FloatingButtonAccessibilityService.ExtraOpenRoute))
                return;

            string route = intent.GetStringExtra(FloatingButtonAccessibilityService.ExtraOpenRoute);
            intent.RemoveExtra(FloatingButtonAccessibilityService.ExtraOpenRoute);
            if (string.IsNullOrWhiteSpace(route))
                return;

            RouteIntentRequest.Pending = new RouteIntentRequest { Route = route };
            Ioc.Instance.GetService<IMessengerService>()?.Send(new RouteIntentMessage());
        }

        /// <summary>
        /// Handles exported <c>anote://</c> URIs from Termux, Tasker, or other apps.
        /// </summary>
        private void ConsumeAnoteDeepLink(Intent intent)
        {
            if (intent == null || intent.Data == null)
                return;
            if (!string.Equals(intent.Action, Intent.ActionView, StringComparison.Ordinal))
                return;

            global::Android.Net.Uri data = intent.Data;
            if (!string.Equals(data.Scheme, "anote", StringComparison.OrdinalIgnoreCase))
                return;

            // Consume so OnResume does not re-trigger the same deep link.
            intent.SetData(null);

            string host = (data.Host ?? string.Empty).Trim().ToLowerInvariant();
            string path = (data.Path ?? string.Empty).Trim('/');
            string full = data.ToString();

            if (NoteLinkExpander.TryParseCustomUri(full, out string target, out Guid id))
            {
                if (string.Equals(target, "note", StringComparison.OrdinalIgnoreCase))
                {
                    RouteIntentRequest.Pending = new RouteIntentRequest
                    {
                        Route = RouteNames.Combine(RouteNames.Note, id),
                    };
                    Ioc.Instance.GetService<IMessengerService>()?.Send(new RouteIntentMessage());
                    return;
                }

                if (string.Equals(target, "contact", StringComparison.OrdinalIgnoreCase))
                {
                    OpenTab(3);
                    return;
                }

                if (string.Equals(target, "bookmark", StringComparison.OrdinalIgnoreCase))
                {
                    OpenTab(2);
                    return;
                }
            }

            switch (host)
            {
                case "note":
                    if (string.Equals(path, "new", StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrEmpty(path))
                    {
                        // Open notes; New Note shortcut uses ScratchCaptureActivity instead.
                        OpenTab(0);
                        return;
                    }
                    break;
                case "clipboard":
                    OpenTab(1);
                    return;
                case "booky":
                case "bookmarks":
                    OpenTab(2);
                    return;
                case "rss":
                    OpenTab(RssViewModel.TabIndex);
                    return;
                case "clock":
                case "timer":
                    OpenTab(6);
                    return;
                case "scratch":
                case "scratchpad":
                    {
                        RouteIntentRequest.Pending = new RouteIntentRequest
                        {
                            Route = RouteNames.Combine(RouteNames.Note, CaptureNoteHelper.ScratchpadNoteId),
                        };
                        Ioc.Instance.GetService<IMessengerService>()?.Send(new RouteIntentMessage());
                        return;
                    }
                case "voice":
                    OpenTab(VoiceViewModel.TabIndex);
                    return;
                case "daily":
                case "journal":
                    OpenDailyNote();
                    return;
                case "rec":
                case "recorder":
                    OpenTab(9);
                    return;
                case "abro":
                    OpenTab(AbroViewModel.TabIndex);
                    return;
            }
        }

        private static void OpenDailyNote()
        {
            try
            {
                IRepositoryStorageService repositoryService = Ioc.Instance.GetService<IRepositoryStorageService>();
                RepositoryStorageLoadResult loadResult = repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
                if (loadResult == RepositoryStorageLoadResult.InvalidRepository
                    || repository == null
                    || Object.ReferenceEquals(NoteRepositoryModel.InvalidRepository, repository))
                {
                    OpenTab(0);
                    return;
                }
                NoteModel note = DailyNoteHelper.EnsureTodayWithoutCalendar(repository, out bool changed);
                if (changed)
                    repositoryService.TrySaveRepository(repository);
                Ioc.Instance.GetService<IMessengerService>()?.Send(new NotesChangedMessage());
                if (note != null && note.Id != Guid.Empty)
                {
                    RouteIntentRequest.Pending = new RouteIntentRequest
                    {
                        Route = RouteNames.Combine(RouteNames.Note, note.Id),
                    };
                    Ioc.Instance.GetService<IMessengerService>()?.Send(new RouteIntentMessage());
                }
                else
                {
                    OpenTab(0);
                }
            }
            catch (Exception)
            {
                OpenTab(0);
            }
        }

        private static void OpenTab(int tabIndex)
        {
            TabIntentRequest.Pending = new TabIntentRequest { TabIndex = tabIndex };
            Ioc.Instance.GetService<IMessengerService>()?.Send(new TabIntentMessage());
        }

        private const string ExtraPhoneIntentConsumed = "anote_phone_intent_consumed";

        private void ConsumePhoneIntent(Intent intent)
        {
            if (intent == null)
                return;

            bool openPhone = intent.GetBooleanExtra(PhoneInCallService.ExtraOpenPhone, false);
            if (openPhone)
            {
                intent.RemoveExtra(PhoneInCallService.ExtraOpenPhone);
                PhoneIntentRequest.Pending = new PhoneIntentRequest();
                Ioc.Instance.GetService<IMessengerService>()?.Send(new PhoneIntentMessage());
                return;
            }

            // Internal request from aNote's missed call notification to open Call History and scroll to the call.
            bool openCallHistory = intent.GetBooleanExtra(MissedCallReceiver.ExtraOpenCallHistory, false);
            if (openCallHistory)
            {
                long callLogId = intent.GetLongExtra(MissedCallReceiver.ExtraCallLogId, 0);
                string callNumber = GetStringExtraSafe(intent, MissedCallReceiver.ExtraCallNumber);
                intent.RemoveExtra(MissedCallReceiver.ExtraOpenCallHistory);
                intent.RemoveExtra(MissedCallReceiver.ExtraCallLogId);
                intent.RemoveExtra(MissedCallReceiver.ExtraCallNumber);

                Context context = Ioc.Instance.GetService<IAppContextService>()?.Context;
                MissedCallReceiver.DismissMissedCallNotification(context);

                PhoneIntentRequest.Pending = new PhoneIntentRequest
                {
                    OpenHistory = true,
                    CallLogId = callLogId > 0 ? callLogId : null,
                    PhoneNumber = string.IsNullOrWhiteSpace(callNumber) ? null : callNumber,
                    PreferMissedCall = true,
                };
                Ioc.Instance.GetService<IMessengerService>()?.Send(new PhoneIntentMessage());
                return;
            }

            if (intent.GetBooleanExtra(ExtraPhoneIntentConsumed, false))
                return;

            string action = intent.Action;
            string type = intent.Type ?? string.Empty;
            global::Android.Net.Uri data = intent.Data;

            // System missed-call / call-log VIEW intent (e.g. vnd.android.cursor.dir/calls,
            // vnd.android.cursor.item/calls, or content://call_log/calls[/<id>]).
            bool isCallLogIntent = (action == Intent.ActionView) && (
                string.Equals(type, "vnd.android.cursor.dir/calls", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "vnd.android.cursor.item/calls", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(data?.Host, "call_log", StringComparison.OrdinalIgnoreCase));

            if (isCallLogIntent)
            {
                intent.PutExtra(ExtraPhoneIntentConsumed, true);

                long callLogId = ParseTrailingId(data);
                string number = GetStringExtraSafe(intent, global::Android.Telecom.TelecomManager.ExtraNotificationPhoneNumber);
                if (string.IsNullOrWhiteSpace(number))
                    number = GetStringExtraSafe(intent, Intent.ExtraPhoneNumber);
                if (string.IsNullOrWhiteSpace(number))
                    number = GetStringExtraSafe(intent, "number");
                if (string.IsNullOrWhiteSpace(number))
                    number = GetStringExtraSafe(intent, "phone_number");
                if (string.IsNullOrWhiteSpace(number) && data != null)
                {
                    try
                    {
                        number = data.GetQueryParameter("number") ?? data.GetQueryParameter("phone");
                    }
                    catch (Exception)
                    {
                    }
                }

                Context context = Ioc.Instance.GetService<IAppContextService>()?.Context;
                MissedCallReceiver.DismissMissedCallNotification(context);

                PhoneIntentRequest.Pending = new PhoneIntentRequest
                {
                    OpenHistory = true,
                    CallLogId = callLogId > 0 ? callLogId : null,
                    PhoneNumber = string.IsNullOrWhiteSpace(number) ? null : number,
                    PreferMissedCall = true,
                };
                Ioc.Instance.GetService<IMessengerService>()?.Send(new PhoneIntentMessage());
                return;
            }

            if ((action == Intent.ActionDial) ||
                ((action == Intent.ActionView) && string.Equals(data?.Scheme, "tel", StringComparison.OrdinalIgnoreCase)))
            {
                intent.PutExtra(ExtraPhoneIntentConsumed, true);
                string number = data?.SchemeSpecificPart;
                PhoneIntentRequest.Pending = new PhoneIntentRequest { PhoneNumber = number };
                Ioc.Instance.GetService<IMessengerService>()?.Send(new PhoneIntentMessage());
            }
        }

        /// <summary>
        /// Checks whether the intent opens an SMS composer (SENDTO/VIEW with sms/smsto/mms/mmsto),
        /// and remembers it in <see cref="SmsIntentRequest.Pending"/> so the SMS tab can compose.
        /// </summary>
        private void ConsumeSmsIntent(Intent intent)
        {
            SmsIntentRequest request = ParseSmsIntent(intent);
            if (request == null)
                return;

            SmsIntentRequest.Pending = request;
            Ioc.Instance.GetService<IMessengerService>()?.Send(new SmsIntentMessage());
        }

        private static SmsIntentRequest ParseSmsIntent(Intent intent)
        {
            if (intent == null)
                return null;

            // Internal request from the SMS floating window / notification to open a conversation.
            if (intent.HasExtra(FloatingButtonAccessibilityService.ExtraOpenSmsThreadId)
                || intent.HasExtra(FloatingButtonAccessibilityService.ExtraOpenSmsAddress))
            {
                long threadId = intent.GetLongExtra(FloatingButtonAccessibilityService.ExtraOpenSmsThreadId, 0);
                string address = GetStringExtraSafe(intent, FloatingButtonAccessibilityService.ExtraOpenSmsAddress);
                intent.RemoveExtra(FloatingButtonAccessibilityService.ExtraOpenSmsThreadId);
                intent.RemoveExtra(FloatingButtonAccessibilityService.ExtraOpenSmsAddress);
                return new SmsIntentRequest
                {
                    ThreadId = threadId > 0 ? threadId : 0,
                    PhoneNumber = string.IsNullOrWhiteSpace(address) ? null : address,
                    OpenConversation = true,
                };
            }

            string action = intent.Action;
            global::Android.Net.Uri data = intent.Data;
            string scheme = data?.Scheme ?? string.Empty;
            bool isSmsScheme =
                string.Equals(scheme, "sms", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scheme, "smsto", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scheme, "mms", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scheme, "mmsto", StringComparison.OrdinalIgnoreCase);

            if (!isSmsScheme)
                return null;

            if ((action != Intent.ActionSendto) && (action != Intent.ActionView))
                return null;

            string number = data.SchemeSpecificPart ?? string.Empty;
            int queryIndex = number.IndexOf('?', StringComparison.Ordinal);
            if (queryIndex >= 0)
                number = number.Substring(0, queryIndex);
            number = global::Android.Net.Uri.Decode(number)?.Trim() ?? string.Empty;

            string body = GetStringExtraSafe(intent, "sms_body");
            if (string.IsNullOrEmpty(body))
                body = GetStringExtraSafe(intent, Intent.ExtraText);
            if (string.IsNullOrEmpty(body))
            {
                try
                {
                    body = data.GetQueryParameter("body");
                }
                catch (Exception)
                {
                    body = null;
                }
            }

            return new SmsIntentRequest
            {
                PhoneNumber = string.IsNullOrEmpty(number) ? null : number,
                Body = string.IsNullOrEmpty(body) ? null : body,
            };
        }

        /// <summary>
        /// Checks whether the intent was created by a ringing alarm, and remembers the request in
        /// <see cref="ClockIntentRequest.Pending"/> so the clock tab can open its alarm section.
        /// </summary>
        /// <param name="intent">The active intent.</param>
        private void ConsumeClockIntent(Intent intent)
        {
            if (intent == null)
                return;

            if (!intent.GetBooleanExtra(AlarmRingingService.ExtraOpenClock, false))
                return;

            intent.RemoveExtra(AlarmRingingService.ExtraOpenClock);
            ClockIntentRequest.Pending = new ClockIntentRequest { Action = ClockIntentAction.OpenAlarm };
            Ioc.Instance.GetService<IMessengerService>()?.Send(new ClockIntentMessage());
        }

        /// <summary>
        /// Checks whether the intent was created by a calendar action of another application
        /// (e.g. "open the calendar at this day" or "add this event"), and remembers the request
        /// in <see cref="CalendarIntentRequest.Pending"/>, so the calendar tab can handle it.
        /// </summary>
        /// <param name="intent">The active intent.</param>
        private void ConsumeCalendarIntent(Intent intent)
        {
            CalendarIntentRequest request = ParseCalendarIntent(intent);
            if (request == null)
                return;

            CalendarIntentRequest.Pending = request;
            Ioc.Instance.GetService<IMessengerService>()?.Send(new CalendarIntentMessage());
        }

        private static CalendarIntentRequest ParseCalendarIntent(Intent intent)
        {
            if (intent == null)
                return null;

            string action = intent.Action;
            global::Android.Net.Uri data = intent.Data;
            string path = data?.Path ?? string.Empty;

            if ((action == Intent.ActionView) && (data != null))
            {
                if ((data.Host == "com.android.calendar") && path.StartsWith("/time"))
                {
                    long millis = ParseTrailingId(data);
                    DateTime date = millis > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(millis).ToLocalTime().Date
                        : DateTime.Today;
                    return new CalendarIntentRequest { Action = CalendarIntentAction.OpenDate, Date = date };
                }
                if (path.StartsWith("/events") || (intent.Type == "vnd.android.cursor.item/event"))
                {
                    return new CalendarIntentRequest { Action = CalendarIntentAction.OpenEvent, EventId = ParseTrailingId(data) };
                }
            }

            if (action == Intent.ActionEdit)
            {
                return new CalendarIntentRequest { Action = CalendarIntentAction.EditEvent, EventId = ParseTrailingId(data) };
            }

            if ((action == Intent.ActionInsert) || (action == "android.intent.action.INSERT_OR_EDIT"))
            {
                var request = new CalendarIntentRequest
                {
                    Action = CalendarIntentAction.NewEvent,
                    Title = GetStringExtraSafe(intent, "title"),
                    Description = GetStringExtraSafe(intent, "description"),
                    Location = GetStringExtraSafe(intent, "eventLocation"),
                    AllDay = GetBooleanExtraSafe(intent, "allDay"),
                };

                long begin = intent.GetLongExtra("beginTime", 0);
                long end = intent.GetLongExtra("endTime", 0);
                if (begin > 0)
                {
                    request.BeginUtc = DateTimeOffset.FromUnixTimeMilliseconds(begin).UtcDateTime;
                    request.Date = DateTimeOffset.FromUnixTimeMilliseconds(begin).ToLocalTime().Date;
                }
                if (end > 0)
                    request.EndUtc = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime;
                return request;
            }

            return null;
        }

        private static long ParseTrailingId(global::Android.Net.Uri uri)
        {
            if (uri == null)
                return 0;
            return long.TryParse(uri.LastPathSegment, out long id) ? id : 0;
        }

        private static string GetStringExtraSafe(Intent intent, string name)
        {
            try
            {
                return intent.GetStringExtra(name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool GetBooleanExtraSafe(Intent intent, string name)
        {
            try
            {
                return intent.GetBooleanExtra(name, false);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Checks whether the intent was created by an <see cref="ActionSendActivity"/> or a
        /// <see cref="ProcessTextActivity"/>, and stores the shared text in the clipboard history.
        /// </summary>
        /// <param name="intent">The active intent.</param>
        private void ConsumeSharedTextParameter(Intent intent)
        {
            string sharedText = intent?.GetStringExtra(ActionSendActivity.SharedTextParam);
            if (string.IsNullOrEmpty(sharedText))
                return;

            intent.RemoveExtra(ActionSendActivity.SharedTextParam);
            SaveSharedTextToClipboard(sharedText);
        }

        /// <summary>
        /// Stores a text which was shared by another application in the clipboard history.
        /// </summary>
        private void SaveSharedTextToClipboard(string text)
        {
            try
            {
                int limit = Ioc.Instance.GetService<ISettingsService>()?.LoadSettingsOrDefault()?.ClipboardHistorySize ?? 500;

                // Writing the history file can take a moment, so do it in the background.
                Task.Run(() =>
                {
                    try
                    {
                        Ioc.Instance.GetService<IClipboardHistoryService>()?.AddText(text.Trim(), limit);
                        Ioc.Instance.GetService<IClipboardWebdavSyncService>();
                        Ioc.Instance.GetService<IMessengerService>()?.Send(new ClipboardChangedMessage());
                    }
                    catch (Exception ex)
                    {
                        global::Android.Util.Log.Error(LogTag, "Could not store the shared text: " + ex);
                    }
                });

                string message = Ioc.Instance.GetService<ILanguageService>()?["clipboard_gesture_saved"];
                Context context = Ioc.Instance.GetService<IAppContextService>()?.Context;
                if (context != null)
                    AnoteToast.Show(context, message ?? "Pasted from your clipboard", FeedbackSeverity.Unknown);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not store the shared text: " + ex);
            }
        }

        /// <summary>
        /// The OnStart() and OnNewIntent() methods have no guaranteed order, so we do all the
        /// work for starting up the app here, this is guaranteed to be called after them.
        /// </summary>
        internal void OnResume(Activity activity)
        {
            System.Diagnostics.Debug.WriteLine("*** ApplicationEventHandler.OnResume() " + GetId(activity));
            BlazorRenderGate.ResumeAndFlush();
            try
            {
                AccessibilityServiceWatchdog.EnsureEnabled(activity);
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Lifecycle", "Accessibility watchdog failed on resume", ex);
            }

            try
            {
                Ioc.Instance.GetService<IManualBackupScheduleService>()?.EnsureScheduled();
                Ioc.Instance.GetService<ISecondaryBackgroundSyncSchedule>()?.EnsureScheduled();
                Ioc.Instance.GetService<ITelegramBackgroundCheckSchedule>()?.EnsureScheduled();
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Lifecycle", "Backup schedule failed on resume", ex);
            }

            try
            {
                Ioc.Instance.GetService<IAgendaScheduleService>()?.EnsureScheduled();
                Context appContext = activity?.ApplicationContext ?? activity;
                if (appContext != null)
                    _ = Task.Run(() => AgendaWidgetRefresh.RefreshAsync(appContext, runAutomations: true, showDailyNotification: false));
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Lifecycle", "Agenda schedule failed on resume", ex);
            }

            // Re-check tab extras after SetIntent(OnNewIntent): covers races where Blazor was
            // not ready yet, or the activity was only resumed without a separate NewIntent delivery.
            try
            {
                ConsumePhoneIntent(activity?.Intent);
                ConsumeSmsIntent(activity?.Intent);
                ConsumeTabIntent(activity?.Intent);
                ConsumeRouteIntent(activity?.Intent);
                ConsumeAnoteDeepLink(activity?.Intent);

                // Also dispatch in-process pending requests set by the floating quick menu / SMS popup
                // in case the OEM reordered the task to front without delivering OnNewIntent.
                var messenger = Ioc.Instance.GetService<IMessengerService>();
                if (PhoneIntentRequest.Pending != null)
                    messenger?.Send(new PhoneIntentMessage());
                if (SmsIntentRequest.Pending != null)
                    messenger?.Send(new SmsIntentMessage());
                if (TabIntentRequest.Pending != null)
                    messenger?.Send(new TabIntentMessage());
                if (RouteIntentRequest.Pending != null)
                    messenger?.Send(new RouteIntentMessage());
            }
            catch (Exception ex)
            {
                AnoteFileLog.Error("Lifecycle", "Consume tab/route intent failed on resume", ex);
            }

            var synchronizationService = Ioc.Instance.GetService<ISynchronizationService>();
            synchronizationService.StopAutoSynchronization(Ioc.Instance);

            if (SilentNotes.MailOAuthSession.Peek() != null)
            {
                Ioc.Instance.GetService<IMessengerService>()?.Send(
                    new SilentNotes.MailGoogleOAuthRedirectMessage(SilentNotes.MailOAuthSession.Peek()));
            }
            else if (SilentNotes.FileOAuthSession.Peek() != null)
            {
                Ioc.Instance.GetService<IMessengerService>()?.Send(
                    new SilentNotes.FileCloudOAuthRedirectMessage(SilentNotes.FileOAuthSession.Peek()));
            }
            else if (IsStartedByOAuthRedirectIndent(synchronizationService))
            {
                // Coming back from an OAuth2 redirect.
                var startStep = new HandleOAuthRedirectStep();
                _ = startStep.RunStoryAndShowLastFeedback(synchronizationService.ManualSynchronization, Ioc.Instance, synchronizationService.ManualSynchronization.StoryMode);
            }
            else if (_lastPauseTime.HasValue)
            {
                // Close safes if timeout is reached
                bool safesClosed = CloseSafesWhenTimeoutReached();
                var messenger = Ioc.Instance.GetService<IMessengerService>();
                messenger.Send(new AfterResumeMessage { SafesClosed = safesClosed });
            }
        }

        private bool CloseSafesWhenTimeoutReached()
        {
            if (!_lastPauseTime.HasValue)
                return false;

            TimeSpan pausedFor = DateTime.UtcNow - _lastPauseTime.Value;
            if (pausedFor < TimeSpan.FromMinutes(3))
                return false;

            ISafeKeyService keyService = Ioc.Instance.GetService<ISafeKeyService>();
            bool closedSafes = keyService.CloseAllSafes();
            try
            {
                IPasswordVaultService vault = Ioc.Instance.GetService<IPasswordVaultService>();
                if (vault != null && vault.IsUnlocked)
                {
                    vault.Lock();
                    closedSafes = true;
                }
            }
            catch
            {
            }
            return closedSafes;
        }

        internal void OnPause(Activity activity)
        {
            System.Diagnostics.Debug.WriteLine("*** ApplicationEventHandler.OnPause() " + GetId(activity));
            BlazorRenderGate.Pause();
            _lastPauseTime = DateTime.UtcNow;
            var messenger = Ioc.Instance.GetService<IMessengerService>();
            messenger.Send(new StoreUnsavedDataMessage(MessageSender.ApplicationEventHandler));
            try
            {
                Context appContext = activity?.ApplicationContext ?? activity;
                if (appContext != null)
                    _ = Task.Run(() => AgendaWidgetRefresh.RefreshAsync(appContext, runAutomations: false, showDailyNotification: false));
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Lifecycle", "Agenda widget refresh failed", ex);
            }
        }

        internal void OnStop(Activity activity)
        {
            System.Diagnostics.Debug.WriteLine("*** ApplicationEventHandler.OnPause() " + GetId(activity));
            var synchronizationService = Ioc.Instance.GetService<ISynchronizationService>();
            synchronizationService.AutoSynchronizeAtShutdown(Ioc.Instance);
        }

        internal void OnDestroy(Activity activity)
        {
            System.Diagnostics.Debug.WriteLine("*** ApplicationEventHandler.OnDestroy() " + GetId(activity));
            var messenger = Ioc.Instance.GetService<IMessengerService>();
            messenger.Send(new ClosePageMessage());
            Ioc.Instance.GetService<IActivityResultAwaiter>().RedirectedOnDestroy();
        }

        internal void OnActivityResult(Activity activity, int requestCode, Result resultCode, Intent data)
        {
            Ioc.Instance.GetService<IActivityResultAwaiter>().RedirectedOnActivityResult(requestCode, resultCode, data);
        }

        private bool IsStartedByOAuthRedirectIndent(ISynchronizationService synchronizationService)
        {
            return synchronizationService.ManualSynchronization?.OauthRedirectUrl != null;
        }

        public void OnMainLayoutReady()
        {
        }

        private static string GetId(Activity activity)
        {
            if (activity is MainActivity mainActivity)
                return mainActivity.Id.ToString();
            return null;
        }
    }
}
