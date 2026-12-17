// Copyright © 2024 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.Provider;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Views.Accessibility;
using Android.Views.InputMethods;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Models;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;
using SilentNotes.ViewModels;
using SilentNotes.Workers;
using RouteNames = SilentNotes.RouteNames;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using Uri = Android.Net.Uri;


namespace SilentNotes.Platforms
{
    public partial class FloatingButtonAccessibilityService
    {
        internal void ToggleMiniPadOverlay()
        {
            if (_miniPadOverlayView != null)
                HideMiniPadOverlay();
            else
                ShowMiniPadOverlay();
        }

        internal void ShowMiniPadOverlay()
        {
            if (_miniPadOverlayView != null || _windowManager == null)
                return;

            try
            {
                float density = Resources.DisplayMetrics.Density;
                int screenW = Resources.DisplayMetrics.WidthPixels;
                int screenH = Resources.DisplayMetrics.HeightPixels;

                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                int defaultWidth = (int)Math.Min(screenW * 0.92f, 320 * density);
                int defaultHeight = (int)(220 * density);
                int minWidth = (int)(200 * density);
                int minHeight = (int)(44 * density);

                int winWidth = Math.Clamp(preferences.GetInt(PreferenceKeyMiniPadWidth, defaultWidth), minWidth, screenW);
                int winHeight = Math.Clamp(preferences.GetInt(PreferenceKeyMiniPadHeight, defaultHeight), minHeight, screenH);
                int defaultX = Math.Max(0, (screenW - winWidth) / 2);
                int defaultY = Math.Max(0, (screenH - winHeight) / 3);
                int winX = Math.Clamp(preferences.GetInt(PreferenceKeyMiniPadX, defaultX), 0, Math.Max(0, screenW - minWidth / 2));
                int winY = Math.Clamp(preferences.GetInt(PreferenceKeyMiniPadY, defaultY), 0, Math.Max(0, screenH - minHeight / 2));
                _miniPadCollapsed = preferences.GetBoolean("minipad_collapsed", false);

                var card = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical,
                    Clickable = true,
                };
                int cardPad = (int)(10 * density);
                card.SetPadding(cardPad, cardPad, cardPad, (int)(6 * density));

                var cardBg = new GradientDrawable();
                cardBg.SetColor(Color.ParseColor("#F2101010"));
                cardBg.SetCornerRadius(16 * density);
                cardBg.SetStroke((int)(1.5f * density), Color.ParseColor("#38BDF8"));
                card.Background = cardBg;

                var headerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                headerRow.SetGravity(GravityFlags.CenterVertical);
                headerRow.SetPadding((int)(4 * density), (int)(2 * density), (int)(4 * density), (int)(6 * density));
                int btnPad = (int)(6 * density);

                var titleView = new TextView(this)
                {
                    Text = "Mini-pad",
                    TextSize = 13.5f,
                };
                titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                titleView.SetTextColor(Color.White);
                headerRow.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                var collapseBtn = new TextView(this)
                {
                    Text = _miniPadCollapsed ? "▸" : "▾",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                collapseBtn.SetTextColor(Color.ParseColor("#38BDF8"));
                collapseBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                collapseBtn.Click += (s, e) => ToggleMiniPadCollapsed(collapseBtn);
                headerRow.AddView(collapseBtn);

                var closeBtn = new TextView(this)
                {
                    Text = "✕",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                closeBtn.SetTextColor(Color.ParseColor("#BDBDBD"));
                closeBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                closeBtn.Click += (s, e) => HideMiniPadOverlay();
                headerRow.AddView(closeBtn);

                headerRow.SetOnTouchListener(new MiniPadDragTouchListener(this));
                card.AddView(headerRow);

                _miniPadBodyContainer = new LinearLayout(this) { Orientation = Orientation.Vertical };
                _miniPadBodyContainer.Visibility = _miniPadCollapsed ? ViewStates.Gone : ViewStates.Visible;

                _miniPadPreviewView = new TextView(this)
                {
                    TextSize = 13f,
                    Gravity = GravityFlags.Top | GravityFlags.Start,
                };
                _miniPadPreviewView.SetTextColor(Color.ParseColor("#E2E8F0"));
                _miniPadPreviewView.SetPadding(0, 0, 0, (int)(6 * density));
                RefreshMiniPadOverlayPreview();
                _miniPadPreviewView.Click += (s, e) => OpenMiniPadActivity();
                _miniPadPreviewView.LongClick += (s, e) =>
                {
                    OpenMiniPadActivity();
                    e.Handled = true;
                };
                _miniPadBodyContainer.AddView(_miniPadPreviewView);

                var clipHint = new TextView(this)
                {
                    Text = "Tap clip to paste",
                    TextSize = 10f,
                };
                clipHint.SetTextColor(Color.ParseColor("#94A3B8"));
                _miniPadBodyContainer.AddView(clipHint);

                var clipScroll = new global::Android.Widget.ScrollView(this);
                var clipList = new LinearLayout(this) { Orientation = Orientation.Vertical };
                foreach (string clip in global::SilentNotes.MiniPadActivity.GetRecentClipboardTexts())
                {
                    string text = clip;
                    var row = new TextView(this)
                    {
                        Text = global::SilentNotes.MiniPadActivity.TruncatePreview(text, 100),
                        TextSize = 11f,
                    };
                    row.SetTextColor(Color.ParseColor("#CBD5E1"));
                    row.SetPadding(0, (int)(3 * density), 0, (int)(3 * density));
                    row.Clickable = true;
                    row.Click += (s, e) => AppendMiniPadDraft(text);
                    clipList.AddView(row);
                }
                if (clipList.ChildCount == 0)
                {
                    var empty = new TextView(this) { Text = "No recent text clips", TextSize = 10f };
                    empty.SetTextColor(Color.ParseColor("#757575"));
                    clipList.AddView(empty);
                }
                clipScroll.AddView(clipList);
                _miniPadBodyContainer.AddView(clipScroll, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, (int)(72 * density)));

                var actions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                actions.SetGravity(GravityFlags.End);
                actions.SetPadding(0, (int)(6 * density), 0, 0);

                AddMiniPadActionButton(actions, "✏️", density, OpenMiniPadActivity);
                AddMiniPadActionButton(actions, "Save", density, () => SaveMiniPadDraftToScratchpad());
                AddMiniPadActionButton(actions, "Clear", density, () =>
                {
                    global::SilentNotes.MiniPadActivity.StoreDraft(this, string.Empty);
                    RefreshMiniPadOverlayPreview();
                });
                _miniPadBodyContainer.AddView(actions);

                card.AddView(_miniPadBodyContainer);

                _miniPadLayoutParams = new WindowManagerLayoutParams(
                    winWidth,
                    _miniPadCollapsed ? ViewGroup.LayoutParams.WrapContent : winHeight,
                    WindowManagerTypes.AccessibilityOverlay,
                    WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal,
                    Format.Translucent)
                {
                    Gravity = GravityFlags.Top | GravityFlags.Start,
                    X = winX,
                    Y = winY,
                };

                _miniPadOverlayView = card;
                _windowManager.AddView(_miniPadOverlayView, _miniPadLayoutParams);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show mini-pad overlay: " + ex);
                _miniPadOverlayView = null;
                _miniPadLayoutParams = null;
                _miniPadBodyContainer = null;
                _miniPadPreviewView = null;
            }
        }

