// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using SilentNotes.Platforms;
using SilentNotes.Services;
using SilentNotes.Workers;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using View = Android.Views.View;

namespace SilentNotes
{
    /// <summary>
    /// Quick actions shared by the floating SMS overlay and the fallback SMS card:
    /// copy a detected verification code, mark the conversation read, and send a short reply.
    /// </summary>
    internal static class SmsPopupActions
    {
        /// <summary>
        /// Appends the OTP pill, the reply row and the mark-read / open row to <paramref name="parent"/>.
        /// </summary>
        /// <param name="onReplyFocus">
        /// Called when the reply field is touched, before it takes input focus. The floating overlay
        /// uses this to drop <see cref="WindowManagerFlags.NotFocusable"/> so the keyboard can open.
        /// </param>
        /// <param name="onReplyFinished">Called after a reply is submitted, so the overlay can drop focus again.</param>
        internal static void AppendQuickActions(
            Context context,
            LinearLayout parent,
            float density,
            long threadId,
            string address,
            string body,
            Action onOpen,
            Action onReplyFocus,
            Action onReplyFinished)
        {
            if (context == null || parent == null)
                return;

            int pad = (int)(8 * density);
            string code = SmsOtpExtractor.TryExtract(body);
            if (!string.IsNullOrEmpty(code))
            {
                var otpBtn = new TextView(context)
                {
                    Text = "Copy code " + code,
                    TextSize = 13f,
                    Gravity = GravityFlags.Center,
                };
                otpBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                otpBtn.SetTextColor(Color.ParseColor("#042F2E"));
                otpBtn.SetPadding(pad, (int)(7 * density), pad, (int)(7 * density));
                var otpBg = new GradientDrawable();
                otpBg.SetColor(Color.ParseColor("#34D399"));
                otpBg.SetCornerRadius(10 * density);
                otpBtn.Background = otpBg;
                string captured = code;
                otpBtn.Click += (s, e) => SmsPopupActivity.CopyToClipboard(context, captured, "Code copied");
                parent.AddView(otpBtn, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = (int)(6 * density),
                });
            }

            if (!string.IsNullOrWhiteSpace(address))
            {
                var replyRow = new LinearLayout(context)
                {
                    Orientation = Orientation.Horizontal,
                };
                replyRow.SetGravity(GravityFlags.CenterVertical);

                var edit = new EditText(context)
                {
                    Hint = "Reply",
                    Gravity = GravityFlags.CenterVertical,
                };
                edit.InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences;
                edit.SetSingleLine(true);
                edit.ImeOptions = ImeAction.Send;
                edit.ShowSoftInputOnFocus = true;
                edit.SetTextColor(Color.ParseColor("#F1F5F9"));
                edit.SetHintTextColor(Color.ParseColor("#94A3B8"));
                edit.SetTextSize(Android.Util.ComplexUnitType.Sp, 13.5f);
                edit.SetMinHeight((int)(36 * density));
                edit.SetPadding((int)(10 * density), (int)(6 * density), (int)(10 * density), (int)(6 * density));
                edit.Focusable = true;
                edit.FocusableInTouchMode = true;
                var fieldBg = new GradientDrawable();
                fieldBg.SetColor(Color.ParseColor("#1E293B"));
                fieldBg.SetCornerRadius(8 * density);
                fieldBg.SetStroke((int)density, Color.ParseColor("#334155"));
                edit.Background = fieldBg;

                void Submit()
                {
                    string text = edit.Text?.Trim();
                    if (string.IsNullOrEmpty(text))
                        return;
                    edit.Text = string.Empty;
                    HideIme(context, edit);
                    onReplyFinished?.Invoke();
                    SendQuickReply(context, address, text);
                }

                edit.SetOnEditorActionListener(new SendEditorActionListener(Submit));
                edit.SetOnTouchListener(new ReplyFocusTouchListener(() =>
                {
                    onReplyFocus?.Invoke();
                    edit.Post(() =>
                    {
                        edit.RequestFocus();
                        ShowIme(context, edit);
                    });
                }));

                replyRow.AddView(edit, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                var sendBtn = new TextView(context)
                {
                    Text = "Send",
                    TextSize = 13f,
                    Gravity = GravityFlags.Center,
                };
                sendBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                sendBtn.SetTextColor(Color.ParseColor("#0B1120"));
                sendBtn.SetPadding((int)(12 * density), (int)(8 * density), (int)(12 * density), (int)(8 * density));
                var sendBg = new GradientDrawable();
                sendBg.SetColor(Color.ParseColor("#38BDF8"));
                sendBg.SetCornerRadius(8 * density);
                sendBtn.Background = sendBg;
                sendBtn.Click += (s, e) => Submit();
                replyRow.AddView(sendBtn, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = (int)(6 * density),
                });

                parent.AddView(replyRow, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = (int)(6 * density),
                });
            }

