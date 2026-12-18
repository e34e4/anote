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

        private CameraPhotoModel SaveEncodedBitmap(
            Bitmap bitmap,
            string format,
            int quality,
            bool autoSaveToGallery)
        {
            string normalizedFormat = NormalizeFormat(format);
            int clampedQuality = Math.Clamp(quality, 1, 100);
            string ext = "." + normalizedFormat;

            string dir = GetPhotosDirectory();
            Directory.CreateDirectory(dir);

            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string fileName = string.Format(
                CultureInfo.InvariantCulture,
                "IMG_{0}_q{1}{2}",
                timestamp,
                clampedQuality,
                ext);
            string fullPath = Path.Combine(dir, fileName);

            Bitmap targetBitmap = bitmap;
            Bitmap scaledPngBitmap = null;
            try
            {
                // For PNG (which is lossless in Bitmap.Compress), if the user explicitly lowers the
                // quality percentage below 100%, we scale resolution proportionally so the file size
                // reflects the requested quality percentage while keeping lossless PNG encoding.
                if (normalizedFormat == "png" && clampedQuality < 100 && bitmap.Width > 64 && bitmap.Height > 64)
                {
                    double scale = Math.Max(0.2, clampedQuality / 100.0);
                    int nw = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
                    int nh = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
                    if (nw != bitmap.Width || nh != bitmap.Height)
                    {
                        scaledPngBitmap = Bitmap.CreateScaledBitmap(bitmap, nw, nh, true);
                        if (scaledPngBitmap != null)
                            targetBitmap = scaledPngBitmap;
                    }
                }

                Bitmap.CompressFormat compressFormat = GetCompressFormat(normalizedFormat, clampedQuality);
                using (FileStream fs = File.Create(fullPath))
                {
                    targetBitmap.Compress(compressFormat, clampedQuality, fs);
                }

                string publicPath = null;
                if (autoSaveToGallery)
                {
                    publicPath = WriteFileToPublicGallery(fullPath, fileName);
                }

                var info = new FileInfo(fullPath);
                return new CameraPhotoModel
                {
                    FileName = fileName,
                    FilePath = fullPath,
                    Format = normalizedFormat,
                    Quality = clampedQuality,
                    Width = targetBitmap.Width,
                    Height = targetBitmap.Height,
                    SizeBytes = info.Exists ? info.Length : 0,
                    CreatedAtUtc = DateTime.UtcNow,
                    PublicGalleryPath = publicPath,
                };
            }
            finally
            {
                scaledPngBitmap?.Recycle();
            }
        }

        private string WriteFileToPublicGallery(string sourcePath, string displayName)
        {
            try
            {
                string publicDir = AnotePaths.Pic;
                Directory.CreateDirectory(publicDir);
                string target = Path.Combine(publicDir, displayName);
                File.Copy(sourcePath, target, overwrite: true);
                return target;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Bitmap.CompressFormat GetCompressFormat(string format, int quality)
        {
            switch (format)
            {
                case "png":
                    return Bitmap.CompressFormat.Png;
                case "webp":
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                    {
                        return quality >= 100
                            ? Bitmap.CompressFormat.WebpLossless
                            : Bitmap.CompressFormat.WebpLossy;
                    }
                    #pragma warning disable CS0618
                    return Bitmap.CompressFormat.Webp;
                    #pragma warning restore CS0618
                default:
                    return Bitmap.CompressFormat.Jpeg;
            }
        }

        private static string GetMimeTypeForExtension(string ext)
        {
            switch (ext?.ToLowerInvariant())
            {
                case ".png":
                    return "image/png";
                case ".webp":
                    return "image/webp";
                case ".mp4":
                    return "video/mp4";
                default:
                    return "image/jpeg";
            }
        }

        private static string NormalizeVideoResolution(string resolution)
        {
            string res = (resolution ?? "720").Trim();
            return res == "1080" ? "1080" : "720";
        }

        private static int NormalizeVideoBitrateMbps(int bitrateMbps)
        {
            return bitrateMbps switch
            {
                1 => 1,
                4 => 4,
                8 => 8,
                _ => 2,
            };
        }

        private static int ParseVideoBitrateFromFileName(string fileName)
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(fileName);
                int idx = name.LastIndexOf("_", StringComparison.Ordinal);
                if (idx >= 0 && idx + 1 < name.Length)
                {
                    string tail = name.Substring(idx + 1);
                    if (tail.EndsWith("mbps", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(tail.Substring(0, tail.Length - 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mbps))
                    {
                        return NormalizeVideoBitrateMbps(mbps);
                    }
                }
            }
            catch (Exception)
            {
            }

            return 2;
        }

        private static void TryReadVideoDimensions(string filePath, out int width, out int height)
        {
            width = 0;
            height = 0;
            MediaMetadataRetriever retriever = null;
            try
            {
                retriever = new MediaMetadataRetriever();
                retriever.SetDataSource(filePath);
                string w = retriever.ExtractMetadata(MetadataKey.VideoWidth);
                string h = retriever.ExtractMetadata(MetadataKey.VideoHeight);
                if (int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedW))
                    width = parsedW;
                if (int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedH))
                    height = parsedH;
            }
            catch (Exception)
            {
            }
            finally
            {
                try { retriever?.Release(); } catch (Exception) { }
            }
        }

        private static string BuildVideoThumbnailDataUrl(string filePath, int maxDimension)
        {
            MediaMetadataRetriever retriever = null;
            Bitmap frame = null;
            Bitmap scaled = null;
            try
            {
                retriever = new MediaMetadataRetriever();
                retriever.SetDataSource(filePath);
                frame = retriever.GetFrameAtTime(0, Option.ClosestSync);
                if (frame == null)
                    return null;

                int w = frame.Width;
                int h = frame.Height;
                Bitmap target = frame;
                if (Math.Max(w, h) > maxDimension && w > 0 && h > 0)
                {
                    float ratio = (float)maxDimension / Math.Max(w, h);
                    int nw = Math.Max(1, (int)(w * ratio));
                    int nh = Math.Max(1, (int)(h * ratio));
                    scaled = Bitmap.CreateScaledBitmap(frame, nw, nh, true);
                    target = scaled ?? frame;
                }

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
                frame?.Recycle();
                try { retriever?.Release(); } catch (Exception) { }
            }
        }

        private CameraPhotoModel BuildVideoModelFromFile(string fullPath, int bitrateMbps, bool autoSaveToGallery)
        {
            TryReadVideoDimensions(fullPath, out int width, out int height);
            string fileName = Path.GetFileName(fullPath);
            string publicPath = null;
            if (autoSaveToGallery)
                publicPath = WriteFileToPublicVideoGallery(fullPath, fileName);

            var info = new FileInfo(fullPath);
            return new CameraPhotoModel
            {
                FileName = fileName,
                FilePath = fullPath,
                Format = "mp4",
                Quality = bitrateMbps,
                Width = width,
                Height = height,
                SizeBytes = info.Exists ? info.Length : 0,
                CreatedAtUtc = DateTime.UtcNow,
                PublicGalleryPath = publicPath,
            };
        }

        private string WriteFileToPublicVideoGallery(string sourcePath, string displayName)
        {
            try
            {
                string publicDir = AnotePaths.Pic;
                Directory.CreateDirectory(publicDir);
                string target = Path.Combine(publicDir, displayName);
                File.Copy(sourcePath, target, overwrite: true);
                return target;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static string NormalizeFormat(string format)
        {
            string lower = (format ?? "jpg").Trim().TrimStart('.').ToLowerInvariant();
            if (lower == "png")
                return "png";
            if (lower == "webp")
                return "webp";
            return "jpg";
        }

        private static int ParseQualityFromFileName(string fileName)
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(fileName);
                int idx = name.LastIndexOf("_q", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx + 2 < name.Length)
                {
                    if (int.TryParse(name.Substring(idx + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int q))
                        return Math.Clamp(q, 1, 100);
                }
            }
            catch (Exception)
            {
            }
            return 90;
        }

        private static Bitmap DecodeBitmapWithExifRotation(byte[] bytes, int fallbackRotationDegrees, bool mirrorHorizontal)
        {
            Bitmap decoded = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length);
            if (decoded == null)
                return null;

            int rotation = fallbackRotationDegrees;
            bool flipH = mirrorHorizontal;

            try
            {
                using (var ms = new MemoryStream(bytes))
                {
                    var exif = new ExifInterface(ms);
                    int orientation = exif.GetAttributeInt(ExifInterface.TagOrientation, (int)global::Android.Media.Orientation.Undefined);
                    switch (orientation)
                    {
                        case (int)global::Android.Media.Orientation.Normal:
                            // If the camera HAL already rotated the pixel data to upright and wrote
                            // Orientation=Normal, only apply fallbackRotationDegrees if the pixel
                            // dimensions are still unrotated (landscape buffer when upright is portrait).
                            if ((fallbackRotationDegrees == 90 || fallbackRotationDegrees == 270) && decoded.Width > decoded.Height)
                                rotation = fallbackRotationDegrees;
                            else
                                rotation = 0;
                            break;
                        case (int)global::Android.Media.Orientation.Rotate90:
                            rotation = 90;
                            break;
                        case (int)global::Android.Media.Orientation.Rotate180:
                            rotation = 180;
                            break;
                        case (int)global::Android.Media.Orientation.Rotate270:
                            rotation = 270;
                            break;
                        case (int)global::Android.Media.Orientation.FlipHorizontal:
                            rotation = 0;
                            flipH = true;
                            break;
                    }
                }
            }
            catch (Exception)
            {
            }

            if (rotation == 0 && !flipH)
                return decoded;

            var matrix = new Matrix();
            if (rotation != 0)
                matrix.PostRotate(rotation);
            if (flipH)
                matrix.PostScale(-1f, 1f);

            Bitmap rotated = Bitmap.CreateBitmap(decoded, 0, 0, decoded.Width, decoded.Height, matrix, true);
            if (!ReferenceEquals(rotated, decoded))
                decoded.Recycle();
            return rotated;
        }

        private string GetPhotosDirectory()
        {
            string baseDir = ContextCompat.GetNoBackupFilesDir(_appContext.Context).AbsolutePath;
            return Path.Combine(baseDir, PhotosFolderName);
        }

        private static string GetPublicGalleryDirectory() => AnotePaths.Pic;

        private static bool IsPublicPicDirectory(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return false;
            try
            {
                string pic = Path.GetFullPath(AnotePaths.Pic.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string normalized = Path.GetFullPath(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                return string.Equals(normalized, pic, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private string ResolvePhotoPath(string fileName)
        {
            string safeName = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(safeName))
                return null;

            string privatePath = Path.Combine(GetPhotosDirectory(), safeName);
            if (File.Exists(privatePath))
                return privatePath;

            string publicDir = GetPublicGalleryDirectory();
            if (!string.IsNullOrEmpty(publicDir))
            {
                string publicPath = Path.Combine(publicDir, safeName);
                if (File.Exists(publicPath))
                    return publicPath;
            }

            return null;
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = name.Where(c => !invalid.Contains(c)).ToArray();
            return new string(chars).Trim();
        }

        private static bool CanUseMlKitForLiveScan(Context context)
        {
            try
            {
                MainApplication.EnsureMlKitInitialized(context);
                using IBarcodeScanner scanner = MlKitBarcodeScanning.GetClient(
                    new BarcodeScannerOptions.Builder()
                        .SetBarcodeFormats(Barcode.FormatAllFormats)
                        .Build());
                return scanner != null;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
