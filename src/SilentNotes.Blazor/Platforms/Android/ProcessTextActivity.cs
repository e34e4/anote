// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Models;
using SilentNotes.Platforms;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;
using SilentNotes.Workers;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using Uri = Android.Net.Uri;

namespace SilentNotes
{
    /// <summary>
    /// Handles the PROCESS_TEXT action, triggered when the user selects text in another app
    /// and chooses "aNote" from the system text selection context menu. Shows a URLCheck-style
    /// floating dialog where the user can pick what to do with the selected text.
    /// </summary>
    [Activity(
        Label = "aNote",
        Theme = "@android:style/Theme.DeviceDefault.Dialog.NoActionBar",
        Exported = true,
        ExcludeFromRecents = true,
        NoHistory = true,
        ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation)]
    [IntentFilter(
        new[] { Intent.ActionProcessText },
        Categories = new[] { Intent.CategoryDefault },
        DataMimeType = @"text/plain")]
    public class ProcessTextActivity : Activity
    {
        private EditText _textInput;
        private TextView _statusView;
        private LinearLayout _telegramRow;
        private bool _busy;
        private float _density;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            _density = Resources.DisplayMetrics.Density;

            string selectedText = Intent?.GetCharSequenceExtra(Intent.ExtraProcessText)?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(selectedText))
            {
                Finish();
                return;
            }

