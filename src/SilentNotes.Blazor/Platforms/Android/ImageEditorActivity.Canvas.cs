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
    public partial class ImageEditorActivity
    {

        /// <summary>
        /// Canvas that maps touch to image coordinates and supports crop/brush/blur/text/emoji/arrow overlays.
        /// </summary>
        private sealed class EditorCanvasView : AView
        {
            private enum DragHandle
            {
                None,
                Move,
                Left,
                Right,
                Top,
                Bottom,
                TopLeft,
                TopRight,
                BottomLeft,
                BottomRight,
            }

            private Bitmap _bitmap;
            private readonly APaint _bitmapPaint = new APaint { FilterBitmap = true, AntiAlias = true };
            private readonly APaint _overlayPaint = new APaint { AntiAlias = true };
            private readonly APaint _dimPaint = new APaint { AntiAlias = true };
            private readonly APaint _handlePaint = new APaint { AntiAlias = true };
            private readonly APaint _previewPaint = new APaint { AntiAlias = true };

            private ARectF _dst = new ARectF();
            private float _scale = 1f;
            private float _offsetX;
            private float _offsetY;

            private bool _dragging;
            private DragHandle _dragHandle = DragHandle.None;
            private float _grabX;
            private float _grabY;
            private ARectF _selection = new ARectF();
            private bool _hasSelection;

            private readonly List<APointF> _stroke = new List<APointF>();
            private APointF _placement;
            private APointF _arrowStart;
            private APointF _arrowEnd;
            private int _arrowDragTarget;

            private string _previewText;
            private float _previewTextSize = 48f;
            private Color _previewColor = Color.White;
            private Typeface _previewTypeface = Typeface.Default;

            public ToolMode Mode { get; set; } = ToolMode.None;
            public float BrushSize { get; set; } = 6f;
            public Color BrushColor { get; set; } = Color.Red;
            public float ArrowStroke { get; set; } = 8f;
            public Color ArrowColor { get; set; } = Color.Yellow;

            public event Action SelectionFinished;
            public event Action<IList<APointF>, float, Color> StrokeFinished;

            public EditorCanvasView(Context context)
                : base(context)
            {
                SetBackgroundColor(Color.Rgb(20, 20, 20));
                _overlayPaint.SetStyle(APaint.Style.Stroke);
                _overlayPaint.StrokeWidth = 3f;
                _overlayPaint.Color = Color.Argb(220, 36, 129, 204);
                _dimPaint.SetStyle(APaint.Style.Fill);
                _dimPaint.Color = Color.Argb(140, 0, 0, 0);
                _handlePaint.SetStyle(APaint.Style.Fill);
                _handlePaint.Color = Color.White;
                _previewPaint.SetStyle(APaint.Style.Fill);
            }

            public void SetBitmap(Bitmap bitmap)
            {
                _bitmap = bitmap;
                ComputeTransform();
                Invalidate();
            }

            public void ClearOverlay()
            {
                _hasSelection = false;
                _selection.SetEmpty();
                _stroke.Clear();
                _placement = null;
                _arrowStart = null;
                _arrowEnd = null;
                _previewText = null;
                _dragging = false;
                _dragHandle = DragHandle.None;
                Invalidate();
            }

            public void BeginInsetSelection(float insetFraction)
            {
                if (_bitmap == null)
                    return;
                insetFraction = Math.Clamp(insetFraction, 0.02f, 0.40f);
                float x = _bitmap.Width * insetFraction;
                float y = _bitmap.Height * insetFraction;
                _selection.Set(x, y, _bitmap.Width - x, _bitmap.Height - y);
                _hasSelection = true;
                Invalidate();
            }

            public void BeginCenteredPlacement(string text, float textSizePx, Color color, Typeface typeface)
            {
                if (_bitmap == null)
                    return;
                _previewText = text ?? string.Empty;
                _previewTextSize = Math.Max(12f, textSizePx);
                _previewColor = color;
                _previewTypeface = typeface ?? Typeface.Default;
                _placement = new APointF(_bitmap.Width * 0.5f, _bitmap.Height * 0.5f);
                Invalidate();
            }

            public ARectF GetImageSelectionRect()
            {
                if (!_hasSelection || _bitmap == null)
                    return null;
                float left = Math.Min(_selection.Left, _selection.Right);
                float top = Math.Min(_selection.Top, _selection.Bottom);
                float right = Math.Max(_selection.Left, _selection.Right);
                float bottom = Math.Max(_selection.Top, _selection.Bottom);
                if (right - left < 2 || bottom - top < 2)
                    return null;
                return new ARectF(
                    Math.Clamp(left, 0, _bitmap.Width),
                    Math.Clamp(top, 0, _bitmap.Height),
                    Math.Clamp(right, 0, _bitmap.Width),
                    Math.Clamp(bottom, 0, _bitmap.Height));
            }

            public APointF GetPlacementPoint() => _placement;

            public bool TryGetArrowPoints(out APointF start, out APointF end)
            {
                start = _arrowStart;
                end = _arrowEnd;
                return _arrowStart != null && _arrowEnd != null;
            }

            protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
            {
                base.OnSizeChanged(w, h, oldw, oldh);
                ComputeTransform();
            }

            private void ComputeTransform()
            {
                if (_bitmap == null || Width <= 0 || Height <= 0)
                    return;

                float sx = (float)Width / _bitmap.Width;
                float sy = (float)Height / _bitmap.Height;
                _scale = Math.Min(sx, sy);
                float dw = _bitmap.Width * _scale;
                float dh = _bitmap.Height * _scale;
                _offsetX = (Width - dw) / 2f;
                _offsetY = (Height - dh) / 2f;
                _dst.Set(_offsetX, _offsetY, _offsetX + dw, _offsetY + dh);
            }

            private APointF ScreenToImage(float x, float y)
            {
                if (_bitmap == null || _scale <= 0)
                    return null;
                x = Math.Clamp(x, _dst.Left, _dst.Right);
                y = Math.Clamp(y, _dst.Top, _dst.Bottom);
                return new APointF((x - _offsetX) / _scale, (y - _offsetY) / _scale);
            }

            private APointF ImageToScreen(APointF p) =>
                new APointF(p.X * _scale + _offsetX, p.Y * _scale + _offsetY);

            private ARectF SelectionToScreen()
            {
                float l = Math.Min(_selection.Left, _selection.Right) * _scale + _offsetX;
                float t = Math.Min(_selection.Top, _selection.Bottom) * _scale + _offsetY;
                float r = Math.Max(_selection.Left, _selection.Right) * _scale + _offsetX;
                float b = Math.Max(_selection.Top, _selection.Bottom) * _scale + _offsetY;
                return new ARectF(l, t, r, b);
            }

            public override bool OnTouchEvent(MotionEvent e)
            {
                if (_bitmap == null || Mode == ToolMode.None)
                    return false;

                switch (Mode)
                {
                    case ToolMode.Crop:
                    case ToolMode.Blur:
                        HandleSelectionEditTouch(e);
                        break;
                    case ToolMode.Brush:
                        {
                            APointF img = ScreenToImage(e.GetX(), e.GetY());
                            if (img != null)
                                HandleBrushTouch(e, img);
                            break;
                        }
                    case ToolMode.Text:
                    case ToolMode.Emoji:
                        HandlePlacementTouch(e);
                        break;
                    case ToolMode.Arrow:
                        {
                            APointF img = ScreenToImage(e.GetX(), e.GetY());
                            if (img != null)
                                HandleArrowTouch(e, img);
                            break;
                        }
                }

                return true;
            }

            private void HandleSelectionEditTouch(MotionEvent e)
            {
                float hx = e.GetX();
                float hy = e.GetY();
                const float hit = 36f;

                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        if (!_hasSelection)
                            BeginInsetSelection(0.10f);
                        _dragging = true;
                        _dragHandle = HitTestHandle(hx, hy, hit);
                        _grabX = hx;
                        _grabY = hy;
                        Invalidate();
                        break;
                    case MotionEventActions.Move:
                        if (!_dragging || !_hasSelection)
                            return;
                        float dx = (hx - _grabX) / _scale;
                        float dy = (hy - _grabY) / _scale;
                        ApplyHandleDelta(_dragHandle, dx, dy);
                        _grabX = hx;
                        _grabY = hy;
                        Invalidate();
                        break;
                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _dragging = false;
                        _dragHandle = DragHandle.None;
                        SelectionFinished?.Invoke();
                        Invalidate();
                        break;
                }
            }

            private DragHandle HitTestHandle(float sx, float sy, float hit)
            {
                ARectF r = SelectionToScreen();
                bool nearL = Math.Abs(sx - r.Left) <= hit;
                bool nearR = Math.Abs(sx - r.Right) <= hit;
                bool nearT = Math.Abs(sy - r.Top) <= hit;
                bool nearB = Math.Abs(sy - r.Bottom) <= hit;
                bool inX = sx >= r.Left - hit && sx <= r.Right + hit;
                bool inY = sy >= r.Top - hit && sy <= r.Bottom + hit;

                if (nearL && nearT) return DragHandle.TopLeft;
                if (nearR && nearT) return DragHandle.TopRight;
                if (nearL && nearB) return DragHandle.BottomLeft;
                if (nearR && nearB) return DragHandle.BottomRight;
                if (nearL && inY) return DragHandle.Left;
                if (nearR && inY) return DragHandle.Right;
                if (nearT && inX) return DragHandle.Top;
                if (nearB && inX) return DragHandle.Bottom;
                if (sx >= r.Left && sx <= r.Right && sy >= r.Top && sy <= r.Bottom)
                    return DragHandle.Move;
                return DragHandle.Move;
            }

            private void ApplyHandleDelta(DragHandle handle, float dx, float dy)
            {
                float l = Math.Min(_selection.Left, _selection.Right);
                float t = Math.Min(_selection.Top, _selection.Bottom);
                float r = Math.Max(_selection.Left, _selection.Right);
                float b = Math.Max(_selection.Top, _selection.Bottom);
                const float minSize = 16f;

                switch (handle)
                {
                    case DragHandle.Move:
                        l += dx; r += dx; t += dy; b += dy;
                        break;
                    case DragHandle.Left:
                        l += dx;
                        break;
                    case DragHandle.Right:
                        r += dx;
                        break;
                    case DragHandle.Top:
                        t += dy;
                        break;
                    case DragHandle.Bottom:
                        b += dy;
                        break;
                    case DragHandle.TopLeft:
                        l += dx; t += dy;
                        break;
                    case DragHandle.TopRight:
                        r += dx; t += dy;
                        break;
                    case DragHandle.BottomLeft:
                        l += dx; b += dy;
                        break;
                    case DragHandle.BottomRight:
                        r += dx; b += dy;
                        break;
                }

                if (r - l < minSize)
                {
                    if (handle is DragHandle.Left or DragHandle.TopLeft or DragHandle.BottomLeft)
                        l = r - minSize;
                    else
                        r = l + minSize;
                }
                if (b - t < minSize)
                {
                    if (handle is DragHandle.Top or DragHandle.TopLeft or DragHandle.TopRight)
                        t = b - minSize;
                    else
                        b = t + minSize;
                }

                l = Math.Clamp(l, 0, _bitmap.Width - minSize);
                t = Math.Clamp(t, 0, _bitmap.Height - minSize);
                r = Math.Clamp(r, l + minSize, _bitmap.Width);
                b = Math.Clamp(b, t + minSize, _bitmap.Height);
                _selection.Set(l, t, r, b);
            }

            private void HandleBrushTouch(MotionEvent e, APointF img)
            {
                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _stroke.Clear();
                        _stroke.Add(img);
                        _dragging = true;
                        Invalidate();
                        break;
                    case MotionEventActions.Move:
                        if (!_dragging)
                            return;
                        _stroke.Add(img);
                        Invalidate();
                        break;
                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _dragging = false;
                        if (_stroke.Count >= 2)
                            StrokeFinished?.Invoke(_stroke.ToList(), BrushSize, BrushColor);
                        _stroke.Clear();
                        Invalidate();
                        break;
                }
            }

            private void HandlePlacementTouch(MotionEvent e)
            {
                APointF img = ScreenToImage(e.GetX(), e.GetY());
                if (img == null)
                    return;
                if (e.ActionMasked == MotionEventActions.Down
                    || e.ActionMasked == MotionEventActions.Move)
                {
                    _placement = img;
                    Invalidate();
                }
            }

            private void HandleArrowTouch(MotionEvent e, APointF img)
            {
                const float hit = 48f;
                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _dragging = true;
                        if (_arrowStart != null && _arrowEnd != null)
                        {
                            APointF s = ImageToScreen(_arrowStart);
                            APointF en = ImageToScreen(_arrowEnd);
                            float ds = Dist(e.GetX(), e.GetY(), s.X, s.Y);
                            float de = Dist(e.GetX(), e.GetY(), en.X, en.Y);
                            if (ds <= hit || de <= hit)
                            {
                                _arrowDragTarget = ds <= de ? 1 : 2;
                                break;
                            }
                        }
                        _arrowDragTarget = 3;
                        _arrowStart = img;
                        _arrowEnd = img;
                        Invalidate();
                        break;
                    case MotionEventActions.Move:
                        if (!_dragging)
                            return;
                        if (_arrowDragTarget == 1)
                            _arrowStart = img;
                        else if (_arrowDragTarget == 2)
                            _arrowEnd = img;
                        else
                            _arrowEnd = img;
                        Invalidate();
                        break;
                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _dragging = false;
                        _arrowDragTarget = 0;
                        Invalidate();
                        break;
                }
            }

            private static float Dist(float x1, float y1, float x2, float y2)
            {
                float dx = x1 - x2;
                float dy = y1 - y2;
                return (float)Math.Sqrt(dx * dx + dy * dy);
            }

            protected override void OnDraw(Canvas canvas)
            {
                base.OnDraw(canvas);
                if (_bitmap == null)
                    return;

                ComputeTransform();
                canvas.DrawBitmap(_bitmap, null, _dst, _bitmapPaint);

                if (_hasSelection && (Mode == ToolMode.Crop || Mode == ToolMode.Blur))
                {
                    ARectF sr = SelectionToScreen();
                    // Dim outside selection.
                    canvas.DrawRect(_dst.Left, _dst.Top, _dst.Right, sr.Top, _dimPaint);
                    canvas.DrawRect(_dst.Left, sr.Bottom, _dst.Right, _dst.Bottom, _dimPaint);
                    canvas.DrawRect(_dst.Left, sr.Top, sr.Left, sr.Bottom, _dimPaint);
                    canvas.DrawRect(sr.Right, sr.Top, _dst.Right, sr.Bottom, _dimPaint);

                    _overlayPaint.Color = Mode == ToolMode.Blur
                        ? Color.Argb(230, 200, 120, 40)
                        : Color.Argb(230, 220, 180, 40);
                    _overlayPaint.StrokeWidth = 3f;
                    canvas.DrawRect(sr, _overlayPaint);

                    float hs = 10f;
                    DrawHandle(canvas, sr.Left, sr.Top, hs);
                    DrawHandle(canvas, sr.Right, sr.Top, hs);
                    DrawHandle(canvas, sr.Left, sr.Bottom, hs);
                    DrawHandle(canvas, sr.Right, sr.Bottom, hs);
                    DrawHandle(canvas, (sr.Left + sr.Right) / 2f, sr.Top, hs);
                    DrawHandle(canvas, (sr.Left + sr.Right) / 2f, sr.Bottom, hs);
                    DrawHandle(canvas, sr.Left, (sr.Top + sr.Bottom) / 2f, hs);
                    DrawHandle(canvas, sr.Right, (sr.Top + sr.Bottom) / 2f, hs);
                }

                if (Mode == ToolMode.Brush && _stroke.Count > 1)
                {
                    using var paint = new APaint { AntiAlias = true, StrokeWidth = BrushSize * _scale, Color = BrushColor };
                    paint.SetStyle(APaint.Style.Stroke);
                    paint.StrokeCap = APaint.Cap.Round;
                    paint.StrokeJoin = APaint.Join.Round;
                    var path = new APath();
                    APointF p0 = ImageToScreen(_stroke[0]);
                    path.MoveTo(p0.X, p0.Y);
                    for (int i = 1; i < _stroke.Count; i++)
                    {
                        APointF p = ImageToScreen(_stroke[i]);
                        path.LineTo(p.X, p.Y);
                    }
                    canvas.DrawPath(path, paint);
                }

                if (_placement != null && (Mode == ToolMode.Text || Mode == ToolMode.Emoji)
                    && !string.IsNullOrEmpty(_previewText))
                {
                    APointF s = ImageToScreen(_placement);
                    _previewPaint.Color = _previewColor;
                    _previewPaint.TextSize = _previewTextSize * _scale;
                    _previewPaint.SetTypeface(_previewTypeface ?? Typeface.Default);
                    canvas.DrawText(_previewText, s.X, s.Y, _previewPaint);
                    // Anchor marker under the glyph.
                    canvas.DrawCircle(s.X, s.Y + 6f, 5f, _handlePaint);
                }

                if (Mode == ToolMode.Arrow && _arrowStart != null && _arrowEnd != null)
                {
                    APointF s = ImageToScreen(_arrowStart);
                    APointF en = ImageToScreen(_arrowEnd);
                    using var paint = new APaint { AntiAlias = true, StrokeWidth = Math.Max(2f, ArrowStroke * _scale), Color = ArrowColor };
                    paint.SetStyle(APaint.Style.Stroke);
                    paint.StrokeCap = APaint.Cap.Round;
                    canvas.DrawLine(s.X, s.Y, en.X, en.Y, paint);
                    double angle = Math.Atan2(en.Y - s.Y, en.X - s.X);
                    float head = Math.Max(14f, paint.StrokeWidth * 3.5f);
                    float x1 = en.X - (float)(head * Math.Cos(angle - Math.PI / 6));
                    float y1 = en.Y - (float)(head * Math.Sin(angle - Math.PI / 6));
                    float x2 = en.X - (float)(head * Math.Cos(angle + Math.PI / 6));
                    float y2 = en.Y - (float)(head * Math.Sin(angle + Math.PI / 6));
                    canvas.DrawLine(en.X, en.Y, x1, y1, paint);
                    canvas.DrawLine(en.X, en.Y, x2, y2, paint);
                    canvas.DrawCircle(s.X, s.Y, 8f, _handlePaint);
                    canvas.DrawCircle(en.X, en.Y, 8f, _handlePaint);
                }
            }

            private void DrawHandle(Canvas canvas, float x, float y, float size)
            {
                canvas.DrawRect(x - size / 2f, y - size / 2f, x + size / 2f, y + size / 2f, _handlePaint);
            }
        }

    }
}
