// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.ExifInterface.Media;
using AButton = Android.Widget.Button;
using APaint = Android.Graphics.Paint;
using APath = Android.Graphics.Path;
using APointF = Android.Graphics.PointF;
using ARectF = Android.Graphics.RectF;
using AHorizontalScrollView = Android.Widget.HorizontalScrollView;
using AScrollView = Android.Widget.ScrollView;
using AView = Android.Views.View;
using Color = Android.Graphics.Color;
using IOPath = System.IO.Path;
using MediaOrientation = Android.Media.Orientation;
using SilentNotes.Workers;
using SysUri = System.Uri;
using ViewOrientation = Android.Widget.Orientation;

namespace SilentNotes
{
    /// <summary>
    /// Internal image editor with free crop, drawing tools, undo/redo, convert, and EXIF clear.
    /// </summary>
    [Activity(
        Label = "aNote Image Editor",
        Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
        Exported = false,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
    public partial class ImageEditorActivity : Activity
    {
        public const string ExtraPath = "silentnotes.imageeditor.path";
        public const string ExtraUri = "silentnotes.imageeditor.uri";
        public const string ExtraFloating = "silentnotes.imageeditor.floating";

        private const int MaxHistory = 20;
        private static readonly string AbroFontsDir = IOPath.Combine(AnotePaths.Abro, "fonts");

        private static readonly Color[] Palette =
        {
            Color.White, Color.Black, Color.Red, Color.Yellow, Color.Green,
            Color.Cyan, Color.Blue, Color.Magenta, Color.Orange, Color.Gray,
        };

        private enum ToolMode
        {
            None,
            Crop,
            Brush,
            Blur,
            Text,
            Emoji,
            Arrow,
        }

        private TextView _headerInfo;
        private TextView _status;
        private EditorCanvasView _canvas;
        private AButton _undoBtn;
        private AButton _redoBtn;
        private AButton _applyBtn;
        private AButton _cancelToolBtn;
        private AButton _cropBtn;
        private AButton _blurBtn;
        private readonly Color _toolIdleBg = Color.Rgb(60, 60, 60);
        private readonly Color _toolActiveBg = Color.Rgb(180, 140, 20); // dark yellow

        private string _path;
        private Bitmap _bitmap;
        private readonly Stack<Bitmap> _undo = new Stack<Bitmap>();
        private readonly Stack<Bitmap> _redo = new Stack<Bitmap>();

        private ToolMode _mode = ToolMode.None;
        private int _brushSize = 6;
        private int _brushColorIndex;
        private int _arrowSizeStep = 5;
        private int _arrowColorIndex;
        private int _emojiSizeStep = 5;
        private int _textSizeStep = 5;
        private string _pendingText = string.Empty;
        private Typeface _pendingTypeface = Typeface.Default;
        private string _pendingFontLabel = "Default";
        private string _pendingEmoji = "😀";
        private string _outputFormat = ".jpg";
        private int _outputQuality = 92;
        private bool _clearAllExif;
        private string _exifDateTime = string.Empty;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            if (Intent?.GetBooleanExtra(ExtraFloating, false) == true)
                ConfigureFloatingWindow();

            _path = Intent?.GetStringExtra(ExtraPath);
            if (string.IsNullOrWhiteSpace(_path))
            {
                string uriText = Intent?.GetStringExtra(ExtraUri);
                if (!string.IsNullOrWhiteSpace(uriText) && uriText.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    && SysUri.TryCreate(uriText, UriKind.Absolute, out SysUri fileUri))
                {
                    _path = fileUri.LocalPath;
                }
            }

            if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path))
            {
                Toast.MakeText(this, "Image not found", ToastLength.Short).Show();
                Finish();
                return;
            }

            try
            {
                _bitmap = BitmapFactory.DecodeFile(_path)?.Copy(Bitmap.Config.Argb8888, true);
                _outputFormat = NormalizeExt(IOPath.GetExtension(_path));
                LoadExifDate();
            }
            catch
            {
                _bitmap = null;
            }

            if (_bitmap == null)
            {
                Toast.MakeText(this, "Could not open image", ToastLength.Short).Show();
                Finish();
                return;
            }

            BuildUi();
            RefreshHeader();
            RefreshStatus();
            UpdateHistoryButtons();
        }

