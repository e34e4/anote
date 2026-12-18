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

        private void ShowBrushOptions()
        {
            var sizeSeek = new SeekBar(this) { Max = 19, Progress = Math.Max(0, _brushSize - 1) };
            var sizeLabel = new TextView(this) { Text = $"Brush size: {_brushSize}" };
            sizeLabel.SetTextColor(Color.White);
            sizeSeek.ProgressChanged += (_, e) =>
            {
                if (!e.FromUser)
                    return;
                _brushSize = e.Progress + 1;
                sizeLabel.Text = $"Brush size: {_brushSize}";
            };

            var colorSpinner = CreateColorSpinner(_brushColorIndex);
            var layout = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            layout.SetPadding(40, 20, 40, 10);
            layout.AddView(sizeLabel);
            layout.AddView(sizeSeek);
            layout.AddView(Label("Color"));
            layout.AddView(colorSpinner);

            new AlertDialog.Builder(this)
                .SetTitle("Brush")
                .SetView(layout)
                .SetPositiveButton("OK", (_, __) =>
                {
                    _brushColorIndex = colorSpinner.SelectedItemPosition;
                    _canvas.BrushSize = _brushSize;
                    _canvas.BrushColor = Palette[_brushColorIndex];
                    EnterMode(ToolMode.Brush);
                    SetApplyCancelEnabled(false);
                })
                .SetNegativeButton("Cancel", (_, __) => { })
                .Show();
        }

        private void ShowTextOptions()
        {
            var input = new EditText(this) { Hint = "Text" };
            input.SetText(_pendingText, TextView.BufferType.Editable);

            string[] fonts = ListFonts();
            var fontSpinner = new Spinner(this);
            fontSpinner.Adapter = new ArrayAdapter(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, fonts);
            int fontIndex = Array.FindIndex(fonts, f => string.Equals(f, _pendingFontLabel, StringComparison.Ordinal));
            if (fontIndex >= 0)
                fontSpinner.SetSelection(fontIndex);

            var colorSpinner = CreateColorSpinner(_brushColorIndex);
            var sizeSeek = new SeekBar(this) { Max = 9, Progress = Math.Max(0, _textSizeStep - 1) };
            var sizeLabel = new TextView(this) { Text = $"Size step: {_textSizeStep}/10" };
            sizeLabel.SetTextColor(Color.White);
            sizeSeek.ProgressChanged += (_, e) =>
            {
                if (!e.FromUser)
                    return;
                _textSizeStep = e.Progress + 1;
                sizeLabel.Text = $"Size step: {_textSizeStep}/10";
            };

            var layout = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            layout.SetPadding(40, 20, 40, 10);
            layout.AddView(Label("Text"));
            layout.AddView(input);
            layout.AddView(Label("Font"));
            layout.AddView(fontSpinner);
            layout.AddView(Label("Color"));
            layout.AddView(colorSpinner);
            layout.AddView(sizeLabel);
            layout.AddView(sizeSeek);

            new AlertDialog.Builder(this)
                .SetTitle("Text")
                .SetView(layout)
                .SetPositiveButton("OK", (_, __) =>
                {
                    _pendingText = input.Text ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(_pendingText))
                    {
                        Toast.MakeText(this, "Enter some text", ToastLength.Short).Show();
                        return;
                    }
                    _pendingFontLabel = fonts[Math.Max(0, fontSpinner.SelectedItemPosition)];
                    _pendingTypeface = ResolveTypeface(_pendingFontLabel);
                    _brushColorIndex = colorSpinner.SelectedItemPosition;
                    EnterMode(ToolMode.Text);
                    _canvas.BeginCenteredPlacement(
                        _pendingText,
                        CurrentTextSizePx(),
                        Palette[_brushColorIndex],
                        _pendingTypeface ?? Typeface.Default);
                    Toast.MakeText(this, "Drag text to move, then Apply", ToastLength.Short).Show();
                })
                .SetNegativeButton("Cancel", (_, __) => { })
                .Show();
        }

        private void ShowEmojiOptions()
        {
            string[] emojis =
            {
                "😀", "😂", "😍", "🤔", "😎", "😭", "🔥", "⭐", "❤️", "👍",
                "🎉", "🚀", "👀", "🙏", "💯", "✨", "📷", "✅", "❌", "➡️",
            };

            var emojiSpinner = new Spinner(this);
            emojiSpinner.Adapter = new ArrayAdapter(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, emojis);
            int emojiIndex = Array.IndexOf(emojis, _pendingEmoji);
            if (emojiIndex >= 0)
                emojiSpinner.SetSelection(emojiIndex);

            var custom = new EditText(this) { Hint = "Or type/paste any emoji" };
            custom.SetText(_pendingEmoji, TextView.BufferType.Editable);

            var sizeSeek = new SeekBar(this) { Max = 9, Progress = Math.Max(0, _emojiSizeStep - 1) };
            var sizeLabel = new TextView(this) { Text = $"Size step: {_emojiSizeStep}/10" };
            sizeLabel.SetTextColor(Color.White);
            sizeSeek.ProgressChanged += (_, e) =>
            {
                if (!e.FromUser)
                    return;
                _emojiSizeStep = e.Progress + 1;
                sizeLabel.Text = $"Size step: {_emojiSizeStep}/10";
            };

            var layout = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            layout.SetPadding(40, 20, 40, 10);
            layout.AddView(Label("Emoji"));
            layout.AddView(emojiSpinner);
            layout.AddView(custom);
            layout.AddView(sizeLabel);
            layout.AddView(sizeSeek);

            new AlertDialog.Builder(this)
                .SetTitle("Emoji")
                .SetView(layout)
                .SetPositiveButton("OK", (_, __) =>
                {
                    string typed = (custom.Text ?? string.Empty).Trim();
                    _pendingEmoji = !string.IsNullOrEmpty(typed)
                        ? typed
                        : emojis[Math.Max(0, emojiSpinner.SelectedItemPosition)];
                    EnterMode(ToolMode.Emoji);
                    _canvas.BeginCenteredPlacement(
                        _pendingEmoji,
                        CurrentEmojiSizePx(),
                        Color.White,
                        Typeface.Default);
                    Toast.MakeText(this, "Drag emoji to move, then Apply", ToastLength.Short).Show();
                })
                .SetNegativeButton("Cancel", (_, __) => { })
                .Show();
        }

        private void ShowArrowOptions()
        {
            var sizeSeek = new SeekBar(this) { Max = 9, Progress = Math.Max(0, _arrowSizeStep - 1) };
            var sizeLabel = new TextView(this) { Text = $"Size step: {_arrowSizeStep}/10" };
            sizeLabel.SetTextColor(Color.White);
            sizeSeek.ProgressChanged += (_, e) =>
            {
                if (!e.FromUser)
                    return;
                _arrowSizeStep = e.Progress + 1;
                sizeLabel.Text = $"Size step: {_arrowSizeStep}/10";
            };

            var colorSpinner = CreateColorSpinner(_arrowColorIndex);
            var layout = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            layout.SetPadding(40, 20, 40, 10);
            layout.AddView(sizeLabel);
            layout.AddView(sizeSeek);
            layout.AddView(Label("Color"));
            layout.AddView(colorSpinner);

            new AlertDialog.Builder(this)
                .SetTitle("Arrow")
                .SetView(layout)
                .SetPositiveButton("OK", (_, __) =>
                {
                    _arrowColorIndex = colorSpinner.SelectedItemPosition;
                    _canvas.ArrowColor = Palette[_arrowColorIndex];
                    _canvas.ArrowStroke = 2f + (_arrowSizeStep * 2f);
                    EnterMode(ToolMode.Arrow);
                    Toast.MakeText(this, "Drag to draw arrow, drag ends to reposition, then Apply", ToastLength.Short).Show();
                })
                .SetNegativeButton("Cancel", (_, __) => { })
                .Show();
        }

        private void ShowConvertDialog()
        {
            string[] formats = { "jpg", "png", "webp" };
            var formatSpinner = new Spinner(this);
            formatSpinner.Adapter = new ArrayAdapter(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, formats);
            string current = _outputFormat.TrimStart('.').ToLowerInvariant();
            int idx = Array.IndexOf(formats, current);
            formatSpinner.SetSelection(idx >= 0 ? idx : 0);

            var qualitySeek = new SeekBar(this) { Max = 100, Progress = _outputQuality };
            var qualityLabel = new TextView(this) { Text = $"Quality: {_outputQuality}%" };
            qualityLabel.SetTextColor(Color.White);
            qualitySeek.ProgressChanged += (_, e) =>
            {
                qualityLabel.Text = $"Quality: {e.Progress}%";
            };

            var layout = new LinearLayout(this) { Orientation = ViewOrientation.Vertical };
            layout.SetPadding(40, 20, 40, 10);
            layout.AddView(Label("Format"));
            layout.AddView(formatSpinner);
            layout.AddView(qualityLabel);
            layout.AddView(qualitySeek);

            new AlertDialog.Builder(this)
                .SetTitle("Convert")
                .SetView(layout)
                .SetPositiveButton("Apply", (_, __) =>
                {
                    _outputFormat = "." + formats[Math.Max(0, formatSpinner.SelectedItemPosition)];
                    _outputQuality = Math.Max(1, qualitySeek.Progress);
                    RefreshHeader();
                    RefreshStatus();
                    Toast.MakeText(this, $"Will save as {_outputFormat} @ {_outputQuality}%", ToastLength.Short).Show();
                })
                .SetNegativeButton("Cancel", (_, __) => { })
                .Show();
        }

        private void ClearExifNow()
        {
            _clearAllExif = true;
            _exifDateTime = DateTime.Now.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture);
            RefreshStatus();
            Toast.MakeText(this, "EXIF will be cleared; datetime set to now on save", ToastLength.Short).Show();
        }

        private void PromptSaveAs()
        {
            string dir = IOPath.GetDirectoryName(_path) ?? string.Empty;
            string baseName = IOPath.GetFileNameWithoutExtension(_path) ?? "image";
            var input = new EditText(this);
            input.SetText(baseName + "_edited" + _outputFormat, TextView.BufferType.Editable);

            new AlertDialog.Builder(this)
                .SetTitle("Save as")
                .SetMessage(dir)
                .SetView(input)
                .SetPositiveButton("Save", (_, __) =>
                {
                    string name = (input.Text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(name))
                    {
                        Toast.MakeText(this, "Name required", ToastLength.Short).Show();
                        return;
                    }
                    if (!name.Contains('.', StringComparison.Ordinal))
                        name += _outputFormat;
                    string target = IOPath.Combine(dir, name);
                    SaveToPath(target, updateCurrentPath: true);
                })
                .SetNegativeButton("Cancel", (_, __) => { })
                .Show();
        }

        private void Save(bool overwrite)
        {
            if (!overwrite)
            {
                PromptSaveAs();
                return;
            }
            SaveToPath(_path, updateCurrentPath: true);
        }

        private void SaveToPath(string targetPath, bool updateCurrentPath)
        {
            try
            {
                if (_bitmap == null)
                {
                    Toast.MakeText(this, "Nothing to save", ToastLength.Short).Show();
                    return;
                }

                string ext = NormalizeExt(IOPath.GetExtension(targetPath));
                if (ext != _outputFormat)
                {
                    // Prefer convert format when user asked to convert.
                    string newPath = IOPath.ChangeExtension(targetPath, _outputFormat);
                    if (!string.Equals(newPath, targetPath, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(targetPath, _path, StringComparison.OrdinalIgnoreCase))
                    {
                        // Overwrite original path but with new extension: write new file and delete old if different.
                        targetPath = newPath;
                    }
                    else if (!string.Equals(IOPath.GetExtension(targetPath), _outputFormat, StringComparison.OrdinalIgnoreCase))
                    {
                        targetPath = IOPath.ChangeExtension(targetPath, _outputFormat);
                    }
                    ext = _outputFormat;
                }

                Bitmap.CompressFormat format = ext switch
                {
                    ".png" => Bitmap.CompressFormat.Png,
                    ".webp" => (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                        ? Bitmap.CompressFormat.WebpLossy
                        : Bitmap.CompressFormat.Webp,
                    _ => Bitmap.CompressFormat.Jpeg,
                };

                string temp = targetPath + ".edit.tmp";
                string targetDir = IOPath.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);

                using (var stream = File.Open(temp, FileMode.Create, FileAccess.Write))
                {
                    int quality = ext == ".png" ? 100 : Math.Clamp(_outputQuality, 1, 100);
                    _bitmap.Compress(format, quality, stream);
                }

                if (File.Exists(targetPath))
                    File.Delete(targetPath);
                File.Move(temp, targetPath);

                // If convert-on-overwrite changed extension, remove old path.
                if (updateCurrentPath
                    && !string.Equals(_path, targetPath, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(_path)
                    && string.Equals(IOPath.GetDirectoryName(_path), IOPath.GetDirectoryName(targetPath), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(IOPath.GetFileNameWithoutExtension(_path), IOPath.GetFileNameWithoutExtension(targetPath), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(_path); } catch { }
                }

                WriteExif(targetPath);

                if (updateCurrentPath)
                    _path = targetPath;

                RefreshHeader();
                Toast.MakeText(this, "Saved", ToastLength.Short).Show();
                SetResult(Result.Ok);
                if (updateCurrentPath && string.Equals(targetPath, _path, StringComparison.OrdinalIgnoreCase))
                {
                    // Keep editor open after save so further edits are possible; only finish on Save overwrite from old UX?
                    // User asked for Save (overwrite) — keep open so Undo still works on memory.
                }
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, ex.Message, ToastLength.Long).Show();
            }
        }

        private void WriteExif(string path)
        {
            try
            {
                if (_clearAllExif)
                {
                    // Re-encode already stripped most EXIF; write a fresh datetime-only EXIF.
                    var exif = new ExifInterface(path);
                    ClearAllExifAttributes(exif);
                    if (!string.IsNullOrEmpty(_exifDateTime))
                    {
                        exif.SetAttribute(ExifInterface.TagDatetime, _exifDateTime);
                        exif.SetAttribute(ExifInterface.TagDatetimeOriginal, _exifDateTime);
                        exif.SetAttribute(ExifInterface.TagDatetimeDigitized, _exifDateTime);
                    }
                    exif.SetAttribute(ExifInterface.TagOrientation, ((int)MediaOrientation.Normal).ToString(CultureInfo.InvariantCulture));
                    exif.SaveAttributes();
                    return;
                }

                if (!string.IsNullOrEmpty(_exifDateTime))
                {
                    var exif = new ExifInterface(path);
                    exif.SetAttribute(ExifInterface.TagDatetime, _exifDateTime);
                    exif.SetAttribute(ExifInterface.TagDatetimeOriginal, _exifDateTime);
                    exif.SetAttribute(ExifInterface.TagOrientation, ((int)MediaOrientation.Normal).ToString(CultureInfo.InvariantCulture));
                    exif.SaveAttributes();
                }
            }
            catch
            {
            }
        }

        private static void ClearAllExifAttributes(ExifInterface exif)
        {
            // Re-encoding already drops most metadata; clear common leftover tags explicitly.
            string[] tags =
            {
                ExifInterface.TagArtist, ExifInterface.TagCopyright, ExifInterface.TagDatetime,
                ExifInterface.TagDatetimeDigitized, ExifInterface.TagDatetimeOriginal,
                ExifInterface.TagGpsAltitude, ExifInterface.TagGpsAltitudeRef,
                ExifInterface.TagGpsDatestamp, ExifInterface.TagGpsLatitude, ExifInterface.TagGpsLatitudeRef,
                ExifInterface.TagGpsLongitude, ExifInterface.TagGpsLongitudeRef,
                ExifInterface.TagGpsProcessingMethod, ExifInterface.TagGpsTimestamp,
                ExifInterface.TagImageDescription, ExifInterface.TagMake, ExifInterface.TagModel,
                ExifInterface.TagSoftware, ExifInterface.TagUserComment, ExifInterface.TagOrientation,
                ExifInterface.TagLensMake, ExifInterface.TagLensModel, ExifInterface.TagFocalLength,
                ExifInterface.TagFNumber, ExifInterface.TagExposureTime, ExifInterface.TagFlash,
                ExifInterface.TagWhiteBalance, ExifInterface.TagSubsecTime, ExifInterface.TagSubsecTimeOriginal,
                ExifInterface.TagSubsecTimeDigitized,
            };

            foreach (string tag in tags)
            {
                try { exif.SetAttribute(tag, null); } catch { }
            }
        }

        private void PushHistory()
        {
            if (_bitmap == null)
                return;
            _undo.Push(_bitmap.Copy(_bitmap.GetConfig() ?? Bitmap.Config.Argb8888, true));
            if (_undo.Count > MaxHistory)
            {
                // Stack enumerates newest → oldest; drop the oldest entry.
                Bitmap[] items = _undo.ToArray();
                try { items[^1]?.Recycle(); } catch { }
                _undo.Clear();
                for (int i = items.Length - 2; i >= 0; i--)
                    _undo.Push(items[i]);
            }
            RecycleStack(_redo);
            UpdateHistoryButtons();
        }

        private void Undo()
        {
            if (_undo.Count == 0 || _bitmap == null)
                return;
            _redo.Push(_bitmap);
            _bitmap = _undo.Pop();
            _canvas.SetBitmap(_bitmap);
            CancelTool();
            RefreshHeader();
            UpdateHistoryButtons();
        }

        private void Redo()
        {
            if (_redo.Count == 0)
                return;
            if (_bitmap != null)
                _undo.Push(_bitmap);
            _bitmap = _redo.Pop();
            _canvas.SetBitmap(_bitmap);
            CancelTool();
            RefreshHeader();
            UpdateHistoryButtons();
        }

        private void ReplaceBitmap(Bitmap next)
        {
            try { _bitmap?.Recycle(); } catch { }
            _bitmap = next;
            _canvas.SetBitmap(_bitmap);
            RefreshHeader();
            RefreshStatus();
            UpdateHistoryButtons();
        }

        private void UpdateHistoryButtons()
        {
            if (_undoBtn != null)
                _undoBtn.Enabled = _undo.Count > 0;
            if (_redoBtn != null)
                _redoBtn.Enabled = _redo.Count > 0;
        }

        private void RefreshHeader()
        {
            if (_headerInfo == null)
                return;

            string sizeText = "?";
            try
            {
                if (File.Exists(_path))
                {
                    long bytes = new FileInfo(_path).Length;
                    sizeText = FormatBytes(bytes);
                }
            }
            catch
            {
            }

            string dims = _bitmap == null ? "" : $"{_bitmap.Width}×{_bitmap.Height}";
            _headerInfo.Text = $"{sizeText}  {dims}\n{_path}";
        }

        private void RefreshStatus()
        {
            if (_status == null)
                return;

            string mode = _mode == ToolMode.None ? "ready" : _mode.ToString().ToLowerInvariant();
            string exif = _clearAllExif
                ? $"clear → {_exifDateTime}"
                : (string.IsNullOrEmpty(_exifDateTime) ? "—" : _exifDateTime);
            _status.Text = $"mode: {mode} · format {_outputFormat} @ {_outputQuality}% · EXIF {exif}";
        }

        private void LoadExifDate()
        {
            try
            {
                var exif = new ExifInterface(_path);
                _exifDateTime = exif.GetAttribute(ExifInterface.TagDatetime) ?? string.Empty;
            }
            catch
            {
                _exifDateTime = string.Empty;
            }
        }

        private TextView Label(string text)
        {
            var tv = new TextView(this) { Text = text, TextSize = 13 };
            tv.SetTextColor(Color.LightGray);
            tv.SetPadding(0, 12, 0, 4);
            return tv;
        }

        private Spinner CreateColorSpinner(int selected)
        {
            string[] names = { "White", "Black", "Red", "Yellow", "Green", "Cyan", "Blue", "Magenta", "Orange", "Gray" };
            var spinner = new Spinner(this);
            spinner.Adapter = new ArrayAdapter(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, names);
            spinner.SetSelection(Math.Clamp(selected, 0, names.Length - 1));
            return spinner;
        }

        private string[] ListFonts()
        {
            var list = new List<string>();
            try
            {
                if (Directory.Exists(AbroFontsDir))
                {
                    foreach (string file in Directory.EnumerateFiles(AbroFontsDir)
                        .Where(f =>
                        {
                            string e = IOPath.GetExtension(f)?.ToLowerInvariant();
                            return e is ".ttf" or ".otf" or ".ttc";
                        })
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(IOPath.GetFileName(file));
                    }
                }
            }
            catch
            {
            }

            if (list.Count == 0)
            {
                list.Add("Default");
                list.Add("Sans Serif");
                list.Add("Serif");
                list.Add("Monospace");
                try
                {
                    const string systemFonts = "/system/fonts";
                    if (Directory.Exists(systemFonts))
                    {
                        foreach (string file in Directory.EnumerateFiles(systemFonts, "*.ttf").Take(30))
                            list.Add("system:" + IOPath.GetFileName(file));
                    }
                }
                catch
                {
                }
            }

            return list.ToArray();
        }

        private Typeface ResolveTypeface(string label)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(label) || label == "Default")
                    return Typeface.Default;
                if (label == "Sans Serif")
                    return Typeface.SansSerif;
                if (label == "Serif")
                    return Typeface.Serif;
                if (label == "Monospace")
                    return Typeface.Monospace;

                if (label.StartsWith("system:", StringComparison.Ordinal))
                {
                    string path = IOPath.Combine("/system/fonts", label.Substring("system:".Length));
                    if (File.Exists(path))
                        return Typeface.CreateFromFile(path);
                }

                string abroPath = IOPath.Combine(AbroFontsDir, label);
                if (File.Exists(abroPath))
                    return Typeface.CreateFromFile(abroPath);
            }
            catch
            {
            }
            return Typeface.Default;
        }

        private static string NormalizeExt(string ext)
        {
            ext = (ext ?? ".jpg").ToLowerInvariant();
            return ext switch
            {
                ".jpeg" => ".jpg",
                ".jpg" or ".png" or ".webp" => ext,
                _ => ".jpg",
            };
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024)
                return kb.ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            double mb = kb / 1024.0;
            return mb.ToString("0.##", CultureInfo.InvariantCulture) + " MB";
        }

        private static void RecycleStack(Stack<Bitmap> stack)
        {
            while (stack.Count > 0)
            {
                try { stack.Pop()?.Recycle(); } catch { }
            }
        }

        private static Bitmap BoxBlur(Bitmap source, int radius)
        {
            radius = Math.Clamp(radius, 1, 25);
            int w = source.Width;
            int h = source.Height;
            int[] pix = new int[w * h];
            source.GetPixels(pix, 0, w, 0, 0, w, h);
            int[] temp = new int[w * h];

            int div = radius + radius + 1;
            for (int y = 0; y < h; y++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int p = pix[y * w + Math.Clamp(i, 0, w - 1)];
                    a += (p >> 24) & 0xff;
                    r += (p >> 16) & 0xff;
                    g += (p >> 8) & 0xff;
                    b += p & 0xff;
                }
                for (int x = 0; x < w; x++)
                {
                    temp[y * w + x] =
                        ((a / div) << 24) |
                        ((r / div) << 16) |
                        ((g / div) << 8) |
                        (b / div);
                    int p1 = pix[y * w + Math.Clamp(x - radius, 0, w - 1)];
                    int p2 = pix[y * w + Math.Clamp(x + radius + 1, 0, w - 1)];
                    a += ((p2 >> 24) & 0xff) - ((p1 >> 24) & 0xff);
                    r += ((p2 >> 16) & 0xff) - ((p1 >> 16) & 0xff);
                    g += ((p2 >> 8) & 0xff) - ((p1 >> 8) & 0xff);
                    b += (p2 & 0xff) - (p1 & 0xff);
                }
            }

            for (int x = 0; x < w; x++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int i = -radius; i <= radius; i++)
                {
                    int p = temp[Math.Clamp(i, 0, h - 1) * w + x];
                    a += (p >> 24) & 0xff;
                    r += (p >> 16) & 0xff;
                    g += (p >> 8) & 0xff;
                    b += p & 0xff;
                }
                for (int y = 0; y < h; y++)
                {
                    pix[y * w + x] =
                        ((a / div) << 24) |
                        ((r / div) << 16) |
                        ((g / div) << 8) |
                        (b / div);
                    int p1 = temp[Math.Clamp(y - radius, 0, h - 1) * w + x];
                    int p2 = temp[Math.Clamp(y + radius + 1, 0, h - 1) * w + x];
                    a += ((p2 >> 24) & 0xff) - ((p1 >> 24) & 0xff);
                    r += ((p2 >> 16) & 0xff) - ((p1 >> 16) & 0xff);
                    g += ((p2 >> 8) & 0xff) - ((p1 >> 8) & 0xff);
                    b += (p2 & 0xff) - (p1 & 0xff);
                }
            }

            Bitmap result = Bitmap.CreateBitmap(w, h, Bitmap.Config.Argb8888);
            result.SetPixels(pix, 0, w, 0, 0, w, h);
            return result;
        }

        public static Intent CreateIntent(Context context, string path, bool floating = false)
        {
            var intent = new Intent(context, typeof(ImageEditorActivity));
            intent.PutExtra(ExtraPath, path);
            intent.PutExtra(ExtraFloating, floating);
            return intent;
        }
    }
}
