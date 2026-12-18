// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xamarin.Google.MLKit.Vision.BarCode;
using Xamarin.Google.MLKit.Vision.Barcode.Common;
using MlKitBarcodeScanning = Xamarin.Google.MLKit.Vision.BarCode.BarcodeScanning;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using Microsoft.Maui.ApplicationModel;
using SilentNotes;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using Color = Android.Graphics.Color;
using Image = Android.Media.Image;
using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;
using Rect = Android.Graphics.Rect;
using RectF = Android.Graphics.RectF;
using Size = Android.Util.Size;
using Stream = System.IO.Stream;

namespace SilentNotes.Platforms.Services
{
    internal partial class CameraService
    {

        private class CapturedRawResult
        {
            public Bitmap Bitmap { get; set; }
            public byte[] JpegBytes { get; set; }
            public int RotationDegrees { get; set; }
            public bool MirrorHorizontal { get; set; }
            public string Format { get; set; }
            public int Quality { get; set; }
            public bool UseSystemCameraFallback { get; set; }
        }

        /// <summary>
        /// Full-screen native Android Camera2 viewfinder dialog with live preview, lens switching,
        /// flash/torch control, digital zoom slider, and live format (JPG/PNG/WEBP) + quality (1-100%)
        /// controls.
        /// </summary>
        private class LiveCameraDialog : Dialog, TextureView.ISurfaceTextureListener
        {
            private readonly Activity _activity;
            private readonly TaskCompletionSource<CapturedRawResult> _tcs;
            private readonly TextureView _textureView;
            private readonly TextView _formatButton;
            private readonly TextView _qualityLabel;
            private readonly SeekBar _qualitySeek;
            private readonly TextView _flashButton;
            private readonly TextView _zoomLabel;
            private readonly SeekBar _zoomSeek;

            private string _selectedFormat;
            private int _selectedQuality;
            private bool _useFrontCamera;
            private string _flashMode;
            private float _zoomLevel = 1.0f;
            private float _maxZoom = 4.0f;
            private Rect _sensorArraySize;
            private int _sensorOrientation = 90;

            private HandlerThread _backgroundThread;
            private Handler _backgroundHandler;
            private CameraDevice _cameraDevice;
            private CameraCaptureSession _captureSession;
            private CaptureRequest.Builder _previewRequestBuilder;
            private ImageReader _imageReader;
            private Size _previewSize = new Size(1920, 1080);
            private Size _captureSize = new Size(1920, 1080);
            private bool _isCapturingStill;
            private bool _isCompleted;

            private readonly IQrService _qrService;
            private readonly IQrHistoryService _qrHistoryService;
            private readonly bool _liveBarcodeEnabled;
            private LinearLayout _barcodeBanner;
            private TextView _barcodeValueText;
            private TextView _barcodeOpenButton;
            private string _shownBarcodeText;
            private string _pendingBarcodeText;
            private int _barcodeMissStreak;
            private bool _barcodeScanInFlight;
            private bool _barcodeBannerDismissed;
            private long _lastBarcodeScanMs;
            private const int BarcodeScanIntervalMs = 550;
            private const int BarcodeHideAfterMisses = 4;
            private const int BarcodePreviewMaxSide = 720;

            public LiveCameraDialog(
                Activity activity,
                string initialFormat,
                int initialQuality,
                bool useFrontCamera,
                string flashMode,
                IQrService qrService,
                IQrHistoryService qrHistoryService,
                TaskCompletionSource<CapturedRawResult> tcs)
                : base(activity, global::Android.Resource.Style.ThemeBlackNoTitleBarFullScreen)
            {
                _activity = activity;
                _selectedFormat = NormalizeFormat(initialFormat);
                _selectedQuality = Math.Clamp(initialQuality, 1, 100);
                _useFrontCamera = useFrontCamera;
                _flashMode = string.IsNullOrEmpty(flashMode) ? "auto" : flashMode;
                _qrService = qrService;
                _qrHistoryService = qrHistoryService;
                _liveBarcodeEnabled = _qrService != null && CanUseMlKitForLiveScan(activity);
                _tcs = tcs;

                float density = activity.Resources.DisplayMetrics.Density;
                int pad = (int)(12 * density);

                var root = new FrameLayout(activity);
                root.SetBackgroundColor(Color.Black);

                _textureView = new TextureView(activity)
                {
                    SurfaceTextureListener = this,
                };
                root.AddView(_textureView, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent,
                    GravityFlags.Center));

                // Top HUD bar: Close | Format cycle | Flash | System Cam | Lens Switch
                var topContainer = new LinearLayout(activity)
                {
                    Orientation = Orientation.Vertical,
                };
                topContainer.SetBackgroundColor(Color.ParseColor("#AA000000"));
                topContainer.SetPadding(pad, pad, pad, pad);

                var topRow = new LinearLayout(activity)
                {
                    Orientation = Orientation.Horizontal,
                };
                topRow.SetGravity(GravityFlags.CenterVertical);