        internal void RefreshMiniPadOverlayPreview()
        {
            if (_miniPadPreviewView == null)
                return;

            string draft = global::SilentNotes.MiniPadActivity.LoadDraft(this);
            _miniPadPreviewView.Text = string.IsNullOrWhiteSpace(draft)
                ? "Tap to type…"
                : global::SilentNotes.MiniPadActivity.TruncatePreview(draft, 200);
        }

        private void ToggleMiniPadCollapsed(TextView collapseBtn)
        {
            if (_miniPadBodyContainer == null || _miniPadLayoutParams == null || _windowManager == null)
                return;

            _miniPadCollapsed = !_miniPadCollapsed;
            _miniPadBodyContainer.Visibility = _miniPadCollapsed ? ViewStates.Gone : ViewStates.Visible;
            collapseBtn.Text = _miniPadCollapsed ? "▸" : "▾";

            if (_miniPadCollapsed)
            {
                _miniPadLayoutParams.Height = ViewGroup.LayoutParams.WrapContent;
            }
            else
            {
                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                int screenH = Resources.DisplayMetrics.HeightPixels;
                int minHeight = (int)(160 * Resources.DisplayMetrics.Density);
                _miniPadLayoutParams.Height = Math.Clamp(
                    preferences.GetInt(PreferenceKeyMiniPadHeight, (int)(220 * Resources.DisplayMetrics.Density)),
                    minHeight,
                    screenH);
            }

            try
            {
                _windowManager.UpdateViewLayout(_miniPadOverlayView, _miniPadLayoutParams);
                GetSharedPreferences(PreferencesName, FileCreationMode.Private)
                    ?.Edit()
                    ?.PutBoolean("minipad_collapsed", _miniPadCollapsed)
                    ?.Apply();
            }
            catch (Exception)
            {
            }
        }

        private static void AddMiniPadActionButton(LinearLayout parent, string label, float density, System.Action onClick)
        {
            var button = new TextView(parent.Context)
            {
                Text = label,
                TextSize = 12f,
                Gravity = GravityFlags.Center,
            };
            button.SetTextColor(Color.ParseColor("#38BDF8"));
            button.SetPadding((int)(10 * density), (int)(4 * density), (int)(10 * density), (int)(4 * density));
            button.Clickable = true;
            button.Click += (s, e) => onClick?.Invoke();
            parent.AddView(button);
        }

        private void AppendMiniPadDraft(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            string draft = global::SilentNotes.MiniPadActivity.LoadDraft(this);
            if (!string.IsNullOrEmpty(draft))
                draft += "\n";
            draft += text.Trim();
            global::SilentNotes.MiniPadActivity.StoreDraft(this, draft);
            RefreshMiniPadOverlayPreview();
        }