            var actionRow = new LinearLayout(context)
            {
                Orientation = Orientation.Horizontal,
            };
            actionRow.SetGravity(GravityFlags.CenterVertical);

            var markBtn = new TextView(context)
            {
                Text = "Mark read",
                TextSize = 12.5f,
                Gravity = GravityFlags.Center,
            };
            markBtn.SetTextColor(Color.ParseColor("#E2E8F0"));
            markBtn.SetPadding(pad, (int)(8 * density), pad, (int)(8 * density));
            var markBg = new GradientDrawable();
            markBg.SetColor(Color.ParseColor("#1E293B"));
            markBg.SetCornerRadius(10 * density);
            markBtn.Background = markBg;
            markBtn.Click += (s, e) => MarkConversationRead(context, threadId);
            actionRow.AddView(markBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            var openBtn = new TextView(context)
            {
                Text = "Open in aNote",
                TextSize = 12.5f,
                Gravity = GravityFlags.Center,
            };
            openBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            openBtn.SetTextColor(Color.ParseColor("#0B1120"));
            openBtn.SetPadding(pad, (int)(8 * density), pad, (int)(8 * density));
            var openBg = new GradientDrawable();
            openBg.SetColor(Color.ParseColor("#38BDF8"));
            openBg.SetCornerRadius(10 * density);
            openBtn.Background = openBg;
            openBtn.Click += (s, e) => onOpen?.Invoke();
            actionRow.AddView(openBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.3f)
            {
                LeftMargin = (int)(8 * density),
            });