                TextView closeBtn = CreateHudPill(activity, "✕", density);
                closeBtn.Click += (s, e) => FinishWithResult(null);
                topRow.AddView(closeBtn);

                topRow.AddView(CreateSpacer(activity));

                _formatButton = CreateHudPill(activity, _selectedFormat.ToUpperInvariant(), density);
                _formatButton.Click += (s, e) => CycleFormat();
                topRow.AddView(_formatButton);

                topRow.AddView(CreateSpacer(activity));

                _flashButton = CreateHudPill(activity, GetFlashLabel(_flashMode), density);
                _flashButton.Click += (s, e) => CycleFlash();
                topRow.AddView(_flashButton);

                topRow.AddView(CreateSpacer(activity));

                TextView sysCamBtn = CreateHudPill(activity, "SYS", density);
                sysCamBtn.Click += (s, e) => FinishWithResult(new CapturedRawResult
                {
                    Format = _selectedFormat,
                    Quality = _selectedQuality,
                    UseSystemCameraFallback = true,
                });
                topRow.AddView(sysCamBtn);

                topRow.AddView(CreateSpacer(activity));

                TextView switchCamBtn = CreateHudPill(activity, "🔄", density);
                switchCamBtn.Click += (s, e) => SwitchCamera();
                topRow.AddView(switchCamBtn);

                topContainer.AddView(topRow);

                // Quality row inside camera HUD
                var qualityRow = new LinearLayout(activity)
                {
                    Orientation = Orientation.Horizontal,
                };
                qualityRow.SetGravity(GravityFlags.CenterVertical);
                qualityRow.SetPadding(0, (int)(8 * density), 0, 0);

                _qualityLabel = new TextView(activity)
                {
                    Text = string.Format(CultureInfo.InvariantCulture, "Quality: {0}%", _selectedQuality),
                    TextSize = 13f,
                };
                _qualityLabel.SetTextColor(Color.White);
                qualityRow.AddView(_qualityLabel, new LinearLayout.LayoutParams(
                    (int)(110 * density), ViewGroup.LayoutParams.WrapContent));

                _qualitySeek = new SeekBar(activity)
                {
                    Max = 99,
                    Progress = _selectedQuality - 1,
                };
                _qualitySeek.ProgressChanged += (s, e) =>
                {
                    _selectedQuality = Math.Clamp(e.Progress + 1, 1, 100);
                    _qualityLabel.Text = string.Format(CultureInfo.InvariantCulture, "Quality: {0}%", _selectedQuality);
                };
                qualityRow.AddView(_qualitySeek, new LinearLayout.LayoutParams(
                    0, ViewGroup.LayoutParams.WrapContent, 1f));

                topContainer.AddView(qualityRow);

                root.AddView(topContainer, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent,
                    GravityFlags.Top));

                // Bottom HUD: Zoom slider + Shutter button
                var bottomContainer = new LinearLayout(activity)
                {
                    Orientation = Orientation.Vertical,
                };
                bottomContainer.SetBackgroundColor(Color.ParseColor("#AA000000"));
                bottomContainer.SetPadding(pad, pad, pad, (int)(24 * density));
                bottomContainer.SetGravity(GravityFlags.CenterHorizontal);

                var zoomRow = new LinearLayout(activity)
                {
                    Orientation = Orientation.Horizontal,
                };
                zoomRow.SetGravity(GravityFlags.CenterVertical);
                zoomRow.SetPadding(0, 0, 0, (int)(10 * density));

                _zoomLabel = new TextView(activity)
                {
                    Text = "Zoom 1.0x",
                    TextSize = 13f,
                };
                _zoomLabel.SetTextColor(Color.White);
                zoomRow.AddView(_zoomLabel, new LinearLayout.LayoutParams(
                    (int)(90 * density), ViewGroup.LayoutParams.WrapContent));

                _zoomSeek = new SeekBar(activity)
                {
                    Max = 100,
                    Progress = 0,
                };
                _zoomSeek.ProgressChanged += (s, e) =>
                {
                    float range = Math.Max(0f, _maxZoom - 1.0f);
                    _zoomLevel = 1.0f + (range * (e.Progress / 100f));
                    _zoomLabel.Text = string.Format(CultureInfo.InvariantCulture, "Zoom {0:0.0}x", _zoomLevel);
                    ApplyPreviewParameters();
                };
                zoomRow.AddView(_zoomSeek, new LinearLayout.LayoutParams(
                    0, ViewGroup.LayoutParams.WrapContent, 1f));

