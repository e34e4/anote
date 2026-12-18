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

        /// <summary>
        /// Full-screen Camera2 viewfinder for recording H.264 MP4 video via <see cref="MediaRecorder"/>.
        /// </summary>
        private class LiveVideoCameraDialog : Dialog, TextureView.ISurfaceTextureListener
        {
            private const int VideoFrameRate = 30;

            private readonly Activity _activity;
            private readonly string _photosDir;
            private readonly string _targetResolution;
            private readonly int _bitrateMbps;
            private readonly bool _recordAudio;
            private readonly TaskCompletionSource<string> _tcs;

            private readonly TextureView _textureView;
            private readonly TextView _recordButton;
            private readonly TextView _flashButton;
            private readonly TextView _hintText;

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
            private Surface _previewSurface;
            private Size _previewSize = new Size(1280, 720);
            private Size _videoSize = new Size(1280, 720);

            private MediaRecorder _mediaRecorder;
            private string _outputPath;
            private bool _isRecording;
            private bool _isCompleted;

            public LiveVideoCameraDialog(
                Activity activity,
                string photosDir,
                string targetResolution,
                int bitrateMbps,
                bool useFrontCamera,
                string flashMode,
                bool recordAudio,
                TaskCompletionSource<string> tcs)
                : base(activity, global::Android.Resource.Style.ThemeBlackNoTitleBarFullScreen)
            {
                _activity = activity;
                _photosDir = photosDir;
                _targetResolution = targetResolution;
                _bitrateMbps = bitrateMbps;
                _useFrontCamera = useFrontCamera;
                _flashMode = string.IsNullOrEmpty(flashMode) ? "auto" : flashMode;
                _recordAudio = recordAudio;
                _tcs = tcs;

                int targetW = _targetResolution == "1080" ? 1920 : 1280;
                int targetH = _targetResolution == "1080" ? 1080 : 720;
                _videoSize = new Size(targetW, targetH);

                float density = activity.Resources.DisplayMetrics.Density;
                int pad = (int)(12 * density);

                var root = new FrameLayout(activity);
                root.SetBackgroundColor(Color.Black);

                _textureView = new TextureView(activity) { SurfaceTextureListener = this };
                root.AddView(_textureView, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent,
                    GravityFlags.Center));

                var topContainer = new LinearLayout(activity) { Orientation = Orientation.Vertical };
                topContainer.SetBackgroundColor(Color.ParseColor("#AA000000"));
                topContainer.SetPadding(pad, pad, pad, pad);

                var topRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
                topRow.SetGravity(GravityFlags.CenterVertical);

                TextView closeBtn = CreateHudPill(activity, "✕", density);
                closeBtn.Click += (s, e) => FinishWithResult(null);
                topRow.AddView(closeBtn);
                topRow.AddView(CreateSpacer(activity));

                _flashButton = CreateHudPill(activity, GetFlashLabel(_flashMode), density);
                _flashButton.Click += (s, e) => CycleFlash();
                topRow.AddView(_flashButton);
                topRow.AddView(CreateSpacer(activity));

                TextView switchCamBtn = CreateHudPill(activity, "🔄", density);
                switchCamBtn.Click += (s, e) => SwitchCamera();
                topRow.AddView(switchCamBtn);
                topContainer.AddView(topRow);

                _hintText = new TextView(activity)
                {
                    Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}p · {1} Mbps · {2} fps{3}",
                        _targetResolution,
                        _bitrateMbps,
                        VideoFrameRate,
                        _recordAudio ? " · mic" : string.Empty),
                    TextSize = 13f,
                };
                _hintText.SetTextColor(Color.ParseColor("#CCCCCC"));
                _hintText.SetPadding(0, (int)(6 * density), 0, 0);
                topContainer.AddView(_hintText);

                root.AddView(topContainer, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent,
                    GravityFlags.Top));

                var bottomContainer = new LinearLayout(activity)
                {
                    Orientation = Orientation.Vertical,
                };
                bottomContainer.SetBackgroundColor(Color.ParseColor("#AA000000"));
                bottomContainer.SetPadding(pad, pad, pad, (int)(24 * density));
                bottomContainer.SetGravity(GravityFlags.CenterHorizontal);

                _recordButton = new TextView(activity)
                {
                    Text = "● REC",
                    TextSize = 18f,
                    Gravity = GravityFlags.Center,
                };
                _recordButton.SetTextColor(Color.White);
                var recordBg = new GradientDrawable();
                recordBg.SetShape(ShapeType.Rectangle);
                recordBg.SetCornerRadius(12 * density);
                recordBg.SetColor(Color.ParseColor("#CCB91C1C"));
                recordBg.SetStroke((int)(2 * density), Color.White);
                _recordButton.Background = recordBg;
                int btnH = (int)(54 * density);
                _recordButton.Click += (s, e) => ToggleRecording();
                bottomContainer.AddView(_recordButton, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, btnH));

                root.AddView(bottomContainer, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent,
                    GravityFlags.Bottom));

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
                if (_isRecording)
                    StopRecording();
                else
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
            }

            private void ToggleRecording()
            {
                if (_isRecording)
                    StopRecording();
                else
                    StartRecording();
            }

            private void StartRecording()
            {
                if (_isCompleted || _isRecording || _mediaRecorder == null)
                    return;

                try
                {
                    _mediaRecorder.Start();
                    _isRecording = true;
                    _recordButton.Text = "■ STOP";
                    _recordButton.SetTextColor(Color.ParseColor("#FFEEEE"));
                }
                catch (Exception)
                {
                    FinishWithResult(null);
                }
            }

            private void StopRecording()
            {
                if (!_isRecording)
                    return;

                _isRecording = false;
                string path = _outputPath;
                try
                {
                    _mediaRecorder?.Stop();
                }
                catch (Exception)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(path) && File.Exists(path))
                            File.Delete(path);
                    }
                    catch (Exception)
                    {
                    }
                    path = null;
                }

                FinishWithResult(path);
            }

            private void FinishWithResult(string path)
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

                _tcs.TrySetResult(path);
            }

            private void CycleFlash()
            {
                if (_isRecording)
                    return;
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

            private void SwitchCamera()
            {
                if (_isRecording)
                    return;
                _useFrontCamera = !_useFrontCamera;
                CloseCamera();
                OpenCamera();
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
                        Size[] recorderSizes = map.GetOutputSizes(Java.Lang.Class.FromType(typeof(MediaRecorder)));
                        if (recorderSizes != null && recorderSizes.Length > 0)
                            _videoSize = ChooseVideoSize(recorderSizes, _videoSize.Width, _videoSize.Height);

                        Size[] sizes = map.GetOutputSizes(Java.Lang.Class.FromType(typeof(SurfaceTexture)));
                        if (sizes != null && sizes.Length > 0)
                        {
                            double targetRatio = (_videoSize.Height > 0)
                                ? (double)_videoSize.Width / _videoSize.Height
                                : (16.0 / 9.0);
                            _previewSize = sizes
                                .Where(s => s.Width <= 1920 && s.Height <= 1920)
                                .OrderBy(s => Math.Abs(((double)s.Width / s.Height) - targetRatio))
                                .ThenByDescending(s => (long)s.Width * s.Height)
                                .FirstOrDefault() ?? sizes[0];
                        }
                    }

                    _activity.RunOnUiThread(() => ConfigureTransform(_textureView.Width, _textureView.Height));
                    manager.OpenCamera(selectedId, new VideoCameraStateListener(this), _backgroundHandler);
                }
                catch (Exception)
                {
                }
            }

            private static Size ChooseVideoSize(Size[] choices, int targetWidth, int targetHeight)
            {
                if (choices == null || choices.Length == 0)
                    return new Size(targetWidth, targetHeight);

                return choices
                    .OrderBy(s => Math.Abs(s.Width - targetWidth) + Math.Abs(s.Height - targetHeight))
                    .ThenByDescending(s => (long)s.Width * s.Height)
                    .First();
            }

            private void StartPreviewSession()
            {
                try
                {
                    if (_cameraDevice == null || !_textureView.IsAvailable)
                        return;

                    if (!SetupMediaRecorder())
                        return;

                    SurfaceTexture texture = _textureView.SurfaceTexture;
                    if (texture == null)
                        return;

                    texture.SetDefaultBufferSize(_previewSize.Width, _previewSize.Height);
                    _previewSurface?.Release();
                    _previewSurface = new Surface(texture);

                    _previewRequestBuilder = _cameraDevice.CreateCaptureRequest(CameraTemplate.Record);
                    _previewRequestBuilder.AddTarget(_previewSurface);
                    _previewRequestBuilder.AddTarget(_mediaRecorder.Surface);

                    var outputs = new List<Surface> { _previewSurface, _mediaRecorder.Surface };

                    #pragma warning disable CS0618
                    _cameraDevice.CreateCaptureSession(
                        outputs,
                        new VideoCaptureSessionListener(this),
                        _backgroundHandler);
                    #pragma warning restore CS0618
                }
                catch (Exception)
                {
                    FinishWithResult(null);
                }
            }

            private bool SetupMediaRecorder()
            {
                try
                {
                    ReleaseMediaRecorder();

                    Directory.CreateDirectory(_photosDir);
                    string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
                    string fileName = string.Format(
                        CultureInfo.InvariantCulture,
                        "VID_{0}_{1}p_{2}mbps.mp4",
                        timestamp,
                        _targetResolution,
                        _bitrateMbps);
                    _outputPath = Path.Combine(_photosDir, fileName);

#pragma warning disable CA1422
                    _mediaRecorder = Build.VERSION.SdkInt >= BuildVersionCodes.S
                        ? new MediaRecorder(_activity)
                        : new MediaRecorder();
#pragma warning restore CA1422

                    if (_recordAudio)
                    {
                        _mediaRecorder.SetAudioSource(AudioSource.Mic);
                    }

                    _mediaRecorder.SetVideoSource(VideoSource.Surface);
                    _mediaRecorder.SetOutputFormat(OutputFormat.Mpeg4);
                    if (_recordAudio)
                    {
                        _mediaRecorder.SetAudioEncoder(AudioEncoder.Aac);
                        _mediaRecorder.SetAudioEncodingBitRate(128000);
                        _mediaRecorder.SetAudioSamplingRate(44100);
                    }

                    _mediaRecorder.SetVideoEncoder(VideoEncoder.H264);
                    _mediaRecorder.SetVideoSize(_videoSize.Width, _videoSize.Height);
                    _mediaRecorder.SetVideoFrameRate(VideoFrameRate);
                    _mediaRecorder.SetVideoEncodingBitRate(_bitrateMbps * 1_000_000);
                    _mediaRecorder.SetOutputFile(_outputPath);
                    _mediaRecorder.SetOrientationHint(GetVideoOrientationHint());
                    _mediaRecorder.Prepare();
                    return true;
                }
                catch (Exception)
                {
                    ReleaseMediaRecorder();
                    return false;
                }
            }

            private void ReleaseMediaRecorder()
            {
                if (_mediaRecorder == null)
                    return;
                try
                {
                    if (_isRecording)
                        _mediaRecorder.Stop();
                }
                catch (Exception)
                {
                }

                try { _mediaRecorder.Reset(); } catch (Exception) { }
                try { _mediaRecorder.Release(); } catch (Exception) { }
                _mediaRecorder = null;
                _isRecording = false;
            }

            private void ApplyPreviewParameters()
            {
                try
                {
                    if (_captureSession == null || _previewRequestBuilder == null)
                        return;

                    _previewRequestBuilder.Set(
                        CaptureRequest.ControlAfMode,
                        (int)ControlAFMode.ContinuousVideo);
                    _previewRequestBuilder.Set(
                        CaptureRequest.ControlAeTargetFpsRange,
                        new global::Android.Util.Range(VideoFrameRate, VideoFrameRate));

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

            private int GetVideoOrientationHint()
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
                    else if (rotation == SurfaceOrientation.Rotation180)
                    {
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

                ReleaseMediaRecorder();

                try
                {
                    _previewSurface?.Release();
                    _previewSurface = null;
                }
                catch (Exception)
                {
                }
            }

            private void StartBackgroundThread()
            {
                if (_backgroundThread != null)
                    return;
                _backgroundThread = new HandlerThread("aNoteVideoCameraThread");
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

            private static TextView CreateHudPill(Activity context, string text, float density)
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

            private class VideoCameraStateListener : CameraDevice.StateCallback
            {
                private readonly LiveVideoCameraDialog _dialog;

                public VideoCameraStateListener(LiveVideoCameraDialog dialog) => _dialog = dialog;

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

            private class VideoCaptureSessionListener : CameraCaptureSession.StateCallback
            {
                private readonly LiveVideoCameraDialog _dialog;

                public VideoCaptureSessionListener(LiveVideoCameraDialog dialog) => _dialog = dialog;

                public override void OnConfigured(CameraCaptureSession session)
                {
                    if (_dialog._cameraDevice == null)
                        return;
                    _dialog._captureSession = session;
                    _dialog.ApplyPreviewParameters();
                }

                public override void OnConfigureFailed(CameraCaptureSession session)
                {
                    _dialog.FinishWithResult(null);
                }
            }
        }
    }
}