        private void SaveMiniPadDraftToScratchpad()
        {
            string text = global::SilentNotes.MiniPadActivity.LoadDraft(this);
            if (string.IsNullOrWhiteSpace(text))
            {
                Toast.MakeText(this, "Nothing to save", ToastLength.Short)?.Show();
                return;
            }

            try
            {
                IRepositoryStorageService repositoryService = Ioc.Instance.GetService<IRepositoryStorageService>();
                repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
                CaptureNoteHelper.AppendScratchpad(repository, text);
                repositoryService.TrySaveRepository(repository);
                Ioc.Instance.GetService<IMessengerService>()?.Send(new NotesChangedMessage());
                global::SilentNotes.MiniPadActivity.StoreDraft(this, string.Empty);
                RefreshMiniPadOverlayPreview();
                AnoteToast.Show(this, "Saved to the Scratchpad note", FeedbackSeverity.Info);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Mini-pad save failed: " + ex);
                Toast.MakeText(this, "Could not save", ToastLength.Short)?.Show();
            }
        }

        internal void HideMiniPadOverlay()
        {
            if (_miniPadOverlayView == null || _windowManager == null)
                return;

            try
            {
                _windowManager.RemoveView(_miniPadOverlayView);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not hide mini-pad overlay: " + ex);
            }

            _miniPadOverlayView = null;
            _miniPadLayoutParams = null;
            _miniPadBodyContainer = null;
            _miniPadPreviewView = null;
        }

        private void SaveMiniPadBounds()
        {
            if (_miniPadLayoutParams == null)
                return;
            try
            {
                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                preferences.Edit()
                    .PutInt(PreferenceKeyMiniPadX, _miniPadLayoutParams.X)
                    .PutInt(PreferenceKeyMiniPadY, _miniPadLayoutParams.Y)
                    .PutInt(PreferenceKeyMiniPadWidth, _miniPadLayoutParams.Width)
                    .PutInt(PreferenceKeyMiniPadHeight, _miniPadLayoutParams.Height)
                    .Apply();
            }
            catch (Exception)
            {
            }
        }

        internal void OpenMiniPadActivity()
        {
            try
            {
                string draft = global::SilentNotes.MiniPadActivity.LoadDraft(this);
                var intent = new Intent(this, typeof(global::SilentNotes.MiniPadActivity));
                intent.PutExtra(global::SilentNotes.MiniPadActivity.ExtraDraft, draft);
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ReorderToFront);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not open MiniPadActivity: " + ex);
            }
        }


        /// <summary>
        /// Shows a movable/resizable floating image window using the same Accessibility overlay
        /// style as the quick menu. Returns false if the path is missing or the overlay cannot be shown.
        /// </summary>
        internal bool ShowImageOverlay(string path, string title = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                return false;

            if (_windowManager == null)
                _windowManager = ResolveWindowManager();
            if (_windowManager == null)
                return false;

            try
            {
                HideImageOverlay();

                float density = Resources.DisplayMetrics.Density;
                int screenW = Resources.DisplayMetrics.WidthPixels;
                int screenH = Resources.DisplayMetrics.HeightPixels;

                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                int defaultWidth = (int)Math.Min(screenW * 0.92f, 420 * density);
                int defaultHeight = Math.Max((int)(280 * density), (int)(screenH * 0.55f));
                int minWidth = (int)(180 * density);
                int minHeight = (int)(160 * density);

                int winWidth = Math.Clamp(preferences.GetInt(PreferenceKeyImageWidth, defaultWidth), minWidth, screenW);
                int winHeight = Math.Clamp(preferences.GetInt(PreferenceKeyImageHeight, defaultHeight), minHeight, screenH);
                int defaultX = Math.Max(0, (screenW - winWidth) / 2);
                int defaultY = Math.Max(0, (screenH - winHeight) / 2);
                int winX = Math.Clamp(preferences.GetInt(PreferenceKeyImageX, defaultX), 0, Math.Max(0, screenW - minWidth / 2));
                int winY = Math.Clamp(preferences.GetInt(PreferenceKeyImageY, defaultY), 0, Math.Max(0, screenH - minHeight / 2));

                Bitmap bitmap = BitmapFactory.DecodeFile(path);
                if (bitmap == null)
                    return false;

                _imageOverlayBitmap = bitmap;
                _imageOverlayPath = path;

                var card = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical,
                    Clickable = true,
                };
                int cardPad = (int)(10 * density);
                card.SetPadding(cardPad, cardPad, cardPad, (int)(6 * density));

                var cardBg = new GradientDrawable();
                cardBg.SetColor(Color.ParseColor("#F2101010"));
                cardBg.SetCornerRadius(16 * density);
                cardBg.SetStroke((int)(1.5f * density), Color.ParseColor("#38BDF8"));
                card.Background = cardBg;

                var headerRow = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                };
                headerRow.SetGravity(GravityFlags.CenterVertical);
                headerRow.SetPadding((int)(4 * density), (int)(2 * density), (int)(4 * density), (int)(6 * density));
                int btnPad = (int)(6 * density);

                string headerTitle = string.IsNullOrWhiteSpace(title)
                    ? System.IO.Path.GetFileName(path)
                    : title;
                if (string.IsNullOrWhiteSpace(headerTitle))
                    headerTitle = "Image";

                var titleView = new TextView(this)
                {
                    Text = "⠿ " + headerTitle,
                    TextSize = 13.5f,
                    Ellipsize = global::Android.Text.TextUtils.TruncateAt.End,
                };
                titleView.SetSingleLine(true);
                titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                titleView.SetTextColor(Color.White);
                headerRow.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                var editBtn = new TextView(this)
                {
                    Text = "Edit",
                    TextSize = 12f,
                    Gravity = GravityFlags.Center,
                };
                editBtn.SetTextColor(Color.ParseColor("#38BDF8"));
                editBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                editBtn.Click += (s, e) => OpenImageOverlayEditor();
                headerRow.AddView(editBtn);