                bottomContainer.AddView(zoomRow, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

                // Circular shutter button
                var shutterBtn = new TextView(activity)
                {
                    Text = "●",
                    TextSize = 36f,
                    Gravity = GravityFlags.Center,
                };
                shutterBtn.SetTextColor(Color.White);
                var shutterBg = new GradientDrawable();
                shutterBg.SetShape(ShapeType.Oval);
                shutterBg.SetColor(Color.ParseColor("#33FFFFFF"));
                shutterBg.SetStroke((int)(4 * density), Color.White);
                shutterBtn.Background = shutterBg;
                int shutterSize = (int)(74 * density);
                shutterBtn.Click += (s, e) => TakeSnapshot();
                bottomContainer.AddView(shutterBtn, new LinearLayout.LayoutParams(shutterSize, shutterSize));

                root.AddView(bottomContainer, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent,
                    GravityFlags.Bottom));

                if (_liveBarcodeEnabled)
                {
                    _barcodeBanner = CreateBarcodeBanner(activity, density, pad);
                    _barcodeBanner.Visibility = ViewStates.Gone;
                    root.AddView(_barcodeBanner, new FrameLayout.LayoutParams(
                        ViewGroup.LayoutParams.MatchParent,
                        ViewGroup.LayoutParams.WrapContent,
                        GravityFlags.Center));
                }

                SetContentView(root);
                SetCanceledOnTouchOutside(false);
            }

            protected override void OnStart()
            {
                base.OnStart();
                StartBackgroundThread();
                if (_textureView.IsAvailable)
                    OpenCamera();
            }

            protected override void OnStop()
            {
                CloseCamera();
                StopBackgroundThread();
                base.OnStop();
            }

            public override void OnBackPressed()
            {
                FinishWithResult(null);
            }

            public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
            {
                ConfigureTransform(width, height);
                OpenCamera();
            }