            ConfigureDialogWindow();
            BuildOverlayUi(selectedText);
        }

        private string CurrentText => (_textInput?.Text ?? string.Empty).Trim();

        private void ConfigureDialogWindow()
        {
            if (Window == null)
                return;

            Window.SetBackgroundDrawable(new ColorDrawable(Color.Transparent));
            Window.AddFlags(WindowManagerFlags.DimBehind);
            WindowManagerLayoutParams lp = Window.Attributes;
            if (lp != null)
            {
                lp.DimAmount = 0.6f;
                lp.Width = (int)(Resources.DisplayMetrics.WidthPixels * 0.94f);
                lp.Height = ViewGroup.LayoutParams.WrapContent;
                lp.Gravity = GravityFlags.Center;
                Window.Attributes = lp;
            }
        }

        private void BuildOverlayUi(string initialText)
        {
            int pad = (int)(14 * _density);

            var card = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
            };
            card.SetPadding(pad, pad, pad, pad);
            var cardBg = new GradientDrawable();
            cardBg.SetColor(Color.ParseColor("#121212"));
            cardBg.SetCornerRadius(16 * _density);
            cardBg.SetStroke((int)(1 * _density), Color.ParseColor("#333333"));
            card.Background = cardBg;

            // Header row: Title + Close button
            var headerRow = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
            };
            headerRow.SetGravity(GravityFlags.CenterVertical);

            var titleView = new TextView(this)
            {
                Text = "aNote",
                TextSize = 16f,
            };
            titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            titleView.SetTextColor(Color.White);
            headerRow.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            TextView closeBtn = CreateActionChip("✕", "#222222", "#FFFFFF");
            closeBtn.Click += (s, e) => Finish();
            headerRow.AddView(closeBtn);
            card.AddView(headerRow);

            // Editable selected text field
            _textInput = new EditText(this)
            {
                Text = initialText,
                TextSize = 13.5f,
                InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
            };
            _textInput.SetMinLines(1);
            _textInput.SetMaxLines(4);
            _textInput.SetTextColor(Color.White);
            _textInput.SetHintTextColor(Color.ParseColor("#777777"));
            int inputPad = (int)(10 * _density);
            _textInput.SetPadding(inputPad, inputPad, inputPad, inputPad);
            var inputBg = new GradientDrawable();
            inputBg.SetColor(Color.ParseColor("#050505"));
            inputBg.SetCornerRadius(10 * _density);
            inputBg.SetStroke((int)(1 * _density), Color.ParseColor("#2E2E2E"));
            _textInput.Background = inputBg;

            var inputParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            inputParams.SetMargins(0, (int)(10 * _density), 0, (int)(8 * _density));
            card.AddView(_textInput, inputParams);

            // Status message line (used for async operations / errors)
            _statusView = new TextView(this)
            {
                TextSize = 12f,
                Visibility = ViewStates.Gone,
            };
            _statusView.SetPadding(0, 0, 0, (int)(8 * _density));
            card.AddView(_statusView);

            // Actions list
            var actionsHeader = new TextView(this)
            {
                Text = "CHOOSE ACTION",
                TextSize = 11.5f,
            };
            actionsHeader.SetTextColor(Color.ParseColor("#9E9E9E"));
            actionsHeader.SetPadding(0, (int)(2 * _density), 0, (int)(6 * _density));
            card.AddView(actionsHeader);

            card.AddView(CreateActionRow(
                "🔍",
                "Search in DuckDuckGo",
                "Open in a new Abro tab",
                SearchInDuckDuckGo));

            card.AddView(CreateActionRow(
                "📋",
                "Copy to clipboard",
                "Copy selected text",
                CopyToClipboard));

            card.AddView(CreateActionRow(
                "📝",
                "Add to today's note",
                "Append as a new line / sub-task",
                AddToTodayNote));

            _telegramRow = CreateActionRow(
                "✈️",
                "Save to Telegram",
                "Send to Saved Messages (last active account)",
                async () => await SaveToTelegramAsync().ConfigureAwait(true));
            card.AddView(_telegramRow);

            card.AddView(CreateActionRow(
                "💬",
                "Send as new SMS",
                "Open SMS composer with this text",
                SendAsSms,
                isLast: true));

            SetContentView(card);
        }

        private LinearLayout CreateActionRow(
            string icon,
            string title,
            string subtitle,
            Action onClick,
            bool isLast = false)
        {
            int padH = (int)(12 * _density);
            int padV = (int)(10 * _density);

            var row = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true,
            };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(padH, padV, padH, padV);

            var rowBg = new GradientDrawable();
            rowBg.SetColor(Color.ParseColor("#1B1B1B"));
            rowBg.SetCornerRadius(10 * _density);
            rowBg.SetStroke((int)(1 * _density), Color.ParseColor("#2B2B2B"));
            row.Background = rowBg;

            var rowParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            rowParams.SetMargins(0, 0, 0, isLast ? 0 : (int)(6 * _density));
            row.LayoutParameters = rowParams;

            var iconView = new TextView(this)
            {
                Text = icon,
                TextSize = 18f,
                Gravity = GravityFlags.Center,
            };
            var iconParams = new LinearLayout.LayoutParams((int)(32 * _density), ViewGroup.LayoutParams.WrapContent);
            iconParams.SetMargins(0, 0, (int)(10 * _density), 0);
            row.AddView(iconView, iconParams);

            var textCol = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
            };
            var titleView = new TextView(this)
            {
                Text = title,
                TextSize = 14.5f,
            };
            titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            titleView.SetTextColor(Color.White);
            textCol.AddView(titleView);

            var subView = new TextView(this)
            {
                Text = subtitle,
                TextSize = 11.5f,
            };
            subView.SetTextColor(Color.ParseColor("#888888"));
            textCol.AddView(subView);

            row.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.Click += (s, e) =>
            {
                if (_busy)
                    return;
                onClick?.Invoke();
            };

            return row;
        }

        private TextView CreateActionChip(string text, string bgHex, string fgHex)
        {
            var tv = new TextView(this)
            {
                Text = text,
                TextSize = 12.5f,
                Gravity = GravityFlags.Center,
            };
            tv.SetTextColor(Color.ParseColor(fgHex));
            int hPad = (int)(10 * _density);
            int vPad = (int)(7 * _density);
            tv.SetPadding(hPad, vPad, hPad, vPad);

            var bg = new GradientDrawable();
            bg.SetColor(Color.ParseColor(bgHex));
            bg.SetCornerRadius(8 * _density);
            bg.SetStroke((int)(1 * _density), Color.ParseColor("#33FFFFFF"));
            tv.Background = bg;
            return tv;
        }

        private void ShowStatus(string text, Color color)
        {
            if (_statusView == null)
                return;

            _statusView.Visibility = ViewStates.Visible;
            _statusView.Text = text;
            _statusView.SetTextColor(color);
        }

        private void SearchInDuckDuckGo()
        {
            string text = CurrentText;
            if (string.IsNullOrWhiteSpace(text))
                return;

            try
            {
                string searchUrl = "https://duckduckgo.com/?q=" + System.Uri.EscapeDataString(text);
                var intent = new Intent(this, typeof(AbroBrowserActivity));
                intent.PutExtra(AbroBrowserActivity.ExtraUrl, searchUrl);
                intent.PutExtra(global::Android.Provider.Browser.ExtraCreateNewTab, true);
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ReorderToFront | ActivityFlags.SingleTop);
                StartActivity(intent);
                Finish();
            }
            catch (Exception ex)
            {
                ShowStatus("Could not open Abro: " + ex.Message, Color.ParseColor("#F87171"));
                Toast.MakeText(this, "Could not open Abro: " + ex.Message, ToastLength.Short)?.Show();
            }
        }

        private void CopyToClipboard()
        {
            string text = CurrentText;
            if (string.IsNullOrWhiteSpace(text))
                return;

            try
            {
                var cm = GetSystemService(ClipboardService) as global::Android.Content.ClipboardManager;
                if (cm == null)
                {
                    Toast.MakeText(this, "Clipboard unavailable", ToastLength.Short)?.Show();
                    return;
                }

                cm.PrimaryClip = ClipData.NewPlainText("Text", text);
                Toast.MakeText(this, "Copied to clipboard", ToastLength.Short)?.Show();
                Finish();
            }
            catch (Exception ex)
            {
                ShowStatus("Copy failed: " + ex.Message, Color.ParseColor("#F87171"));
                Toast.MakeText(this, "Copy failed: " + ex.Message, ToastLength.Short)?.Show();
            }
        }

        private void AddToTodayNote()
        {
            string text = CurrentText;
            if (string.IsNullOrWhiteSpace(text))
                return;

            try
            {
                IServiceProvider sp = TryGetServiceProvider(out bool isolated);
                IRepositoryStorageService repo = sp?.GetService<IRepositoryStorageService>();
                if (repo == null)
                {
                    ShowStatus("Could not access notes storage", Color.ParseColor("#F87171"));
                    Toast.MakeText(this, "Could not access notes storage", ToastLength.Short)?.Show();
                    return;
                }

                if (isolated)
                    repo.ClearCache();

                RepositoryStorageLoadResult loadResult = repo.LoadRepositoryOrDefault(out NoteRepositoryModel model);
                if (loadResult == RepositoryStorageLoadResult.InvalidRepository
                    || model == null
                    || ReferenceEquals(NoteRepositoryModel.InvalidRepository, model))
                {
                    ShowStatus("Could not load notes", Color.ParseColor("#F87171"));
                    Toast.MakeText(this, "Could not load notes", ToastLength.Short)?.Show();
                    return;
                }

                NoteModel today = DailyNoteHelper.EnsureTodayWithoutCalendar(model, out _);
                if (!DailyNoteHelper.AppendLine(today, text) || !repo.TrySaveRepository(model))
                {
                    ShowStatus("Could not save today's note", Color.ParseColor("#F87171"));
                    Toast.MakeText(this, "Could not save today's note", ToastLength.Short)?.Show();
                    return;
                }

                if (!isolated)
                {
                    try
                    {
                        sp.GetService<IMessengerService>()?.Send(new NotesChangedMessage());
                    }
                    catch
                    {
                    }
                }

                Toast.MakeText(this, "Added to today's note", ToastLength.Short)?.Show();
                Finish();
            }
            catch (Exception ex)
            {
                ShowStatus("Error: " + ex.Message, Color.ParseColor("#F87171"));
                Toast.MakeText(this, "Error: " + ex.Message, ToastLength.Short)?.Show();
            }
        }

        private async Task SaveToTelegramAsync()
        {
            string text = CurrentText;
            if (string.IsNullOrWhiteSpace(text))
                return;

            _busy = true;
            if (_telegramRow != null)
                _telegramRow.Alpha = 0.6f;
            ShowStatus("Connecting and saving to Telegram…", Color.ParseColor("#94A3B8"));

            try
            {
                IServiceProvider sp = TryGetServiceProvider(out _);
                ITelegramService telegram = sp?.GetService<ITelegramService>();
                if (telegram == null)
                {
                    ShowStatus("Telegram service unavailable", Color.ParseColor("#F87171"));
                    Toast.MakeText(this, "Telegram service unavailable", ToastLength.Long)?.Show();
                    return;
                }

                TelegramOperationResult result = await telegram.SendToSavedMessagesAsync(text).ConfigureAwait(true);
                if (result != null && result.Success)
                {
                    Toast.MakeText(this, "Saved to Telegram", ToastLength.Short)?.Show();
                    Finish();
                }
                else
                {
                    string err = result?.ErrorMessage ?? "Could not send to Telegram.";
                    ShowStatus("Telegram: " + err, Color.ParseColor("#F87171"));
                    Toast.MakeText(this, err, ToastLength.Long)?.Show();
                }
            }
            catch (Exception ex)
            {
                ShowStatus("Telegram error: " + ex.Message, Color.ParseColor("#F87171"));
                Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show();
            }
            finally
            {
                _busy = false;
                if (_telegramRow != null)
                    _telegramRow.Alpha = 1f;
            }
        }

        private void SendAsSms()
        {
            string text = CurrentText;
            if (string.IsNullOrWhiteSpace(text))
                return;

            try
            {
                var intent = new Intent(Intent.ActionSendto, Uri.Parse("smsto:"));
                intent.PutExtra("sms_body", text);
                intent.AddFlags(ActivityFlags.NewTask);
                StartActivity(intent);
                Finish();
            }
            catch (Exception ex)
            {
                ShowStatus("Could not open SMS: " + ex.Message, Color.ParseColor("#F87171"));
                Toast.MakeText(this, "Could not open SMS: " + ex.Message, ToastLength.Short)?.Show();
            }
        }

        private IServiceProvider TryGetServiceProvider(out bool isolated)
        {
            isolated = false;
            try
            {
                if (Ioc.Instance != null && Ioc.Instance.GetService<IRepositoryStorageService>() != null)
                    return Ioc.Instance;
            }
            catch
            {
            }

            try
            {
                var services = new ServiceCollection();
                MauiProgram.RegisterSharedServices(services);
                MauiProgram.RegisterPlatformServices(services);
                ServiceProvider sp = services.BuildServiceProvider();
                sp.GetService<IAppContextService>()?.InitializeWithContextOnly(ApplicationContext ?? this);
                isolated = true;
                return sp;
            }
            catch
            {
                return null;
            }
        }
    }
}