        private void ConfigureFloatingWindow()
        {
            if (Window == null)
                return;

            SetFinishOnTouchOutside(true);
            Window.SetBackgroundDrawable(new ColorDrawable(Color.Transparent));
            Window.AddFlags(WindowManagerFlags.DimBehind);

            WindowManagerLayoutParams lp = Window.Attributes;
            if (lp != null)
            {
                DisplayMetrics metrics = Resources.DisplayMetrics;
                lp.DimAmount = 0.55f;
                lp.Width = (int)(metrics.WidthPixels * 0.96f);
                lp.Height = (int)(metrics.HeightPixels * 0.82f);
                lp.Gravity = GravityFlags.Center;
                Window.Attributes = lp;
            }
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            RecycleStack(_undo);
            RecycleStack(_redo);
            try { _bitmap?.Recycle(); } catch { }
            _bitmap = null;
        }

        private void BuildUi()
        {
            int navPad = (int)(56 * Resources.DisplayMetrics.Density + 0.5f);
            var root = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            root.SetBackgroundColor(Color.Black);
            root.SetPadding(12, 16, 12, navPad);

            var header = new LinearLayout(this) { Orientation = ViewOrientation.Horizontal };
            _headerInfo = new TextView(this)
            {
                TextSize = 12,
                Ellipsize = TextUtils.TruncateAt.Middle,
            };
            _headerInfo.SetTextColor(Color.White);
            _headerInfo.SetMaxLines(3);
            _headerInfo.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
            var close = new AButton(this) { Text = "✕" };
            close.Click += (_, __) => Finish();
            header.AddView(_headerInfo);
            header.AddView(close);
            root.AddView(header);

            _canvas = new EditorCanvasView(this);
            _canvas.SetBitmap(_bitmap);
            _canvas.SelectionFinished += OnSelectionFinished;
            _canvas.StrokeFinished += OnBrushStrokeFinished;
            _canvas.LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, 0, 1f);
            root.AddView(_canvas);

            _status = new TextView(this) { TextSize = 12 };
            _status.SetTextColor(Color.LightGray);
            root.AddView(_status);

            // Keep tool/save rows scrollable and above the system navigation bar.
            var tools = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            var historyRow = CreateButtonRow(
                ("Undo", () => Undo()),
                ("Redo", () => Redo()),
                ("Apply", () => ApplyPendingTool()),
                ("Cancel", () => CancelTool()));
            _undoBtn = (AButton)historyRow.GetChildAt(0);
            _redoBtn = (AButton)historyRow.GetChildAt(1);
            _applyBtn = (AButton)historyRow.GetChildAt(2);
            _cancelToolBtn = (AButton)historyRow.GetChildAt(3);
            tools.AddView(historyRow);

            var cropRow = CreateButtonRow(
                ("Rotate 90°", () => Rotate90()),
                ("Crop", () => ToggleCrop()),
                ("Size −10%", () => ShrinkContent10()),
                ("Size +10%", () => ExpandCanvas10()));
            _cropBtn = (AButton)cropRow.GetChildAt(1);
            tools.AddView(WrapScroll(cropRow));

            var drawRow = CreateButtonRow(
                ("Brush", () => ShowBrushOptions()),
                ("Blur", () => ToggleBlur()),
                ("Text", () => ShowTextOptions()),
                ("Emoji", () => ShowEmojiOptions()),
                ("Arrow", () => ShowArrowOptions()));
            _blurBtn = (AButton)drawRow.GetChildAt(1);
            tools.AddView(WrapScroll(drawRow));

            tools.AddView(WrapScroll(CreateButtonRow(
                ("Clear EXIF", () => ClearExifNow()),
                ("Convert", () => ShowConvertDialog()),
                ("Save", () => Save(overwrite: true)),
                ("Save as", () => PromptSaveAs()))));

            var toolsScroll = new AScrollView(this);
            toolsScroll.LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            toolsScroll.AddView(tools);
            root.AddView(toolsScroll);