                var closeBtn = new TextView(this)
                {
                    Text = "✕",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                closeBtn.SetTextColor(Color.ParseColor("#BDBDBD"));
                closeBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                closeBtn.Click += (s, e) => HideImageOverlay();
                headerRow.AddView(closeBtn);

                headerRow.SetOnTouchListener(new ImageDragTouchListener(this));
                card.AddView(headerRow);

                _imageOverlayImageView = new ImageView(this);
                _imageOverlayImageView.SetScaleType(ImageView.ScaleType.FitCenter);
                _imageOverlayImageView.SetImageBitmap(_imageOverlayBitmap);
                _imageOverlayImageView.SetBackgroundColor(Color.Black);
                // Drag from the picture area as well (same as moving the quick-menu window).
                _imageOverlayImageView.SetOnTouchListener(new ImageDragTouchListener(this));
                card.AddView(_imageOverlayImageView, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, 0, 1f));

                var footerRow = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                };
                footerRow.SetGravity(GravityFlags.CenterVertical);
                footerRow.SetPadding(0, (int)(4 * density), 0, 0);

                var bottomResizePill = new TextView(this)
                {
                    Text = "═══",
                    TextSize = 11f,
                    Gravity = GravityFlags.Center,
                };
                bottomResizePill.SetTextColor(Color.ParseColor("#757575"));
                bottomResizePill.SetOnTouchListener(new ImageResizeTouchListener(this, resizeWidth: false, resizeHeight: true, minWidth, minHeight, screenW, screenH));
                footerRow.AddView(bottomResizePill, new LinearLayout.LayoutParams(0, (int)(22 * density), 1f));

                var cornerGrip = new TextView(this)
                {
                    Text = "◢",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                cornerGrip.SetTextColor(Color.ParseColor("#38BDF8"));
                cornerGrip.SetPadding((int)(8 * density), 0, (int)(4 * density), 0);
                cornerGrip.SetOnTouchListener(new ImageResizeTouchListener(this, resizeWidth: true, resizeHeight: true, minWidth, minHeight, screenW, screenH));
                footerRow.AddView(cornerGrip, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, (int)(22 * density)));

                card.AddView(footerRow, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                _imageLayoutParams = new WindowManagerLayoutParams(
                    winWidth,
                    winHeight,
                    WindowManagerTypes.AccessibilityOverlay,
                    WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal,
                    Format.Translucent)
                {
                    Gravity = GravityFlags.Top | GravityFlags.Start,
                    X = winX,
                    Y = winY,
                };

                _imageOverlayView = card;
                _windowManager.AddView(_imageOverlayView, _imageLayoutParams);
                return true;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show floating image overlay: " + ex);
                HideImageOverlay();
                return false;
            }
        }

        internal void HideImageOverlay()
        {
            if (_imageOverlayView != null && _windowManager != null)
            {
                try
                {
                    _windowManager.RemoveView(_imageOverlayView);
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Error(LogTag, "Could not hide floating image overlay: " + ex);
                }
            }

            _imageOverlayView = null;
            _imageLayoutParams = null;
            _imageOverlayImageView = null;
            _imageOverlayPath = null;

            try
            {
                _imageOverlayBitmap?.Recycle();
            }
            catch (Exception)
            {
            }
            _imageOverlayBitmap = null;
        }

        private void SaveImageBounds()
        {
            if (_imageLayoutParams == null)
                return;
            try
            {
                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                preferences.Edit()
                    .PutInt(PreferenceKeyImageX, _imageLayoutParams.X)
                    .PutInt(PreferenceKeyImageY, _imageLayoutParams.Y)
                    .PutInt(PreferenceKeyImageWidth, _imageLayoutParams.Width)
                    .PutInt(PreferenceKeyImageHeight, _imageLayoutParams.Height)
                    .Apply();
            }
            catch (Exception)
            {
            }
        }

        private void OpenImageOverlayEditor()
        {
            try
            {
                string path = _imageOverlayPath;
                if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                    return;

                Intent intent = SilentNotes.ImageEditorActivity.CreateIntent(this, path, floating: true);
                intent.AddFlags(ActivityFlags.NewTask);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not open image editor from overlay: " + ex);
            }
        }

        /// <summary>
        /// Shows a movable/resizable floating video player (accessibility overlay). Returns false on failure.
        /// Uses TextureView+MediaPlayer — VideoView/SurfaceView stays black in WindowManager overlays.
        /// </summary>
        internal bool ShowVideoOverlay(string path, string title = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                return false;

            if (_windowManager == null)
                _windowManager = ResolveWindowManager();
            if (_windowManager == null)
                return false;

            try
            {
                HideVideoOverlay();

                float density = Resources.DisplayMetrics.Density;
                int screenW = Resources.DisplayMetrics.WidthPixels;
                int screenH = Resources.DisplayMetrics.HeightPixels;

                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                int defaultWidth = (int)Math.Min(screenW * 0.92f, 440 * density);
                int defaultHeight = Math.Max((int)(220 * density), (int)(screenH * 0.5f));
                int minWidth = (int)(200 * density);
                int minHeight = (int)(140 * density);

                int winWidth = Math.Clamp(preferences.GetInt(PreferenceKeyVideoWidth, defaultWidth), minWidth, screenW);
                int winHeight = Math.Clamp(preferences.GetInt(PreferenceKeyVideoHeight, defaultHeight), minHeight, screenH);
                int defaultX = Math.Max(0, (screenW - winWidth) / 2);
                int defaultY = Math.Max(0, (screenH - winHeight) / 2);
                int winX = Math.Clamp(preferences.GetInt(PreferenceKeyVideoX, defaultX), 0, Math.Max(0, screenW - minWidth / 2));
                int winY = Math.Clamp(preferences.GetInt(PreferenceKeyVideoY, defaultY), 0, Math.Max(0, screenH - minHeight / 2));

                _videoOverlayPlaylist = BuildVideoPlaylist(path);
                _videoOverlayIndex = Math.Max(0, _videoOverlayPlaylist.IndexOf(path));
                if (_videoOverlayIndex < 0)
                {
                    _videoOverlayPlaylist.Insert(0, path);
                    _videoOverlayIndex = 0;
                }

                _videoOverlayPath = path;

                var card = new LinearLayout(this)
                {
                    Orientation = Orientation.Vertical,
                    Clickable = true,
                };
                int cardPad = (int)(10 * density);
                card.SetPadding(cardPad, cardPad, cardPad, (int)(6 * density));

                var cardBg = new GradientDrawable();
                cardBg.SetColor(Color.ParseColor("#F2101010"));
                cardBg.SetCornerRadius(16 * density);
                cardBg.SetStroke((int)(1.5f * density), Color.ParseColor("#38BDF8"));
                card.Background = cardBg;

                var headerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                headerRow.SetGravity(GravityFlags.CenterVertical);
                headerRow.SetPadding((int)(4 * density), (int)(2 * density), (int)(4 * density), (int)(6 * density));
                int btnPad = (int)(6 * density);

                string headerTitle = string.IsNullOrWhiteSpace(title)
                    ? System.IO.Path.GetFileName(path)
                    : title;
                if (string.IsNullOrWhiteSpace(headerTitle))
                    headerTitle = "Video";

                var titleView = new TextView(this)
                {
                    Text = "⠿ " + headerTitle,
                    TextSize = 13.5f,
                    Ellipsize = global::Android.Text.TextUtils.TruncateAt.End,
                };
                titleView.SetSingleLine(true);
                titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                titleView.SetTextColor(Color.White);
                titleView.Tag = "video_title";
                headerRow.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                var editBtn = new TextView(this)
                {
                    Text = "Edit",
                    TextSize = 12f,
                    Gravity = GravityFlags.Center,
                };
                editBtn.SetTextColor(Color.ParseColor("#38BDF8"));
                editBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                editBtn.Click += (s, e) => OpenVideoOverlayEditor();
                headerRow.AddView(editBtn);

                var closeBtn = new TextView(this)
                {
                    Text = "✕",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                closeBtn.SetTextColor(Color.ParseColor("#BDBDBD"));
                closeBtn.SetPadding(btnPad, (int)(2 * density), btnPad, (int)(2 * density));
                closeBtn.Click += (s, e) => HideVideoOverlay();
                headerRow.AddView(closeBtn);

                headerRow.SetOnTouchListener(new VideoDragTouchListener(this));
                card.AddView(headerRow);

                // TextureView composites in overlays; VideoView/SurfaceView does not (black frame).
                _videoOverlayTexture = new TextureView(this);
                _videoOverlayTexture.SurfaceTextureListener = new VideoOverlaySurfaceListener(this);
                card.AddView(_videoOverlayTexture, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, 0, 1f));

                var transportRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                transportRow.SetGravity(GravityFlags.Center);
                transportRow.SetPadding(0, (int)(4 * density), 0, (int)(2 * density));

                TextView MakeTransportBtn(string label, System.Action onClick)
                {
                    var btn = new TextView(this)
                    {
                        Text = label,
                        TextSize = 16f,
                        Gravity = GravityFlags.Center,
                    };
                    btn.SetTextColor(Color.White);
                    btn.SetPadding((int)(14 * density), (int)(4 * density), (int)(14 * density), (int)(4 * density));
                    btn.Click += (s, e) => onClick();
                    return btn;
                }

                transportRow.AddView(MakeTransportBtn("⏮", () => PlayVideoOverlayRelative(-1)));
                _videoPlayPauseBtn = MakeTransportBtn("⏸", () => ToggleVideoOverlayPlayPause());
                transportRow.AddView(_videoPlayPauseBtn);
                transportRow.AddView(MakeTransportBtn("⏭", () => PlayVideoOverlayRelative(1)));
                card.AddView(transportRow, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                var footerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                footerRow.SetGravity(GravityFlags.CenterVertical);
                footerRow.SetPadding(0, (int)(2 * density), 0, 0);

                var bottomResizePill = new TextView(this)
                {
                    Text = "═══",
                    TextSize = 11f,
                    Gravity = GravityFlags.Center,
                };
                bottomResizePill.SetTextColor(Color.ParseColor("#757575"));
                bottomResizePill.SetOnTouchListener(new VideoResizeTouchListener(this, resizeWidth: false, resizeHeight: true, minWidth, minHeight, screenW, screenH));
                footerRow.AddView(bottomResizePill, new LinearLayout.LayoutParams(0, (int)(22 * density), 1f));

                var cornerGrip = new TextView(this)
                {
                    Text = "◢",
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                cornerGrip.SetTextColor(Color.ParseColor("#38BDF8"));
                cornerGrip.SetPadding((int)(8 * density), 0, (int)(4 * density), 0);
                cornerGrip.SetOnTouchListener(new VideoResizeTouchListener(this, resizeWidth: true, resizeHeight: true, minWidth, minHeight, screenW, screenH));
                footerRow.AddView(cornerGrip, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, (int)(22 * density)));

                card.AddView(footerRow, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                _videoLayoutParams = new WindowManagerLayoutParams(
                    winWidth,
                    winHeight,
                    WindowManagerTypes.AccessibilityOverlay,
                    WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal,
                    Format.Translucent)
                {
                    Gravity = GravityFlags.Top | GravityFlags.Start,
                    X = winX,
                    Y = winY,
                };

                _videoOverlayView = card;
                _windowManager.AddView(_videoOverlayView, _videoLayoutParams);
                return true;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not show floating video overlay: " + ex);
                HideVideoOverlay();
                return false;
            }
        }

        internal void HideVideoOverlay()
        {
            ReleaseVideoOverlayPlayer();

            if (_videoOverlayView != null && _windowManager != null)
            {
                try
                {
                    _windowManager.RemoveView(_videoOverlayView);
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Error(LogTag, "Could not hide floating video overlay: " + ex);
                }
            }

            _videoOverlayView = null;
            _videoLayoutParams = null;
            _videoOverlayTexture = null;
            _videoPlayPauseBtn = null;
            _videoOverlayPath = null;
            _videoOverlayPlaylist = null;
            _videoOverlayIndex = 0;
            _videoOverlayPlaying = false;
        }

        private void ReleaseVideoOverlayPlayer()
        {
            try
            {
                if (_videoOverlayPlayer != null)
                {
                    try { _videoOverlayPlayer.Stop(); } catch (Exception) { }
                    try { _videoOverlayPlayer.Reset(); } catch (Exception) { }
                    _videoOverlayPlayer.Release();
                }
            }
            catch (Exception)
            {
            }

            _videoOverlayPlayer = null;
            _videoOverlayPlaying = false;
        }

        private void StartVideoOverlayPlayback(string path)
        {
            if (_videoOverlayTexture == null || string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                return;

            SurfaceTexture surface = _videoOverlayTexture.SurfaceTexture;
            if (surface == null)
                return;

            try
            {
                ReleaseVideoOverlayPlayer();
                _videoOverlayPath = path;
                _videoOverlayPlayer = new MediaPlayer();
                _videoOverlayPlayer.SetDataSource(path);
                _videoOverlayPlayer.SetSurface(new Surface(surface));
                _videoOverlayPlayer.SetAudioStreamType(global::Android.Media.Stream.Music);
                _videoOverlayPlayer.Looping = false;
                _videoOverlayPlayer.Prepared += (s, e) =>
                {
                    try
                    {
                        FitVideoOverlayTexture();
                        _videoOverlayPlayer.Start();
                        _videoOverlayPlaying = true;
                        UpdateVideoPlayPauseLabel();
                    }
                    catch (Exception ex)
                    {
                        global::Android.Util.Log.Error(LogTag, "Video overlay start failed: " + ex.Message);
                    }
                };
                _videoOverlayPlayer.Completion += (s, e) =>
                {
                    _videoOverlayPlaying = false;
                    UpdateVideoPlayPauseLabel();
                };
                _videoOverlayPlayer.Error += (s, e) =>
                {
                    global::Android.Util.Log.Error(LogTag, "Video overlay MediaPlayer error what=" + e.What + " extra=" + e.Extra);
                    _videoOverlayPlaying = false;
                    UpdateVideoPlayPauseLabel();
                    AnoteToast.Show(this, "Playback failed", FeedbackSeverity.Error);
                };
                _videoOverlayPlayer.PrepareAsync();
                UpdateVideoOverlayTitle();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Video overlay prepare failed: " + ex);
                AnoteToast.Show(this, "Playback failed: " + ex.Message, FeedbackSeverity.Error);
            }
        }

        private void FitVideoOverlayTexture()
        {
            try
            {
                if (_videoOverlayTexture == null || _videoOverlayPlayer == null)
                    return;
                int vw = _videoOverlayPlayer.VideoWidth;
                int vh = _videoOverlayPlayer.VideoHeight;
                if (vw <= 0 || vh <= 0)
                    return;

                int tw = _videoOverlayTexture.Width;
                int th = _videoOverlayTexture.Height;
                if (tw <= 0 || th <= 0)
                    return;

                float scale = Math.Min((float)tw / vw, (float)th / vh);
                float scaledW = vw * scale;
                float scaledH = vh * scale;
                float dx = (tw - scaledW) / 2f;
                float dy = (th - scaledH) / 2f;

                var matrix = new Matrix();
                matrix.SetScale(scaledW / tw, scaledH / th);
                matrix.PostTranslate(dx, dy);
                _videoOverlayTexture.SetTransform(matrix);
            }
            catch (Exception)
            {
            }
        }

        private void ToggleVideoOverlayPlayPause()
        {
            try
            {
                if (_videoOverlayPlayer == null)
                    return;
                if (_videoOverlayPlayer.IsPlaying)
                {
                    _videoOverlayPlayer.Pause();
                    _videoOverlayPlaying = false;
                }
                else
                {
                    _videoOverlayPlayer.Start();
                    _videoOverlayPlaying = true;
                }

                UpdateVideoPlayPauseLabel();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Video overlay toggle failed: " + ex.Message);
            }
        }

        private void UpdateVideoPlayPauseLabel()
        {
            if (_videoPlayPauseBtn == null)
                return;
            _videoPlayPauseBtn.Text = _videoOverlayPlaying ? "⏸" : "▶";
        }

        private void UpdateVideoOverlayTitle()
        {
            try
            {
                if (_videoOverlayView is not ViewGroup root || string.IsNullOrEmpty(_videoOverlayPath))
                    return;
                var titleView = root.FindViewWithTag("video_title") as TextView;
                if (titleView != null)
                    titleView.Text = "⠿ " + System.IO.Path.GetFileName(_videoOverlayPath);
            }
            catch (Exception)
            {
            }
        }

        private void PlayVideoOverlayRelative(int delta)
        {
            if (_videoOverlayPlaylist == null || _videoOverlayPlaylist.Count == 0)
                return;
            int next = _videoOverlayIndex + delta;
            if (next < 0 || next >= _videoOverlayPlaylist.Count)
            {
                AnoteToast.Show(this, delta < 0 ? "No previous video" : "No next video", FeedbackSeverity.Info);
                return;
            }

            _videoOverlayIndex = next;
            string path = _videoOverlayPlaylist[next];
            if (!System.IO.File.Exists(path))
            {
                AnoteToast.Show(this, "File missing", FeedbackSeverity.Warning);
                return;
            }

            StartVideoOverlayPlayback(path);
        }

        private static List<string> BuildVideoPlaylist(string currentPath)
        {
            var list = new List<string>();
            try
            {
                string dir = System.IO.Path.GetDirectoryName(currentPath);
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
                {
                    list.Add(currentPath);
                    return list;
                }

                string[] exts = { ".mp4", ".webm", ".mkv", ".3gp", ".mov", ".m4v" };
                foreach (string file in System.IO.Directory.EnumerateFiles(dir)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    string ext = System.IO.Path.GetExtension(file);
                    if (exts.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
                        list.Add(file);
                }

                if (!list.Contains(currentPath))
                    list.Add(currentPath);
            }
            catch (Exception)
            {
                list.Clear();
                list.Add(currentPath);
            }

            return list;
        }

        private sealed class VideoOverlaySurfaceListener : Java.Lang.Object, TextureView.ISurfaceTextureListener
        {
            private readonly FloatingButtonAccessibilityService _service;

            public VideoOverlaySurfaceListener(FloatingButtonAccessibilityService service)
            {
                _service = service;
            }

            public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
            {
                _service.StartVideoOverlayPlayback(_service._videoOverlayPath);
            }

            public bool OnSurfaceTextureDestroyed(SurfaceTexture surface)
            {
                _service.ReleaseVideoOverlayPlayer();
                return true;
            }

            public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height)
            {
                _service.FitVideoOverlayTexture();
            }

            public void OnSurfaceTextureUpdated(SurfaceTexture surface)
            {
            }
        }

        private void SaveVideoBounds()
        {
            if (_videoLayoutParams == null)
                return;
            try
            {
                var preferences = GetSharedPreferences(PreferencesName, FileCreationMode.Private);
                preferences.Edit()
                    .PutInt(PreferenceKeyVideoX, _videoLayoutParams.X)
                    .PutInt(PreferenceKeyVideoY, _videoLayoutParams.Y)
                    .PutInt(PreferenceKeyVideoWidth, _videoLayoutParams.Width)
                    .PutInt(PreferenceKeyVideoHeight, _videoLayoutParams.Height)
                    .Apply();
            }
            catch (Exception)
            {
            }
        }

        private void OpenVideoOverlayEditor()
        {
            try
            {
                string path = _videoOverlayPath;
                if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                    return;

                Intent intent = SilentNotes.VideoEditorActivity.CreateIntent(this, path, floating: true);
                intent.AddFlags(ActivityFlags.NewTask);
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not open video editor from overlay: " + ex);
            }
        }

        private class VideoDragTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private float _startRawX;
            private float _startRawY;
            private int _startX;
            private int _startY;

            public VideoDragTouchListener(FloatingButtonAccessibilityService service)
            {
                _service = service;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._videoOverlayView == null || _service._videoLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startX = _service._videoLayoutParams.X;
                        _startY = _service._videoLayoutParams.Y;
                        return true;

                    case MotionEventActions.Move:
                        int dx = (int)(e.RawX - _startRawX);
                        int dy = (int)(e.RawY - _startRawY);
                        _service._videoLayoutParams.X = Math.Max(0, _startX + dx);
                        _service._videoLayoutParams.Y = Math.Max(0, _startY + dy);
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._videoOverlayView, _service._videoLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveVideoBounds();
                        return true;
                }
                return false;
            }
        }

        private class VideoResizeTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private readonly bool _resizeWidth;
            private readonly bool _resizeHeight;
            private readonly int _minWidth;
            private readonly int _minHeight;
            private readonly int _maxWidth;
            private readonly int _maxHeight;
            private float _startRawX;
            private float _startRawY;
            private int _startWidth;
            private int _startHeight;

            public VideoResizeTouchListener(
                FloatingButtonAccessibilityService service,
                bool resizeWidth,
                bool resizeHeight,
                int minWidth,
                int minHeight,
                int maxWidth,
                int maxHeight)
            {
                _service = service;
                _resizeWidth = resizeWidth;
                _resizeHeight = resizeHeight;
                _minWidth = minWidth;
                _minHeight = minHeight;
                _maxWidth = maxWidth;
                _maxHeight = maxHeight;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._videoOverlayView == null || _service._videoLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startWidth = _service._videoLayoutParams.Width;
                        _startHeight = _service._videoLayoutParams.Height;
                        return true;

                    case MotionEventActions.Move:
                        int dw = (int)(e.RawX - _startRawX);
                        int dh = (int)(e.RawY - _startRawY);
                        if (_resizeWidth)
                            _service._videoLayoutParams.Width = Math.Clamp(_startWidth + dw, _minWidth, _maxWidth);
                        if (_resizeHeight)
                            _service._videoLayoutParams.Height = Math.Clamp(_startHeight + dh, _minHeight, _maxHeight);
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._videoOverlayView, _service._videoLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveVideoBounds();
                        return true;
                }
                return false;
            }
        }

        private class ImageDragTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private float _startRawX;
            private float _startRawY;
            private int _startX;
            private int _startY;

            public ImageDragTouchListener(FloatingButtonAccessibilityService service)
            {
                _service = service;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._imageOverlayView == null || _service._imageLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startX = _service._imageLayoutParams.X;
                        _startY = _service._imageLayoutParams.Y;
                        return true;

                    case MotionEventActions.Move:
                        int dx = (int)(e.RawX - _startRawX);
                        int dy = (int)(e.RawY - _startRawY);
                        _service._imageLayoutParams.X = Math.Max(0, _startX + dx);
                        _service._imageLayoutParams.Y = Math.Max(0, _startY + dy);
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._imageOverlayView, _service._imageLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveImageBounds();
                        return true;
                }
                return false;
            }
        }

        private class ImageResizeTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private readonly bool _resizeWidth;
            private readonly bool _resizeHeight;
            private readonly int _minWidth;
            private readonly int _minHeight;
            private readonly int _maxWidth;
            private readonly int _maxHeight;
            private float _startRawX;
            private float _startRawY;
            private int _startWidth;
            private int _startHeight;

            public ImageResizeTouchListener(
                FloatingButtonAccessibilityService service,
                bool resizeWidth,
                bool resizeHeight,
                int minWidth,
                int minHeight,
                int maxWidth,
                int maxHeight)
            {
                _service = service;
                _resizeWidth = resizeWidth;
                _resizeHeight = resizeHeight;
                _minWidth = minWidth;
                _minHeight = minHeight;
                _maxWidth = maxWidth;
                _maxHeight = maxHeight;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._imageOverlayView == null || _service._imageLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startWidth = _service._imageLayoutParams.Width;
                        _startHeight = _service._imageLayoutParams.Height;
                        return true;

                    case MotionEventActions.Move:
                        if (_resizeWidth)
                        {
                            int dw = (int)(e.RawX - _startRawX);
                            _service._imageLayoutParams.Width = Math.Clamp(_startWidth + dw, _minWidth, _maxWidth);
                        }
                        if (_resizeHeight)
                        {
                            int dh = (int)(e.RawY - _startRawY);
                            _service._imageLayoutParams.Height = Math.Clamp(_startHeight + dh, _minHeight, _maxHeight);
                        }
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._imageOverlayView, _service._imageLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveImageBounds();
                        return true;
                }
                return false;
            }
        }


        private class MiniPadDragTouchListener : Java.Lang.Object, global::Android.Views.View.IOnTouchListener
        {
            private readonly FloatingButtonAccessibilityService _service;
            private float _startRawX;
            private float _startRawY;
            private int _startX;
            private int _startY;

            public MiniPadDragTouchListener(FloatingButtonAccessibilityService service)
            {
                _service = service;
            }

            public bool OnTouch(global::Android.Views.View view, MotionEvent e)
            {
                if (_service._miniPadOverlayView == null || _service._miniPadLayoutParams == null || _service._windowManager == null)
                    return false;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _startRawX = e.RawX;
                        _startRawY = e.RawY;
                        _startX = _service._miniPadLayoutParams.X;
                        _startY = _service._miniPadLayoutParams.Y;
                        return true;

                    case MotionEventActions.Move:
                        int dx = (int)(e.RawX - _startRawX);
                        int dy = (int)(e.RawY - _startRawY);
                        _service._miniPadLayoutParams.X = Math.Max(0, _startX + dx);
                        _service._miniPadLayoutParams.Y = Math.Max(0, _startY + dy);
                        try
                        {
                            _service._windowManager.UpdateViewLayout(_service._miniPadOverlayView, _service._miniPadLayoutParams);
                        }
                        catch (Exception)
                        {
                        }
                        return true;

                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _service.SaveMiniPadBounds();
                        return true;
                }
                return false;
            }
        }

    }
}