            public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height)
            {
                ConfigureTransform(width, height);
            }

            public bool OnSurfaceTextureDestroyed(SurfaceTexture surface)
            {
                CloseCamera();
                return true;
            }

            public void OnSurfaceTextureUpdated(SurfaceTexture surface)
            {
                if (!_liveBarcodeEnabled || _isCompleted || _isCapturingStill)
                    return;

                long now = SystemClock.ElapsedRealtime();
                if (_barcodeScanInFlight || (now - _lastBarcodeScanMs) < BarcodeScanIntervalMs)
                    return;

                _lastBarcodeScanMs = now;
                ScheduleLiveBarcodeScan();
            }

            private void CycleFormat()
            {
                _selectedFormat = _selectedFormat switch
                {
                    "jpg" => "png",
                    "png" => "webp",
                    _ => "jpg",
                };
                _formatButton.Text = _selectedFormat.ToUpperInvariant();
            }

            private void CycleFlash()
            {
                _flashMode = _flashMode switch
                {
                    "auto" => "on",
                    "on" => "torch",
                    "torch" => "off",
                    _ => "auto",
                };
                _flashButton.Text = GetFlashLabel(_flashMode);
                ApplyPreviewParameters();
            }

            private static string GetFlashLabel(string mode)
            {
                return mode switch
                {
                    "on" => "⚡ ON",
                    "torch" => "🔦 TORCH",
                    "off" => "⚡ OFF",
                    _ => "⚡ AUTO",
                };
            }

            private void SwitchCamera()
            {
                _useFrontCamera = !_useFrontCamera;
                _zoomLevel = 1.0f;
                _zoomSeek.Progress = 0;
                CloseCamera();
                OpenCamera();
            }

            private void TakeSnapshot()
            {
                if (_isCapturingStill || _isCompleted)
                    return;

                try
                {
                    if (_cameraDevice != null && _captureSession != null && _imageReader?.Surface != null)
                    {
                        _isCapturingStill = true;
                        CaptureRequest.Builder stillBuilder = _cameraDevice.CreateCaptureRequest(CameraTemplate.StillCapture);
                        stillBuilder.AddTarget(_imageReader.Surface);
                        stillBuilder.Set(CaptureRequest.ControlAfMode, (int)ControlAFMode.ContinuousPicture);

                        if (_flashMode == "torch")
                        {
                            stillBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.On);
                            stillBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Torch);
                        }
                        else if (_flashMode == "on")
                        {
                            stillBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.OnAlwaysFlash);
                            stillBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Single);
                        }
                        else if (_flashMode == "auto")
                        {
                            stillBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.OnAutoFlash);
                            stillBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Off);
                        }
                        else
                        {
                            stillBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.On);
                            stillBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Off);
                        }

                        if (_sensorArraySize != null && _zoomLevel > 1.0f)
                        {
                            int cropW = (int)(_sensorArraySize.Width() / _zoomLevel);
                            int cropH = (int)(_sensorArraySize.Height() / _zoomLevel);
                            int cropX = (_sensorArraySize.Width() - cropW) / 2;
                            int cropY = (_sensorArraySize.Height() - cropH) / 2;
                            stillBuilder.Set(
                                CaptureRequest.ScalerCropRegion,
                                new Rect(cropX, cropY, cropX + cropW, cropY + cropH));
                        }

                        stillBuilder.Set(CaptureRequest.JpegQuality, (sbyte)100);
                        stillBuilder.Set(CaptureRequest.JpegOrientation, GetJpegOrientation());

                        _captureSession.Capture(stillBuilder.Build(), null, _backgroundHandler);
                        return;
                    }
                }
                catch (Exception)
                {
                    _isCapturingStill = false;
                }

                TakeTextureFallbackSnapshot();
            }

            private void TakeTextureFallbackSnapshot()
            {
                try
                {
                    if (!_textureView.IsAvailable)
                        return;

                    var (effW, effH) = GetEffectivePreviewSize();
                    Bitmap snapshot = (effW > 0 && effH > 0)
                        ? _textureView.GetBitmap(effW, effH)
                        : _textureView.Bitmap;
                    if (snapshot == null)
                        return;

                    FinishWithResult(new CapturedRawResult
                    {
                        Bitmap = snapshot,
                        Format = _selectedFormat,
                        Quality = _selectedQuality,
                        RotationDegrees = 0,
                        MirrorHorizontal = false,
                    });
                }
                catch (Exception)
                {
                    FinishWithResult(null);
                }
            }

            private void OnStillJpegAvailable(ImageReader reader)
            {
                Image img = null;
                try
                {
                    img = reader.AcquireLatestImage();
                    if (img == null)
                        return;

                    Image.Plane[] planes = img.GetPlanes();
                    if (planes == null || planes.Length == 0 || planes[0].Buffer == null)
                        return;

                    Java.Nio.ByteBuffer buffer = planes[0].Buffer;
                    byte[] bytes = new byte[buffer.Remaining()];
                    buffer.Get(bytes);

                    if (_liveBarcodeEnabled)
                        _ = TryDecodeBarcodeFromJpegAsync(bytes, showToastIfNew: true);

                    int fallbackRot = GetJpegOrientation();
                    bool mirror = _useFrontCamera;

                    _activity.RunOnUiThread(() =>
                    {
                        FinishWithResult(new CapturedRawResult
                        {
                            JpegBytes = bytes,
                            Format = _selectedFormat,
                            Quality = _selectedQuality,
                            RotationDegrees = fallbackRot,
                            MirrorHorizontal = mirror,
                        });
                    });
                }
                catch (Exception)
                {
                    _activity.RunOnUiThread(TakeTextureFallbackSnapshot);
                }
                finally
                {
                    try { img?.Close(); } catch (Exception) { }
                }
            }

            private void FinishWithResult(CapturedRawResult result)
            {
                if (_isCompleted)
                    return;
                _isCompleted = true;

                try
                {
                    CloseCamera();
                    StopBackgroundThread();
                    Dismiss();
                }
                catch (Exception)
                {
                }
                _tcs.TrySetResult(result);
            }

            private void OpenCamera()
            {
                try
                {
                    var manager = (CameraManager)_activity.GetSystemService(Context.CameraService);
                    if (manager == null)
                        return;

                    string selectedId = SelectCameraId(manager, _useFrontCamera);
                    if (string.IsNullOrEmpty(selectedId))
                        return;

                    CameraCharacteristics chars = manager.GetCameraCharacteristics(selectedId);
                    _sensorArraySize = chars.Get(CameraCharacteristics.SensorInfoActiveArraySize) as Rect;
                    var maxZoomFloat = chars.Get(CameraCharacteristics.ScalerAvailableMaxDigitalZoom) as Java.Lang.Float;
                    _maxZoom = maxZoomFloat != null ? Math.Max(1.0f, maxZoomFloat.FloatValue()) : 4.0f;
                    var orientationInt = chars.Get(CameraCharacteristics.SensorOrientation) as Java.Lang.Integer;
                    _sensorOrientation = orientationInt != null ? orientationInt.IntValue() : 90;

                    var map = chars.Get(CameraCharacteristics.ScalerStreamConfigurationMap) as StreamConfigurationMap;
                    if (map != null)
                    {
                        Size[] jpegSizes = map.GetOutputSizes((int)ImageFormatType.Jpeg);
                        if (jpegSizes != null && jpegSizes.Length > 0)
                        {
                            _captureSize = jpegSizes
                                .OrderByDescending(s => (long)s.Width * s.Height)
                                .FirstOrDefault(s => s.Width <= 4096 && s.Height <= 4096) ?? jpegSizes[0];
                        }

                        Size[] sizes = map.GetOutputSizes(Java.Lang.Class.FromType(typeof(SurfaceTexture)));
                        if (sizes != null && sizes.Length > 0)
                        {
                            double targetRatio = (_captureSize.Height > 0)
                                ? (double)_captureSize.Width / _captureSize.Height
                                : (4.0 / 3.0);

                            _previewSize = sizes
                                .Where(s => s.Width <= 2560 && s.Height <= 2560)
                                .OrderBy(s => Math.Abs(((double)s.Width / s.Height) - targetRatio))
                                .ThenByDescending(s => (long)s.Width * s.Height)
                                .FirstOrDefault() ?? sizes[0];
                        }
                    }

                    _activity.RunOnUiThread(() => ConfigureTransform(_textureView.Width, _textureView.Height));

                    manager.OpenCamera(selectedId, new CameraStateListener(this), _backgroundHandler);
                }
                catch (Exception)
                {
                }
            }

            private static string SelectCameraId(CameraManager manager, bool wantFront)
            {
                string[] ids = manager.GetCameraIdList();
                if (ids == null || ids.Length == 0)
                    return null;

                LensFacing targetFacing = wantFront ? LensFacing.Front : LensFacing.Back;
                foreach (string id in ids)
                {
                    CameraCharacteristics chars = manager.GetCameraCharacteristics(id);
                    var facing = chars.Get(CameraCharacteristics.LensFacing) as Java.Lang.Integer;
                    if (facing != null && facing.IntValue() == (int)targetFacing)
                        return id;
                }
                return ids[0];
            }

            private void StartPreviewSession()
            {
                try
                {
                    if (_cameraDevice == null || !_textureView.IsAvailable)
                        return;

                    SurfaceTexture texture = _textureView.SurfaceTexture;
                    if (texture == null)
                        return;

                    texture.SetDefaultBufferSize(_previewSize.Width, _previewSize.Height);
                    var surface = new Surface(texture);

                    _imageReader?.Close();
                    _imageReader = ImageReader.NewInstance(_captureSize.Width, _captureSize.Height, ImageFormatType.Jpeg, 2);
                    _imageReader.SetOnImageAvailableListener(new StillImageAvailableListener(this), _backgroundHandler);

                    _previewRequestBuilder = _cameraDevice.CreateCaptureRequest(CameraTemplate.Preview);
                    _previewRequestBuilder.AddTarget(surface);

                    var outputs = new List<Surface> { surface };
                    if (_imageReader.Surface != null)
                        outputs.Add(_imageReader.Surface);

                    #pragma warning disable CS0618
                    _cameraDevice.CreateCaptureSession(
                        outputs,
                        new CaptureSessionListener(this),
                        _backgroundHandler);
                    #pragma warning restore CS0618
                }
                catch (Exception)
                {
                }
            }

            private (int Width, int Height) GetEffectivePreviewSize()
            {
                SurfaceOrientation displayRot = GetDisplayRotation();
                bool swapped = false;
                switch (displayRot)
                {
                    case SurfaceOrientation.Rotation0:
                    case SurfaceOrientation.Rotation180:
                        if (_sensorOrientation == 90 || _sensorOrientation == 270)
                            swapped = true;
                        break;
                    case SurfaceOrientation.Rotation90:
                    case SurfaceOrientation.Rotation270:
                        if (_sensorOrientation == 0 || _sensorOrientation == 180)
                            swapped = true;
                        break;
                }

                return swapped
                    ? (_previewSize.Height, _previewSize.Width)
                    : (_previewSize.Width, _previewSize.Height);
            }

            private void ConfigureTransform(int viewWidth, int viewHeight)
            {
                if (_textureView == null || viewWidth <= 0 || viewHeight <= 0 || _previewSize == null)
                    return;

                try
                {
                    SurfaceOrientation rotation = GetDisplayRotation();
                    var matrix = new Matrix();
                    var viewRect = new RectF(0, 0, viewWidth, viewHeight);
                    float centerX = viewRect.CenterX();
                    float centerY = viewRect.CenterY();

                    if (rotation == SurfaceOrientation.Rotation90 || rotation == SurfaceOrientation.Rotation270)
                    {
                        var bufferRect = new RectF(0, 0, _previewSize.Height, _previewSize.Width);
                        bufferRect.Offset(centerX - bufferRect.CenterX(), centerY - bufferRect.CenterY());
                        matrix.SetRectToRect(viewRect, bufferRect, Matrix.ScaleToFit.Fill);
                        float scale = Math.Max(
                            (float)viewHeight / _previewSize.Height,
                            (float)viewWidth / _previewSize.Width);
                        matrix.PostScale(scale, scale, centerX, centerY);
                        matrix.PostRotate(90 * ((int)rotation - 2), centerX, centerY);
                    }
                    else
                    {
                        var (effW, effH) = GetEffectivePreviewSize();
                        if (effW > 0 && effH > 0)
                        {
                            float viewRatio = (float)viewWidth / viewHeight;
                            float previewRatio = (float)effW / effH;
                            // Letterbox/fit inside the view so the preview and fallback snapshot are never squished
                            if (Math.Abs(viewRatio - previewRatio) > 0.01f)
                            {
                                float scaleX = 1f;
                                float scaleY = 1f;
                                if (viewRatio < previewRatio)
                                {
                                    // View is narrower/taller than preview -> scale Y down to preserve aspect ratio
                                    scaleY = viewRatio / previewRatio;
                                }
                                else
                                {
                                    scaleX = previewRatio / viewRatio;
                                }
                                matrix.PostScale(scaleX, scaleY, centerX, centerY);
                            }
                        }

                        if (rotation == SurfaceOrientation.Rotation180)
                            matrix.PostRotate(180, centerX, centerY);
                    }

                    _textureView.SetTransform(matrix);
                }
                catch (Exception)
                {
                }
            }

            private SurfaceOrientation GetDisplayRotation()
            {
                try
                {
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                        return _activity.Display?.Rotation ?? SurfaceOrientation.Rotation0;
                    #pragma warning disable CS0618
                    return _activity.WindowManager?.DefaultDisplay?.Rotation ?? SurfaceOrientation.Rotation0;
                    #pragma warning restore CS0618
                }
                catch (Exception)
                {
                    return SurfaceOrientation.Rotation0;
                }
            }

            private int GetJpegOrientation()
            {
                int degrees = GetDisplayRotation() switch
                {
                    SurfaceOrientation.Rotation0 => 0,
                    SurfaceOrientation.Rotation90 => 90,
                    SurfaceOrientation.Rotation180 => 180,
                    SurfaceOrientation.Rotation270 => 270,
                    _ => 0,
                };

                if (_useFrontCamera)
                    return (_sensorOrientation + degrees) % 360;
                return (_sensorOrientation - degrees + 360) % 360;
            }

            private void ApplyPreviewParameters()
            {
                try
                {
                    if (_captureSession == null || _previewRequestBuilder == null)
                        return;

                    _previewRequestBuilder.Set(
                        CaptureRequest.ControlAfMode,
                        (int)ControlAFMode.ContinuousPicture);

                    if (_flashMode == "torch")
                    {
                        _previewRequestBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.On);
                        _previewRequestBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Torch);
                    }
                    else if (_flashMode == "on")
                    {
                        _previewRequestBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.OnAlwaysFlash);
                        _previewRequestBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Off);
                    }
                    else if (_flashMode == "auto")
                    {
                        _previewRequestBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.OnAutoFlash);
                        _previewRequestBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Off);
                    }
                    else
                    {
                        _previewRequestBuilder.Set(CaptureRequest.ControlAeMode, (int)ControlAEMode.On);
                        _previewRequestBuilder.Set(CaptureRequest.FlashMode, (int)global::Android.Hardware.Camera2.FlashMode.Off);
                    }

                    if (_sensorArraySize != null && _zoomLevel > 1.0f)
                    {
                        int cropW = (int)(_sensorArraySize.Width() / _zoomLevel);
                        int cropH = (int)(_sensorArraySize.Height() / _zoomLevel);
                        int cropX = (_sensorArraySize.Width() - cropW) / 2;
                        int cropY = (_sensorArraySize.Height() - cropH) / 2;
                        _previewRequestBuilder.Set(
                            CaptureRequest.ScalerCropRegion,
                            new Rect(cropX, cropY, cropX + cropW, cropY + cropH));
                    }

                    _captureSession.SetRepeatingRequest(_previewRequestBuilder.Build(), null, _backgroundHandler);
                }
                catch (Exception)
                {
                }
            }

            private void CloseCamera()
            {
                try
                {
                    _captureSession?.Close();
                    _captureSession = null;
                }
                catch (Exception)
                {
                }

                try
                {
                    _cameraDevice?.Close();
                    _cameraDevice = null;
                }
                catch (Exception)
                {
                }

                try
                {
                    _imageReader?.Close();
                    _imageReader = null;
                }
                catch (Exception)
                {
                }
            }

            private void StartBackgroundThread()
            {
                if (_backgroundThread != null)
                    return;
                _backgroundThread = new HandlerThread("aNoteCameraThread");
                _backgroundThread.Start();
                _backgroundHandler = new Handler(_backgroundThread.Looper);
            }

            private void StopBackgroundThread()
            {
                if (_backgroundThread == null)
                    return;
                try
                {
                    _backgroundThread.QuitSafely();
                    _backgroundThread.Join(500);
                }
                catch (Exception)
                {
                }
                _backgroundThread = null;
                _backgroundHandler = null;
            }

            private LinearLayout CreateBarcodeBanner(Activity activity, float density, int pad)
            {
                var container = new LinearLayout(activity)
                {
                    Orientation = Orientation.Vertical,
                };
                container.SetBackgroundColor(Color.ParseColor("#DD1A1A1A"));
                container.SetPadding(pad, pad, pad, pad);

                var bg = new GradientDrawable();
                bg.SetCornerRadius(12 * density);
                bg.SetColor(Color.ParseColor("#DD1A1A1A"));
                bg.SetStroke((int)(1 * density), Color.ParseColor("#66FFFFFF"));
                container.Background = bg;

                _barcodeValueText = new TextView(activity)
                {
                    TextSize = 13f,
                };
                _barcodeValueText.SetMaxLines(2);
                _barcodeValueText.SetTextColor(Color.White);
                container.AddView(_barcodeValueText, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent));

                var actions = new LinearLayout(activity)
                {
                    Orientation = Orientation.Horizontal,
                };
                actions.SetGravity(GravityFlags.CenterVertical);
                actions.SetPadding(0, (int)(8 * density), 0, 0);

                _barcodeOpenButton = CreateHudPill(activity, "Open", density);
                _barcodeOpenButton.Click += (s, e) => TryOpenBarcodeUrl(_shownBarcodeText);
                actions.AddView(_barcodeOpenButton);

                actions.AddView(CreateSpacer(activity));

                TextView copyBtn = CreateHudPill(activity, "Copy", density);
                copyBtn.Click += (s, e) => CopyBarcodeText(_shownBarcodeText);
                actions.AddView(copyBtn);

                actions.AddView(CreateSpacer(activity));

                TextView historyBtn = CreateHudPill(activity, "QR history", density);
                historyBtn.Click += (s, e) => SaveBarcodeToHistory(_shownBarcodeText);
                actions.AddView(historyBtn);

                actions.AddView(CreateSpacer(activity));

                TextView dismissBtn = CreateHudPill(activity, "✕", density);
                dismissBtn.Click += (s, e) =>
                {
                    _barcodeBannerDismissed = true;
                    HideBarcodeBanner();
                };
                actions.AddView(dismissBtn);

                container.AddView(actions, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent));

                int margin = (int)(16 * density);
                container.LayoutParameters = new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = margin,
                    RightMargin = margin,
                };

                return container;
            }

            private void ScheduleLiveBarcodeScan()
            {
                if (_barcodeScanInFlight || !_textureView.IsAvailable)
                    return;

                int viewW = _textureView.Width;
                int viewH = _textureView.Height;
                if (viewW <= 0 || viewH <= 0)
                    return;

                _barcodeScanInFlight = true;
                float scale = Math.Min(1f, BarcodePreviewMaxSide / (float)Math.Max(viewW, viewH));
                int bmpW = Math.Max(1, (int)(viewW * scale));
                int bmpH = Math.Max(1, (int)(viewH * scale));

                Bitmap preview = null;
                try
                {
                    preview = _textureView.GetBitmap(bmpW, bmpH);
                }
                catch (Exception)
                {
                    _barcodeScanInFlight = false;
                    return;
                }

                if (preview == null)
                {
                    _barcodeScanInFlight = false;
                    return;
                }

                Bitmap captured = preview;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string decoded = await EncodeBitmapAndDecodeAsync(captured);
                        captured?.Recycle();
                        _activity.RunOnUiThread(() => ApplyLiveBarcodeResult(decoded));
                    }
                    catch (Exception)
                    {
                        captured?.Recycle();
                        _activity.RunOnUiThread(() => ApplyLiveBarcodeResult(null));
                    }
                    finally
                    {
                        _barcodeScanInFlight = false;
                    }
                });
            }

            private async Task TryDecodeBarcodeFromJpegAsync(byte[] jpegBytes, bool showToastIfNew)
            {
                if (jpegBytes == null || jpegBytes.Length == 0 || _qrService == null)
                    return;

                try
                {
                    string decoded = await _qrService.DecodeImageAsync(jpegBytes);
                    if (string.IsNullOrWhiteSpace(decoded))
                        return;

                    _activity.RunOnUiThread(() =>
                    {
                        ApplyLiveBarcodeResult(decoded);
                        if (showToastIfNew && !string.Equals(decoded, _shownBarcodeText, StringComparison.Ordinal))
                        {
                            Toast.MakeText(
                                _activity,
                                TruncateForDisplay(decoded, 80),
                                ToastLength.Short)?.Show();
                        }
                    });
                }
                catch (Exception)
                {
                }
            }

            private async Task<string> EncodeBitmapAndDecodeAsync(Bitmap bitmap)
            {
                if (bitmap == null || _qrService == null)
                    return null;

                using (var ms = new MemoryStream())
                {
                    if (!bitmap.Compress(Bitmap.CompressFormat.Jpeg, 72, ms))
                        return null;
                    return await _qrService.DecodeImageAsync(ms.ToArray());
                }
            }

            private void ApplyLiveBarcodeResult(string decoded)
            {
                if (_isCompleted || _barcodeBanner == null)
                    return;

                if (string.IsNullOrWhiteSpace(decoded))
                {
                    _barcodeMissStreak++;
                    if (_barcodeMissStreak >= BarcodeHideAfterMisses)
                        HideBarcodeBanner();
                    return;
                }

                _barcodeMissStreak = 0;
                _pendingBarcodeText = decoded.Trim();
                if (_barcodeBannerDismissed
                    && string.Equals(_pendingBarcodeText, _shownBarcodeText, StringComparison.Ordinal))
                {
                    return;
                }

                if (!string.Equals(_pendingBarcodeText, _shownBarcodeText, StringComparison.Ordinal))
                    _barcodeBannerDismissed = false;

                ShowBarcodeBanner(_pendingBarcodeText);
            }

            private void ShowBarcodeBanner(string text)
            {
                if (_barcodeBanner == null || string.IsNullOrWhiteSpace(text))
                    return;

                _shownBarcodeText = text;
                _barcodeValueText.Text = TruncateForDisplay(text, 160);
                if (_barcodeOpenButton != null)
                {
                    _barcodeOpenButton.Visibility = LooksLikeHttpUrl(text.Trim())
                        ? ViewStates.Visible
                        : ViewStates.Gone;
                }
                _barcodeBanner.Visibility = ViewStates.Visible;
            }

            private void HideBarcodeBanner()
            {
                if (_barcodeBanner == null)
                    return;
                _barcodeBanner.Visibility = ViewStates.Gone;
                _shownBarcodeText = null;
                _pendingBarcodeText = null;
            }

            private void CopyBarcodeText(string text)
            {
                if (string.IsNullOrWhiteSpace(text))
                    return;

                try
                {
                    var clipboard = (ClipboardManager)_activity.GetSystemService(Context.ClipboardService);
                    clipboard.PrimaryClip = ClipData.NewPlainText("barcode", text);
                    Toast.MakeText(_activity, "Copied", ToastLength.Short)?.Show();
                }
                catch (Exception)
                {
                }
            }

            private void SaveBarcodeToHistory(string text)
            {
                if (string.IsNullOrWhiteSpace(text) || _qrHistoryService == null)
                    return;

                try
                {
                    _qrHistoryService.AddText(text, QrHistoryModel.MaxHistoryItems);
                    Toast.MakeText(_activity, "Saved to QR history", ToastLength.Short)?.Show();
                }
                catch (Exception)
                {
                }
            }

            private void TryOpenBarcodeUrl(string text)
            {
                if (string.IsNullOrWhiteSpace(text))
                    return;

                string trimmed = text.Trim();
                if (!LooksLikeHttpUrl(trimmed))
                {
                    CopyBarcodeText(trimmed);
                    return;
                }

                try
                {
                    var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(trimmed));
                    intent.AddFlags(ActivityFlags.NewTask);
                    _activity.StartActivity(intent);
                }
                catch (Exception)
                {
                    Toast.MakeText(_activity, "Could not open link", ToastLength.Short)?.Show();
                }
            }

            private static bool LooksLikeHttpUrl(string text)
            {
                return Uri.TryCreate(text, UriKind.Absolute, out Uri uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            }

            private static string TruncateForDisplay(string text, int maxLen)
            {
                if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
                    return text;
                return text.Substring(0, maxLen - 1) + "…";
            }

            private static TextView CreateHudPill(Context context, string text, float density)
            {
                var tv = new TextView(context)
                {
                    Text = text,
                    TextSize = 14f,
                    Gravity = GravityFlags.Center,
                };
                tv.SetTextColor(Color.White);
                int hPad = (int)(12 * density);
                int vPad = (int)(6 * density);
                tv.SetPadding(hPad, vPad, hPad, vPad);

                var bg = new GradientDrawable();
                bg.SetCornerRadius(8 * density);
                bg.SetColor(Color.ParseColor("#33FFFFFF"));
                bg.SetStroke((int)(1 * density), Color.ParseColor("#66FFFFFF"));
                tv.Background = bg;
                return tv;
            }

            private static global::Android.Views.View CreateSpacer(Context context)
            {
                return new global::Android.Views.View(context)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(0, 1, 1f),
                };
            }

            private class CameraStateListener : CameraDevice.StateCallback
            {
                private readonly LiveCameraDialog _dialog;

                public CameraStateListener(LiveCameraDialog dialog)
                {
                    _dialog = dialog;
                }

                public override void OnOpened(CameraDevice camera)
                {
                    _dialog._cameraDevice = camera;
                    _dialog.StartPreviewSession();
                }

                public override void OnDisconnected(CameraDevice camera)
                {
                    camera.Close();
                    _dialog._cameraDevice = null;
                }

                public override void OnError(CameraDevice camera, CameraError error)
                {
                    camera.Close();
                    _dialog._cameraDevice = null;
                }
            }

            private class CaptureSessionListener : CameraCaptureSession.StateCallback
            {
                private readonly LiveCameraDialog _dialog;

                public CaptureSessionListener(LiveCameraDialog dialog)
                {
                    _dialog = dialog;
                }

                public override void OnConfigured(CameraCaptureSession session)
                {
                    if (_dialog._cameraDevice == null)
                        return;
                    _dialog._captureSession = session;
                    _dialog.ApplyPreviewParameters();
                }

                public override void OnConfigureFailed(CameraCaptureSession session)
                {
                }
            }

            private class StillImageAvailableListener : Java.Lang.Object, ImageReader.IOnImageAvailableListener
            {
                private readonly LiveCameraDialog _dialog;

                public StillImageAvailableListener(LiveCameraDialog dialog)
                {
                    _dialog = dialog;
                }

                public void OnImageAvailable(ImageReader reader)
                {
                    _dialog.OnStillJpegAvailable(reader);
                }
            }
        }
    }
}