            SetContentView(root);
            SetApplyCancelEnabled(false);
            UpdateToolButtonStyles();
        }

        private AHorizontalScrollView WrapScroll(AView child)
        {
            var scroll = new AHorizontalScrollView(this);
            scroll.AddView(child);
            return scroll;
        }

        private LinearLayout CreateButtonRow(params (string Label, Action Action)[] items)
        {
            var row = new LinearLayout(this) { Orientation = ViewOrientation.Horizontal };
            foreach ((string label, Action action) in items)
            {
                var btn = new AButton(this) { Text = label };
                btn.SetAllCaps(false);
                btn.LayoutParameters = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
                Action captured = action;
                btn.Click += (_, __) => captured();
                row.AddView(btn);
            }
            return row;
        }

        private void EnterMode(ToolMode mode)
        {
            _mode = mode;
            _canvas.Mode = mode;
            _canvas.ClearOverlay();
            bool needsApply = mode == ToolMode.Crop || mode == ToolMode.Blur
                || mode == ToolMode.Text || mode == ToolMode.Emoji || mode == ToolMode.Arrow;
            SetApplyCancelEnabled(needsApply);
            UpdateToolButtonStyles();
            RefreshStatus();
        }

        private void CancelTool()
        {
            _mode = ToolMode.None;
            _canvas.Mode = ToolMode.None;
            _canvas.ClearOverlay();
            SetApplyCancelEnabled(false);
            UpdateToolButtonStyles();
            RefreshStatus();
        }

        private void SetApplyCancelEnabled(bool enabled)
        {
            if (_applyBtn != null)
                _applyBtn.Enabled = enabled;
            if (_cancelToolBtn != null)
                _cancelToolBtn.Enabled = enabled;
        }

        private void UpdateToolButtonStyles()
        {
            if (_cropBtn != null)
            {
                _cropBtn.SetBackgroundColor(_mode == ToolMode.Crop ? _toolActiveBg : _toolIdleBg);
                _cropBtn.SetTextColor(Color.White);
            }
            if (_blurBtn != null)
            {
                _blurBtn.SetBackgroundColor(_mode == ToolMode.Blur ? _toolActiveBg : _toolIdleBg);
                _blurBtn.SetTextColor(Color.White);
            }
        }

        private void ToggleCrop()
        {
            if (_mode == ToolMode.Crop)
            {
                ApplyCrop();
                return;
            }

            EnterMode(ToolMode.Crop);
            _canvas.BeginInsetSelection(0.10f);
            Toast.MakeText(this, "Drag edges to adjust, tap Crop again to apply", ToastLength.Short).Show();
        }

        private void ToggleBlur()
        {
            if (_mode == ToolMode.Blur)
            {
                ApplyBlur();
                return;
            }

            EnterMode(ToolMode.Blur);
            _canvas.BeginInsetSelection(0.15f);
            Toast.MakeText(this, "Drag edges to adjust, tap Blur again to apply", ToastLength.Short).Show();
        }

        private void OnSelectionFinished()
        {
            RefreshStatus();
        }

        private void OnBrushStrokeFinished(IList<APointF> points, float strokeWidth, Color color)
        {
            if (_bitmap == null || points == null || points.Count < 2)
                return;

            PushHistory();
            using (var canvas = new Canvas(_bitmap))
            using (var paint = new APaint { AntiAlias = true, StrokeWidth = strokeWidth, Color = color })
            {
                paint.SetStyle(APaint.Style.Stroke);
                paint.StrokeCap = APaint.Cap.Round;
                paint.StrokeJoin = APaint.Join.Round;
                var path = new APath();
                path.MoveTo(points[0].X, points[0].Y);
                for (int i = 1; i < points.Count; i++)
                    path.LineTo(points[i].X, points[i].Y);
                canvas.DrawPath(path, paint);
            }
            _canvas.SetBitmap(_bitmap);
            _canvas.ClearOverlay();
            RefreshHeader();
            RefreshStatus();
            UpdateHistoryButtons();
        }

        private void ApplyPendingTool()
        {
            if (_bitmap == null)
                return;

            switch (_mode)
            {
                case ToolMode.Crop:
                    ApplyCrop();
                    break;
                case ToolMode.Blur:
                    ApplyBlur();
                    break;
                case ToolMode.Text:
                    ApplyTextOverlay();
                    break;
                case ToolMode.Emoji:
                    ApplyEmojiOverlay();
                    break;
                case ToolMode.Arrow:
                    ApplyArrowOverlay();
                    break;
            }
        }

        private void ApplyCrop()
        {
            ARectF rect = _canvas.GetImageSelectionRect();
            if (rect == null)
            {
                Toast.MakeText(this, "Drag a crop area first", ToastLength.Short).Show();
                return;
            }

            ARectF r = rect;
            int x = Math.Max(0, (int)Math.Floor(r.Left));
            int y = Math.Max(0, (int)Math.Floor(r.Top));
            int w = Math.Max(1, (int)Math.Ceiling(r.Width()));
            int h = Math.Max(1, (int)Math.Ceiling(r.Height()));
            if (x + w > _bitmap.Width)
                w = _bitmap.Width - x;
            if (y + h > _bitmap.Height)
                h = _bitmap.Height - y;
            if (w < 1 || h < 1)
                return;

            PushHistory();
            Bitmap cropped = Bitmap.CreateBitmap(_bitmap, x, y, w, h);
            ReplaceBitmap(cropped);
            CancelTool();
        }

        private void ApplyBlur()
        {
            ARectF rect = _canvas.GetImageSelectionRect();
            if (rect == null)
            {
                Toast.MakeText(this, "Drag a blur area first", ToastLength.Short).Show();
                return;
            }

            ARectF r = rect;
            int x = Math.Max(0, (int)Math.Floor(r.Left));
            int y = Math.Max(0, (int)Math.Floor(r.Top));
            int w = Math.Max(1, (int)Math.Ceiling(r.Width()));
            int h = Math.Max(1, (int)Math.Ceiling(r.Height()));
            if (x + w > _bitmap.Width)
                w = _bitmap.Width - x;
            if (y + h > _bitmap.Height)
                h = _bitmap.Height - y;
            if (w < 2 || h < 2)
                return;

            PushHistory();
            using Bitmap region = Bitmap.CreateBitmap(_bitmap, x, y, w, h);
            using Bitmap pass1 = BoxBlur(region, radius: 14);
            using Bitmap blurred = BoxBlur(pass1, radius: 14);
            using (var canvas = new Canvas(_bitmap))
            {
                canvas.DrawBitmap(blurred, x, y, null);
            }
            _canvas.SetBitmap(_bitmap);
            CancelTool();
            RefreshHeader();
            UpdateHistoryButtons();
        }

        private float CurrentTextSizePx()
        {
            // 10 steps from ~3% to ~18% of image width.
            float t = Math.Clamp(_textSizeStep, 1, 10) / 10f;
            return Math.Max(16f, _bitmap.Width * (0.03f + t * 0.15f));
        }

        private float CurrentEmojiSizePx()
        {
            float t = Math.Clamp(_emojiSizeStep, 1, 10) / 10f;
            return Math.Max(24f, _bitmap.Width * (0.04f + t * 0.18f));
        }

        private void ApplyTextOverlay()
        {
            APointF pos = _canvas.GetPlacementPoint();
            if (pos == null || string.IsNullOrWhiteSpace(_pendingText))
            {
                Toast.MakeText(this, "Place text on the image first", ToastLength.Short).Show();
                return;
            }

            PushHistory();
            using (var canvas = new Canvas(_bitmap))
            using (var paint = new APaint { AntiAlias = true, Color = Palette[_brushColorIndex], TextSize = CurrentTextSizePx() })
            {
                paint.SetTypeface(_pendingTypeface ?? Typeface.Default);
                canvas.DrawText(_pendingText, pos.X, pos.Y, paint);
            }
            _canvas.SetBitmap(_bitmap);
            CancelTool();
            RefreshHeader();
            UpdateHistoryButtons();
        }

        private void ApplyEmojiOverlay()
        {
            APointF pos = _canvas.GetPlacementPoint();
            if (pos == null || string.IsNullOrEmpty(_pendingEmoji))
            {
                Toast.MakeText(this, "Place emoji on the image first", ToastLength.Short).Show();
                return;
            }

            PushHistory();
            using (var canvas = new Canvas(_bitmap))
            using (var paint = new APaint { AntiAlias = true, TextSize = CurrentEmojiSizePx(), Color = Color.White })
            {
                canvas.DrawText(_pendingEmoji, pos.X, pos.Y, paint);
            }
            _canvas.SetBitmap(_bitmap);
            CancelTool();
            RefreshHeader();
            UpdateHistoryButtons();
        }

        private void ApplyArrowOverlay()
        {
            if (!_canvas.TryGetArrowPoints(out APointF arrowStart, out APointF arrowEnd))
            {
                Toast.MakeText(this, "Drag to draw an arrow first", ToastLength.Short).Show();
                return;
            }

            float stroke = 2f + (_arrowSizeStep * 2f);
            PushHistory();
            using (var canvas = new Canvas(_bitmap))
            using (var paint = new APaint { AntiAlias = true, StrokeWidth = stroke, Color = Palette[_arrowColorIndex] })
            {
                paint.SetStyle(APaint.Style.Stroke);
                paint.StrokeCap = APaint.Cap.Round;
                DrawArrow(canvas, paint, arrowStart, arrowEnd, stroke);
            }
            _canvas.SetBitmap(_bitmap);
            CancelTool();
            RefreshHeader();
            UpdateHistoryButtons();
        }

        private static void DrawArrow(Canvas canvas, APaint paint, APointF start, APointF end, float stroke)
        {
            canvas.DrawLine(start.X, start.Y, end.X, end.Y, paint);
            double angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
            float head = Math.Max(12f, stroke * 3.5f);
            float x1 = end.X - (float)(head * Math.Cos(angle - Math.PI / 6));
            float y1 = end.Y - (float)(head * Math.Sin(angle - Math.PI / 6));
            float x2 = end.X - (float)(head * Math.Cos(angle + Math.PI / 6));
            float y2 = end.Y - (float)(head * Math.Sin(angle + Math.PI / 6));
            canvas.DrawLine(end.X, end.Y, x1, y1, paint);
            canvas.DrawLine(end.X, end.Y, x2, y2, paint);
        }

        private void Rotate90()
        {
            if (_bitmap == null)
                return;
            PushHistory();
            var matrix = new Matrix();
            matrix.PostRotate(90);
            Bitmap rotated = Bitmap.CreateBitmap(_bitmap, 0, 0, _bitmap.Width, _bitmap.Height, matrix, true);
            ReplaceBitmap(rotated);
            CancelTool();
        }

        private void ShrinkContent10()
        {
            if (_bitmap == null)
                return;
            int w = Math.Max(1, (int)(_bitmap.Width * 0.9f));
            int h = Math.Max(1, (int)(_bitmap.Height * 0.9f));
            PushHistory();
            Bitmap scaled = Bitmap.CreateScaledBitmap(_bitmap, w, h, true);
            ReplaceBitmap(scaled);
            CancelTool();
        }

        private void ExpandCanvas10()
        {
            if (_bitmap == null)
                return;

            int newW = Math.Max(_bitmap.Width + 2, (int)Math.Round(_bitmap.Width * 1.1));
            int newH = Math.Max(_bitmap.Height + 2, (int)Math.Round(_bitmap.Height * 1.1));
            int offsetX = (newW - _bitmap.Width) / 2;
            int offsetY = (newH - _bitmap.Height) / 2;

            PushHistory();
            Bitmap expanded = Bitmap.CreateBitmap(newW, newH, Bitmap.Config.Argb8888);
            expanded.EraseColor(Color.Black);
            using (var canvas = new Canvas(expanded))
            {
                canvas.DrawBitmap(_bitmap, offsetX, offsetY, null);
            }
            ReplaceBitmap(expanded);
            CancelTool();
        }
    }
}