            parent.AddView(actionRow, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(6 * density),
            });
        }

        internal static void MarkConversationRead(Context context, long threadId)
        {
            if (context == null)
                return;

            Context app = context.ApplicationContext ?? context;
            Task.Run(() =>
            {
                bool wrote = false;
                bool failed = false;
                try
                {
                    IDeviceSmsService sms = TryGetSmsService();
                    bool isDefault = sms != null ? sms.IsDefaultSmsApp : IsDefaultSmsApp(app);
                    if (isDefault && threadId > 0)
                    {
                        if (sms != null)
                            sms.MarkThreadReadAsync(threadId).GetAwaiter().GetResult();
                        else
                            MarkReadFallback(app, threadId);
                        wrote = true;
                    }
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Error("aNote", "Mark SMS read failed: " + ex.Message);
                    wrote = false;
                    failed = true;
                }

                try
                {
                    AppNotifications.GetManager(app)?.Cancel(AppNotifications.SmsNotificationIdForThread(threadId));
                }
                catch (Exception)
                {
                }

                NotifySmsChanged();
                AnoteToast.Show(
                    app,
                    failed ? "Could not mark as read" : wrote ? "Marked as read" : "Notification cleared",
                    failed ? FeedbackSeverity.Error : wrote ? FeedbackSeverity.Success : FeedbackSeverity.Info);
            });
        }

        internal static void SendQuickReply(Context context, string address, string text)
        {
            if (context == null || string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(text))
                return;

            string body = text.Trim();
            Context app = context.ApplicationContext ?? context;
            Task.Run(() =>
            {
                try
                {
                    IDeviceSmsService sms = TryGetSmsService();
                    if (sms != null)
                    {
                        if (!sms.HasSendPermission)
                        {
                            AnoteToast.Show(app, "SMS permission needed", FeedbackSeverity.Warning);
                            return;
                        }
                        sms.SendSmsAsync(address, body).GetAwaiter().GetResult();
                    }
                    else if (!SendFallback(app, address, body))
                    {
                        return;
                    }

                    NotifySmsChanged();
                    AnoteToast.Show(app, "Sent", FeedbackSeverity.Success);
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Error("aNote", "SMS reply failed: " + ex.Message);
                    AnoteToast.Show(app, "Could not send", FeedbackSeverity.Error);
                }
            });
        }

        private static void MarkReadFallback(Context context, long threadId)
        {
            var values = new ContentValues();
            values.Put("read", 1);
            context.ContentResolver.Update(
                Telephony.Sms.ContentUri,
                values,
                "thread_id=? AND read=0",
                new[] { threadId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }

        /// <returns>False when the user still needs to grant SMS permission.</returns>
        private static bool SendFallback(Context context, string address, string body)
        {
            if (context.CheckSelfPermission(Android.Manifest.Permission.SendSms) != Permission.Granted)
            {
                AnoteToast.Show(context, "SMS permission needed", FeedbackSeverity.Warning);
                return false;
            }

            global::Android.Telephony.SmsManager manager = global::Android.Telephony.SmsManager.Default;
            if (manager == null)
                throw new InvalidOperationException("SmsManager is not available.");

            if (body.Length > 160)
            {
                IList<string> parts = manager.DivideMessage(body);
                manager.SendMultipartTextMessage(address, null, parts, null, null);
            }
            else
            {
                manager.SendTextMessage(address, null, body, null, null);
            }

            if (IsDefaultSmsApp(context))
                RecordSent(context, address, body);
            return true;
        }

        private static void RecordSent(Context context, string address, string body)
        {
            try
            {
                long threadId = Telephony.Threads.GetOrCreateThreadId(context, address);
                var values = new ContentValues();
                values.Put("address", address);
                values.Put("body", body);
                values.Put("date", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                values.Put("read", 1);
                values.Put("type", 2);
                values.Put("thread_id", threadId);
                context.ContentResolver.Insert(Telephony.Sms.Sent.ContentUri, values);
            }
            catch (Exception)
            {
            }
        }

        private static bool IsDefaultSmsApp(Context context)
        {
            try
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                {
                    var roleManager = (global::Android.App.Roles.RoleManager)context.GetSystemService(Context.RoleService);
                    if (roleManager != null)
                        return roleManager.IsRoleHeld(global::Android.App.Roles.RoleManager.RoleSms);
                }

                string current = Settings.Secure.GetString(context.ContentResolver, "sms_default_application");
                return string.Equals(current, context.PackageName, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static IDeviceSmsService TryGetSmsService()
        {
            try
            {
                return Ioc.Instance.GetService<IDeviceSmsService>();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void NotifySmsChanged()
        {
            try
            {
                Ioc.Instance.GetService<IMessengerService>()?.Send(new SmsChangedMessage());
            }
            catch (Exception)
            {
            }
        }

        private static void ShowIme(Context context, View view)
        {
            try
            {
                var imm = (InputMethodManager)context.GetSystemService(Context.InputMethodService);
                imm?.ShowSoftInput(view, ShowFlags.Implicit);
            }
            catch (Exception)
            {
            }
        }

        private static void HideIme(Context context, View view)
        {
            try
            {
                var imm = (InputMethodManager)context.GetSystemService(Context.InputMethodService);
                imm?.HideSoftInputFromWindow(view.WindowToken, HideSoftInputFlags.None);
            }
            catch (Exception)
            {
            }
        }

        private sealed class ReplyFocusTouchListener : Java.Lang.Object, View.IOnTouchListener
        {
            private readonly Action _onFocus;

            public ReplyFocusTouchListener(Action onFocus)
            {
                _onFocus = onFocus;
            }

            public bool OnTouch(View v, MotionEvent e)
            {
                if (e.ActionMasked == MotionEventActions.Down)
                    _onFocus?.Invoke();
                return false;
            }
        }

        private sealed class SendEditorActionListener : Java.Lang.Object, TextView.IOnEditorActionListener
        {
            private readonly Action _submit;

            public SendEditorActionListener(Action submit)
            {
                _submit = submit;
            }

            public bool OnEditorAction(TextView v, ImeAction actionId, KeyEvent e)
            {
                bool send = actionId == ImeAction.Send
                    || (e != null && e.KeyCode == Keycode.Enter && e.Action == KeyEventActions.Down);
                if (!send)
                    return false;
                _submit?.Invoke();
                return true;
            }
        }
    }
}
