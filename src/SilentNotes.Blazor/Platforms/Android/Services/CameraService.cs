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
    /// <summary>
    /// Android implementation of <see cref="ICameraService"/> with a live Camera2 viewfinder
    /// dialog, front/back lens switching, flash/torch modes, digital zoom, system camera fallback,
    /// and photo encoding in JPG, PNG, or WEBP with configurable quality (1..100%).
    /// </summary>
    internal partial class CameraService : ICameraService
    {
        private const string PhotosFolderName = "photos";
        private const string ShareFolder = "clipboard";

        private readonly IAppContextService _appContext;
        private readonly IActivityResultAwaiter _activityResultAwaiter;
        private readonly IQrService _qrService;
        private readonly IQrHistoryService _qrHistoryService;

        public CameraService(
            IAppContextService appContextService,
            IActivityResultAwaiter activityResultAwaiter,
            IQrService qrService = null,
            IQrHistoryService qrHistoryService = null)
        {
            _appContext = appContextService;
            _activityResultAwaiter = activityResultAwaiter;
            _qrService = qrService;
            _qrHistoryService = qrHistoryService;
        }

        /// <inheritdoc/>
        public bool IsSupported => true;

        /// <inheritdoc/>
        public bool HasPermission
        {
            get
            {
                Context context = _appContext.Context;
                return (context != null)
                    && (ContextCompat.CheckSelfPermission(context, global::Android.Manifest.Permission.Camera) == Permission.Granted);
            }
        }

        /// <inheritdoc/>
        public async Task<bool> RequestPermissionAsync()
        {
            try
            {
                if (HasPermission)
                    return true;
                PermissionStatus status = await MainThread.InvokeOnMainThreadAsync(
                    () => Permissions.RequestAsync<Permissions.Camera>());
                return status == PermissionStatus.Granted;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <inheritdoc/>
        public async Task<CameraPhotoModel> CapturePhotoAsync(
            string format,
            int quality,
            bool useFrontCamera,
            string flashMode,
            bool autoSaveToGallery)
        {
            if (!HasPermission && !await RequestPermissionAsync())
                return null;

            Activity activity = _appContext.RootActivity;
            if (activity == null)
                return null;

            string normalizedFormat = NormalizeFormat(format);
            int clampedQuality = Math.Clamp(quality, 1, 100);

            var tcs = new TaskCompletionSource<CapturedRawResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                try
                {
                    var dialog = new LiveCameraDialog(
                        activity,
                        normalizedFormat,
                        clampedQuality,
                        useFrontCamera,
                        flashMode,
                        _qrService,
                        _qrHistoryService,
                        tcs);
                    dialog.Show();
                }
                catch (Exception)
                {
                    tcs.TrySetResult(null);
                }
            });

            CapturedRawResult raw = await tcs.Task;
            if (raw == null)
                return null;

            if (raw.UseSystemCameraFallback)
            {
                return await CaptureWithSystemCameraAsync(raw.Format, raw.Quality, autoSaveToGallery);
            }

            if (raw.Bitmap == null && (raw.JpegBytes == null || raw.JpegBytes.Length == 0))
                return null;

            return await Task.Run(() =>
            {
                Bitmap bitmap = raw.Bitmap;
                try
                {
                    if (bitmap == null && raw.JpegBytes != null)
                    {
                        bitmap = DecodeBitmapWithExifRotation(raw.JpegBytes, raw.RotationDegrees, raw.MirrorHorizontal);
                    }
                    if (bitmap == null)
                        return null;

                    return SaveEncodedBitmap(bitmap, raw.Format, raw.Quality, autoSaveToGallery);
                }
                finally
                {
                    bitmap?.Recycle();
                }
            });
        }

        private bool HasAudioPermission
        {
            get
            {
                Context context = _appContext.Context;
                return (context != null)
                    && (ContextCompat.CheckSelfPermission(context, global::Android.Manifest.Permission.RecordAudio) == Permission.Granted);
            }
        }

        private async Task<bool> RequestAudioPermissionAsync()
        {
            try
            {
                if (HasAudioPermission)
                    return true;
                PermissionStatus status = await MainThread.InvokeOnMainThreadAsync(
                    () => Permissions.RequestAsync<Permissions.Microphone>());
                return status == PermissionStatus.Granted;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <inheritdoc/>
        public async Task<CameraPhotoModel> RecordVideoAsync(
            string resolution,
            int bitrateMbps,
            bool useFrontCamera,
            string flashMode,
            bool recordAudio,
            bool autoSaveToGallery)
        {
            if (!HasPermission && !await RequestPermissionAsync())
                return null;

            bool includeAudio = recordAudio;
            if (includeAudio && !HasAudioPermission)
                includeAudio = await RequestAudioPermissionAsync();

            Activity activity = _appContext.RootActivity;
            if (activity == null)
                return null;

            string normalizedResolution = NormalizeVideoResolution(resolution);
            int clampedBitrate = NormalizeVideoBitrateMbps(bitrateMbps);
            string photosDir = GetPhotosDirectory();
            Directory.CreateDirectory(photosDir);

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                try
                {
                    var dialog = new LiveVideoCameraDialog(
                        activity,
                        photosDir,
                        normalizedResolution,
                        clampedBitrate,
                        useFrontCamera,
                        flashMode,
                        includeAudio,
                        tcs);
                    dialog.Show();
                }
                catch (Exception)
                {
                    tcs.TrySetResult(null);
                }
            });

            string savedPath = await tcs.Task;
            if (string.IsNullOrEmpty(savedPath) || !File.Exists(savedPath))
                return null;

            return await Task.Run(() => BuildVideoModelFromFile(savedPath, clampedBitrate, autoSaveToGallery));
        }

        /// <inheritdoc/>
        public async Task<CameraPhotoModel> CaptureWithSystemCameraAsync(
            string format,
            int quality,
            bool autoSaveToGallery)
        {
            if (!HasPermission && !await RequestPermissionAsync())
                return null;

            Activity activity = _appContext.RootActivity;
            Context context = _appContext.Context;
            if (activity == null || context == null || _activityResultAwaiter == null)
                return null;

            string normalizedFormat = NormalizeFormat(format);
            int clampedQuality = Math.Clamp(quality, 1, 100);

            var shareDir = new Java.IO.File(context.CacheDir, ShareFolder);
            shareDir.Mkdirs();
            var tempCaptureFile = new Java.IO.File(shareDir, "cam_capture_" + Guid.NewGuid().ToString("N") + ".jpg");

            try
            {
                global::Android.Net.Uri captureUri = AndroidX.Core.Content.FileProvider.GetUriForFile(
                    context, context.PackageName + ".fileprovider", tempCaptureFile);

                var captureIntent = new Intent(MediaStore.ActionImageCapture);
                captureIntent.PutExtra(MediaStore.ExtraOutput, captureUri);
                captureIntent.AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);

                ActivityResult result = await _activityResultAwaiter.StartActivityAndWaitForResult(activity, captureIntent);
                if (result == null || result.ResultCode != Result.Ok)
                    return null;

                return await Task.Run(() =>
                {
                    Bitmap bitmap = null;
                    try
                    {
                        if (tempCaptureFile.Exists() && tempCaptureFile.Length() > 0)
                        {
                            byte[] rawBytes = File.ReadAllBytes(tempCaptureFile.AbsolutePath);
                            bitmap = DecodeBitmapWithExifRotation(rawBytes, 0, false);
                        }
                        else if (result.Data?.Extras != null)
                        {
                            #pragma warning disable CS0618
                            bitmap = result.Data.Extras.Get("data") as Bitmap;
                            #pragma warning restore CS0618
                        }

                        if (bitmap == null)
                            return null;

                        return SaveEncodedBitmap(bitmap, normalizedFormat, clampedQuality, autoSaveToGallery);
                    }
                    finally
                    {
                        bitmap?.Recycle();
                    }
                });
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                try
                {
                    if (tempCaptureFile.Exists())
                        tempCaptureFile.Delete();
                }
                catch (Exception)
                {
                }
            }
        }

        /// <inheritdoc/>
        public Task<CameraPhotoModel> ConvertExistingImageAsync(
            byte[] imageBytes,
            string format,
            int quality,
            bool autoSaveToGallery)
        {
            return Task.Run(() =>
            {
                if (imageBytes == null || imageBytes.Length == 0)
                    return null;

                Bitmap bitmap = null;
                try
                {
                    bitmap = DecodeBitmapWithExifRotation(imageBytes, 0, false);
                    if (bitmap == null)
                        return null;

                    return SaveEncodedBitmap(
                        bitmap,
                        NormalizeFormat(format),
                        Math.Clamp(quality, 1, 100),
                        autoSaveToGallery);
                }
                catch (Exception)
                {
                    return null;
                }
                finally
                {
                    bitmap?.Recycle();
                }
            });
        }

        /// <inheritdoc/>
        public IReadOnlyList<CameraPhotoModel> GetPhotos()
        {
            var result = new List<CameraPhotoModel>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // Prefer private app photos, then fill in older captures from the public gallery.
                AddPhotosFromDirectory(GetPhotosDirectory(), result, seenNames);
                AddPhotosFromDirectory(GetPublicGalleryDirectory(), result, seenNames);
            }
            catch (Exception)
            {
            }

            return result
                .OrderByDescending(p => p.CreatedAtUtc)
                .ThenByDescending(p => p.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void AddPhotosFromDirectory(
            string dir,
            List<CameraPhotoModel> result,
            HashSet<string> seenNames)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            var supportedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".jpg", ".jpeg", ".png", ".webp", ".mp4",
            };

            foreach (string filePath in Directory.EnumerateFiles(dir))
            {
                string ext = Path.GetExtension(filePath);
                if (!supportedExts.Contains(ext))
                    continue;

                var info = new FileInfo(filePath);
                if (!seenNames.Add(info.Name))
                    continue;

                string fmt = ext.TrimStart('.').ToLowerInvariant();
                if (fmt == "jpeg")
                    fmt = "jpg";

                int width = 0;
                int height = 0;
                int quality = ParseQualityFromFileName(info.Name);

                if (fmt == "mp4")
                {
                    quality = ParseVideoBitrateFromFileName(info.Name);
                    TryReadVideoDimensions(filePath, out width, out height);
                }
                else
                {
                    var options = new BitmapFactory.Options { InJustDecodeBounds = true };
                    BitmapFactory.DecodeFile(filePath, options);
                    width = Math.Max(0, options.OutWidth);
                    height = Math.Max(0, options.OutHeight);
                }

                DateTime createdAtUtc = info.LastWriteTimeUtc > info.CreationTimeUtc
                    ? info.LastWriteTimeUtc
                    : info.CreationTimeUtc;

                result.Add(new CameraPhotoModel
                {
                    FileName = info.Name,
                    FilePath = filePath,
                    Format = fmt,
                    Quality = quality,
                    Width = width,
                    Height = height,
                    SizeBytes = info.Length,
                    CreatedAtUtc = createdAtUtc,
                    PublicGalleryPath = IsPublicPicDirectory(dir)
                        ? filePath
                        : null,
                });
            }
        }

        /// <inheritdoc/>
        public Task<string> GetPhotoPreviewDataUrlAsync(string fileName, int maxDimension = 360)
        {
            return Task.Run(() =>
            {
                Bitmap full = null;
                Bitmap scaled = null;
                try
                {
                    string path = ResolvePhotoPath(fileName);
                    if (path == null)
                        return null;

                    if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                        return BuildVideoThumbnailDataUrl(path, maxDimension);

                    var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
                    BitmapFactory.DecodeFile(path, bounds);
                    int sample = 1;
                    int maxSide = Math.Max(bounds.OutWidth, bounds.OutHeight);
                    while (maxSide / (sample * 2) >= maxDimension)
                        sample *= 2;

                    var decodeOpts = new BitmapFactory.Options { InSampleSize = sample };
                    full = BitmapFactory.DecodeFile(path, decodeOpts);
                    if (full == null)
                        return null;

                    int w = full.Width;
                    int h = full.Height;
                    if (Math.Max(w, h) > maxDimension && w > 0 && h > 0)
                    {
                        float ratio = (float)maxDimension / Math.Max(w, h);
                        int nw = Math.Max(1, (int)(w * ratio));
                        int nh = Math.Max(1, (int)(h * ratio));
                        scaled = Bitmap.CreateScaledBitmap(full, nw, nh, true);
                    }

                    Bitmap target = scaled ?? full;
                    using (var ms = new MemoryStream())
                    {
                        target.Compress(Bitmap.CompressFormat.Jpeg, 80, ms);
                        return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
                    }
                }
                catch (Exception)
                {
                    return null;
                }
                finally
                {
                    scaled?.Recycle();
                    full?.Recycle();
                }
            });
        }

        /// <inheritdoc/>
        public string GetPhotoFilePath(string fileName)
        {
            return ResolvePhotoPath(fileName);
        }

        private static List<string> GetSiblingPhotoPaths(string path)
        {
            var result = new List<string>();
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    return result;

                foreach (string file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    string ext = Path.GetExtension(file)?.ToLowerInvariant();
                    if (ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".heic")
                        result.Add(file);
                }
            }
            catch (Exception)
            {
            }

            return result;
        }

        /// <inheritdoc/>
        public Task<bool> OpenPhotoAsync(string fileName)
        {
            return Task.Run(() =>
            {
                try
                {
                    string sourcePath = ResolvePhotoPath(fileName);
                    if (sourcePath == null)
                        return false;

                    string ext = Path.GetExtension(fileName);
                    if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            SilentNotes.VideoPlayerActivity.Start(
                                _appContext.Context,
                                sourcePath,
                                Path.GetFileNameWithoutExtension(fileName));
                        });
                        return true;
                    }

                    Context context = _appContext.Context;
                    List<string> gallery = GetSiblingPhotoPaths(sourcePath);
                    int index = gallery.FindIndex(p => string.Equals(p, sourcePath, StringComparison.OrdinalIgnoreCase));
                    if (index < 0)
                    {
                        gallery.Add(sourcePath);
                        index = gallery.Count - 1;
                    }

                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        SilentNotes.ImageViewerActivity.Start(
                            context,
                            sourcePath,
                            Path.GetFileNameWithoutExtension(fileName),
                            gallery,
                            index);
                    });
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            });
        }

        /// <inheritdoc/>
        public Task<string> SaveToPublicGalleryAsync(string fileName)
        {
            return Task.Run(() =>
            {
                try
                {
                    string sourcePath = ResolvePhotoPath(fileName);
                    if (sourcePath == null)
                        return null;

                    string ext = Path.GetExtension(fileName);
                    if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                        return WriteFileToPublicVideoGallery(sourcePath, Path.GetFileName(fileName));
                    return WriteFileToPublicGallery(sourcePath, Path.GetFileName(fileName));
                }
                catch (Exception)
                {
                    return null;
                }
            });
        }

        /// <inheritdoc/>
        public Task<bool> SharePhotoAsync(string fileName)
        {
            return Task.Run(() =>
            {
                try
                {
                    string sourcePath = ResolvePhotoPath(fileName);
                    if (sourcePath == null)
                        return false;

                    Context context = _appContext.Context;
                    var shareDir = new Java.IO.File(context.CacheDir, ShareFolder);
                    shareDir.Mkdirs();
                    var shareFile = new Java.IO.File(shareDir, Path.GetFileName(fileName));
                    File.Copy(sourcePath, shareFile.AbsolutePath, overwrite: true);

                    global::Android.Net.Uri uri = AndroidX.Core.Content.FileProvider.GetUriForFile(
                        context, context.PackageName + ".fileprovider", shareFile);

                    string mime = GetMimeTypeForExtension(Path.GetExtension(fileName));
                    var shareIntent = new Intent(Intent.ActionSend);
                    shareIntent.SetType(mime);
                    shareIntent.PutExtra(Intent.ExtraStream, uri);
                    shareIntent.AddFlags(ActivityFlags.GrantReadUriPermission);

                    Intent chooser = Intent.CreateChooser(shareIntent, Path.GetFileName(fileName));
                    chooser.AddFlags(ActivityFlags.NewTask);
                    context.StartActivity(chooser);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            });
        }

        /// <inheritdoc/>
        public bool RenamePhoto(string fileName, string newNameWithoutExtension)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(newNameWithoutExtension))
                    return false;

                string sourcePath = ResolvePhotoPath(fileName);
                if (sourcePath == null)
                    return false;

                string dir = Path.GetDirectoryName(sourcePath) ?? GetPhotosDirectory();
                string ext = Path.GetExtension(fileName);
                string sanitized = SanitizeFileName(newNameWithoutExtension.Trim());
                if (string.IsNullOrEmpty(sanitized))
                    return false;

                string targetPath = Path.Combine(dir, sanitized + ext);
                if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (File.Exists(targetPath))
                    return false;

                File.Move(sourcePath, targetPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <inheritdoc/>
        public bool DeletePhoto(string fileName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileName))
                    return false;

                string path = ResolvePhotoPath(fileName);
                if (path == null)
                    return false;

                File.Delete(path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
