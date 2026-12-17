// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace SilentNotes.ViewModels
{
    /// <summary>
    /// View model for the Camera tab supporting photo capture and conversion with selectable
    /// format (JPG, PNG, WEBP) and compression quality percentage (1-100%).
    /// </summary>
    public class CameraViewModel : ViewModelBase
    {
        private readonly ICameraService _cameraService;
        private readonly IImageEditorService _imageEditorService;
        private readonly IDocumentCropService _documentCropService;
        private readonly ISettingsService _settingsService;
        private readonly IFilePickerService _filePickerService;
        private readonly ILanguageService _languageService;
        private readonly IFeedbackService _feedbackService;
        private readonly IOcrService _ocrService;
        private readonly IClipboardService _clipboardService;
        private readonly IRepositoryStorageService _repositoryService;
        private readonly IMessengerService _messengerService;

        private SettingsModel _settings;
        private List<CameraPhotoItemViewModel> _photos = new List<CameraPhotoItemViewModel>();
        private int _reloadVersion;
        private CancellationTokenSource _delayedRefreshCts;
        private string _filter;
        private string _renamingFileName;
        private string _draftNewName;
        private bool _isBusy;
        private bool _isOcrVisible;
        private bool _isOcrBusy;
        private string _ocrText;

        public CameraViewModel(
            ICameraService cameraService,
            ISettingsService settingsService,
            IFilePickerService filePickerService,
            ILanguageService languageService,
            IFeedbackService feedbackService,
            IImageEditorService imageEditorService = null,
            IDocumentCropService documentCropService = null,
            IOcrService ocrService = null,
            IClipboardService clipboardService = null,
            IRepositoryStorageService repositoryService = null,
            IMessengerService messengerService = null)
        {
            _cameraService = cameraService;
            _settingsService = settingsService;
            _filePickerService = filePickerService;
            _languageService = languageService;
            _feedbackService = feedbackService;
            _imageEditorService = imageEditorService;
            _documentCropService = documentCropService;
            _ocrService = ocrService;
            _clipboardService = clipboardService;
            _repositoryService = repositoryService;
            _messengerService = messengerService;

            _settings = _settingsService.LoadSettingsOrDefault();

            GrantPermissionCommand = new AsyncRelayCommand(GrantPermissionAsync);
            RefreshCommand = new RelayCommand(() => Reload(clearThumbnails: true));
            TakePhotoCommand = new AsyncRelayCommand(TakePhotoAsync);
            RecordVideoCommand = new AsyncRelayCommand(RecordVideoAsync);
            TakeSystemPhotoCommand = new AsyncRelayCommand(TakeSystemPhotoAsync);
            ConvertImageCommand = new AsyncRelayCommand(ConvertImageAsync);
            SelectFormatCommand = new RelayCommand<string>(SelectFormat);
            SelectQualityPresetCommand = new RelayCommand<int>(SelectQualityPreset);
            ToggleLensCommand = new RelayCommand(() => UseFrontLens = !UseFrontLens);
            CycleFlashModeCommand = new RelayCommand(CycleFlashMode);

            OpenPhotoCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(OpenPhotoAsync);
            ReencodePhotoCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(ReencodePhotoAsync);
            SaveToGalleryCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(SaveToGalleryAsync);
            SharePhotoCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(SharePhotoAsync);
            StartRenameCommand = new RelayCommand<CameraPhotoItemViewModel>(StartRename);
            SaveRenameCommand = new RelayCommand(SaveRename);
            CancelRenameCommand = new RelayCommand(CancelRename);
            DeletePhotoCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(DeletePhotoAsync);
            OcrPhotoCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(OcrPhotoAsync);
            ScanDocumentOcrCommand = new AsyncRelayCommand<CameraPhotoItemViewModel>(ScanDocumentOcrAsync);
            CopyOcrCommand = new AsyncRelayCommand(CopyOcrAsync);
            SaveOcrNoteCommand = new AsyncRelayCommand(SaveOcrNoteAsync);
            CloseOcrCommand = new RelayCommand(CloseOcr);

            Reload();
        }

        /// <summary>Raised when the photo list or asynchronous thumbnails finish loading.</summary>
        public event Action StateChanged;

        public ICommand GrantPermissionCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand TakePhotoCommand { get; }
        public ICommand RecordVideoCommand { get; }
        public ICommand TakeSystemPhotoCommand { get; }
        public ICommand ConvertImageCommand { get; }
        public ICommand SelectFormatCommand { get; }
        public ICommand SelectQualityPresetCommand { get; }
        public ICommand ToggleLensCommand { get; }
        public ICommand CycleFlashModeCommand { get; }

        public ICommand OpenPhotoCommand { get; }
        public ICommand ReencodePhotoCommand { get; }
        public ICommand SaveToGalleryCommand { get; }
        public ICommand SharePhotoCommand { get; }
        public ICommand StartRenameCommand { get; }
        public ICommand SaveRenameCommand { get; }
        public ICommand CancelRenameCommand { get; }
        public ICommand DeletePhotoCommand { get; }
        public ICommand OcrPhotoCommand { get; }
        public ICommand ScanDocumentOcrCommand { get; }
        public ICommand CopyOcrCommand { get; }
        public ICommand SaveOcrNoteCommand { get; }
        public ICommand CloseOcrCommand { get; }

        /// <summary>Gets a value indicating whether the OCR result overlay is open.</summary>
        public bool IsOcrVisible
        {
            get => _isOcrVisible;
            private set => SetProperty(ref _isOcrVisible, value);
        }

        /// <summary>Gets a value indicating whether text recognition is running.</summary>
        public bool IsOcrBusy
        {
            get => _isOcrBusy;
            private set => SetProperty(ref _isOcrBusy, value);
        }

        /// <summary>Gets the recognized text of the OCR result overlay.</summary>
        public string OcrText
        {
            get => _ocrText;
            private set => SetProperty(ref _ocrText, value);
        }

        /// <summary>Gets a value indicating whether perspective document scan + OCR is available.</summary>
        public bool IsDocumentScanOcrAvailable =>
            _ocrService != null && _ocrService.IsSupported
            && _documentCropService != null && _documentCropService.IsSupported;

        /// <summary>Gets a value indicating whether camera capture is supported on this platform.</summary>
        public bool IsSupported => _cameraService.IsSupported;

        /// <summary>Gets a value indicating whether camera permission is needed.</summary>
        public bool NeedsPermission => _cameraService.IsSupported && !_cameraService.HasPermission;

        /// <summary>Gets or sets a value indicating whether a capture or conversion is running.</summary>
        public bool IsBusy
        {
            get => _isBusy;
            set => SetProperty(ref _isBusy, value);
        }

        /// <summary>Gets or sets the selected photo format ("jpg", "png", or "webp").</summary>
        public string PhotoFormat
        {
            get
            {
                string fmt = (_settings.CameraPhotoFormat ?? "jpg").Trim().ToLowerInvariant();
                if (fmt != "jpg" && fmt != "png" && fmt != "webp")
                    fmt = "jpg";
                return fmt;
            }
            set
            {
                string normalized = (value ?? "jpg").Trim().ToLowerInvariant();
                if (normalized != "jpg" && normalized != "png" && normalized != "webp")
                    normalized = "jpg";
                if (!string.Equals(_settings.CameraPhotoFormat, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.CameraPhotoFormat = normalized;
                    SaveSettings();
                    OnPropertyChanged(nameof(PhotoFormat));
                }
            }
        }

        /// <summary>Gets or sets the selected photo quality percentage (1..100).</summary>
        public int PhotoQuality
        {
            get => Math.Clamp(_settings.CameraPhotoQuality <= 0 ? 25 : _settings.CameraPhotoQuality, 1, 100);
            set
            {
                int clamped = Math.Clamp(value, 1, 100);
                if (_settings.CameraPhotoQuality != clamped)
                {
                    _settings.CameraPhotoQuality = clamped;
                    SaveSettings();
                    OnPropertyChanged(nameof(PhotoQuality));
                }
            }
        }

        /// <summary>Gets or sets a value indicating whether the front camera lens is used by default.</summary>
        public bool UseFrontLens
        {
            get => _settings.CameraUseFrontLens;
            set
            {
                if (_settings.CameraUseFrontLens != value)
                {
                    _settings.CameraUseFrontLens = value;
                    SaveSettings();
                    OnPropertyChanged(nameof(UseFrontLens));
                }
            }
        }

        /// <summary>Gets or sets the camera flash mode ("auto", "on", "off", "torch").</summary>
        public string FlashMode
        {
            get => string.IsNullOrEmpty(_settings.CameraFlashMode) ? "auto" : _settings.CameraFlashMode;
            set
            {
                string normalized = string.IsNullOrEmpty(value) ? "auto" : value.ToLowerInvariant();
                if (_settings.CameraFlashMode != normalized)
                {
                    _settings.CameraFlashMode = normalized;
                    SaveSettings();
                    OnPropertyChanged(nameof(FlashMode), nameof(FlashModeLabel));
                }
            }
        }

        /// <summary>Gets a human-readable label for the current flash mode.</summary>
        public string FlashModeLabel
        {
            get
            {
                return FlashMode switch
                {
                    "on" => _languageService["camera_flash_on"],
                    "off" => _languageService["camera_flash_off"],
                    "torch" => _languageService["camera_flash_torch"],
                    _ => _languageService["camera_flash_auto"],
                };
            }
        }

        /// <summary>Gets or sets a value indicating whether captured photos are also saved to <see cref="Workers.AnotePaths.Pic"/>.</summary>
        public bool AutoSaveToGallery
        {
            get => _settings.CameraAutoSaveToGallery;
            set
            {
                if (_settings.CameraAutoSaveToGallery != value)
                {
                    _settings.CameraAutoSaveToGallery = value;
                    SaveSettings();
                    OnPropertyChanged(nameof(AutoSaveToGallery));
                }
            }
        }

        /// <summary>Gets or sets the search filter for saved photos.</summary>
        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value))
                {
                    OnPropertyChanged(nameof(FilteredPhotos), nameof(HasNoMatches));
                }
            }
        }

        /// <summary>Gets the filtered list of photos.</summary>
        public IReadOnlyList<CameraPhotoItemViewModel> FilteredPhotos
        {
            get
            {
                string query = _filter?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(query))
                    return _photos;
                return _photos.Where(p =>
                    p.FileName.ToLowerInvariant().Contains(query) ||
                    p.FormatBadge.ToLowerInvariant().Contains(query)).ToList();
            }
        }

        /// <summary>Gets a value indicating whether there are no saved photos yet.</summary>
        public bool IsEmpty => _photos.Count == 0;

        /// <summary>Gets a value indicating whether the filter matched no photos.</summary>
        public bool HasNoMatches => !IsEmpty && FilteredPhotos.Count == 0;

        /// <summary>Gets the total photo count summary text.</summary>
        public string CountText => _languageService.LoadTextFmt("camera_count_items", _photos.Count);

        /// <summary>Gets or sets the video recording resolution ("720" or "1080").</summary>
        public string VideoResolution
        {
            get
            {
                string res = (_settings.CameraVideoResolution ?? "720").Trim();
                return res == "1080" ? "1080" : "720";
            }
            set
            {
                string normalized = value == "1080" ? "1080" : "720";
                if (!string.Equals(_settings.CameraVideoResolution, normalized, StringComparison.Ordinal))
                {
                    _settings.CameraVideoResolution = normalized;
                    SaveSettings();
                    OnPropertyChanged(nameof(VideoResolution), nameof(VideoResolutionLabel));
                }
            }
        }

        /// <summary>Gets a display label for the current video resolution.</summary>
        public string VideoResolutionLabel => VideoResolution + "p";

        /// <summary>Gets or sets the video encoding bitrate in Mbps.</summary>
        public int VideoBitrateMbps
        {
            get
            {
                int mbps = _settings.CameraVideoBitrateMbps;
                if (mbps != 1 && mbps != 2 && mbps != 4 && mbps != 8)
                    mbps = 2;
                return mbps;
            }
            set
            {
                int clamped = value switch
                {
                    1 => 1,
                    4 => 4,
                    8 => 8,
                    _ => 2,
                };
                if (_settings.CameraVideoBitrateMbps != clamped)
                {
                    _settings.CameraVideoBitrateMbps = clamped;
                    SaveSettings();
                    OnPropertyChanged(nameof(VideoBitrateMbps));
                }
            }
        }

        /// <summary>Gets or sets a value indicating whether video recordings include microphone audio.</summary>
        public bool VideoRecordAudio
        {
            get => _settings.CameraVideoRecordAudio;
            set
            {
                if (_settings.CameraVideoRecordAudio != value)
                {
                    _settings.CameraVideoRecordAudio = value;
                    SaveSettings();
                    OnPropertyChanged(nameof(VideoRecordAudio));
                }
            }
        }

        public static readonly IReadOnlyList<int> VideoBitratePresets = new[] { 1, 2, 4, 8 };

        /// <summary>Gets or sets the draft name when renaming a photo.</summary>
        public string DraftNewName
        {
            get => _draftNewName;
            set => SetProperty(ref _draftNewName, value);
        }

        /// <summary>Determines whether a given photo item is currently being renamed.</summary>
        public bool IsRenaming(CameraPhotoItemViewModel item)
        {
            return (item != null) && string.Equals(_renamingFileName, item.FileName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Reloads the list of captured photos and loads their thumbnails in the background.</summary>
        public void Reload()
        {
            Reload(clearThumbnails: false, ensureIncluded: null);
        }

        /// <summary>Reloads the list of captured photos, optionally clearing cached thumbnails or ensuring a newly saved photo is listed immediately.</summary>
        public void Reload(bool clearThumbnails, CameraPhotoModel ensureIncluded = null)
        {
            int version = Interlocked.Increment(ref _reloadVersion);

            var existingThumbs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!clearThumbnails)
            {
                foreach (CameraPhotoItemViewModel existing in _photos)
                {
                    if (!string.IsNullOrEmpty(existing.FileName) && !string.IsNullOrEmpty(existing.ThumbnailDataUrl))
                        existingThumbs[existing.FileName] = existing.ThumbnailDataUrl;
                }
            }

            List<CameraPhotoModel> models = _cameraService.GetPhotos().ToList();
            if (ensureIncluded != null
                && !string.IsNullOrWhiteSpace(ensureIncluded.FileName)
                && !models.Any(m => string.Equals(m.FileName, ensureIncluded.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                models.Insert(0, ensureIncluded);
            }

            _photos = models
                .Select(m =>
                {
                    var vm = new CameraPhotoItemViewModel(m);
                    if (existingThumbs.TryGetValue(m.FileName, out string thumb))
                        vm.ThumbnailDataUrl = thumb;
                    return vm;
                })
                .ToList();

            OnPropertyChanged(nameof(FilteredPhotos), nameof(IsEmpty), nameof(HasNoMatches), nameof(CountText), nameof(NeedsPermission));
            StateChanged?.Invoke();
            _ = LoadMissingThumbnailsAsync(version);
        }

        private void RefreshAfterMediaChange(CameraPhotoModel newlyCreated = null, bool clearThumbnails = false)
        {
            Reload(clearThumbnails: clearThumbnails, ensureIncluded: newlyCreated);
            ScheduleDelayedRefresh(newlyCreated);
        }

        private void ScheduleDelayedRefresh(CameraPhotoModel ensureIncluded)
        {
            CancellationTokenSource previous = Interlocked.Exchange(ref _delayedRefreshCts, new CancellationTokenSource());
            try
            {
                previous?.Cancel();
                previous?.Dispose();
            }
            catch (Exception)
            {
            }

            CancellationToken token = _delayedRefreshCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(350, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                        return;
                    Reload(clearThumbnails: false, ensureIncluded: ensureIncluded);

                    await Task.Delay(750, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                        return;
                    bool needsSecondPass = ensureIncluded == null
                        || _photos.FirstOrDefault(p => string.Equals(p.FileName, ensureIncluded.FileName, StringComparison.OrdinalIgnoreCase)) is not { ThumbnailDataUrl: { Length: > 0 } };
                    if (needsSecondPass)
                        Reload(clearThumbnails: false, ensureIncluded: ensureIncluded);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception)
                {
                }
            }, token);
        }

        private async Task LoadMissingThumbnailsAsync(int version)
        {
            var pending = _photos.Where(p => string.IsNullOrEmpty(p.ThumbnailDataUrl)).Take(24).ToList();
            foreach (CameraPhotoItemViewModel item in pending)
            {
                if (version != Volatile.Read(ref _reloadVersion))
                    return;

                string dataUrl = await _cameraService.GetPhotoPreviewDataUrlAsync(item.FileName, 240);
                if (version != Volatile.Read(ref _reloadVersion))
                    return;

                if (!string.IsNullOrEmpty(dataUrl))
                {
                    item.ThumbnailDataUrl = dataUrl;
                    StateChanged?.Invoke();
                }
            }
        }

        public async Task GrantPermissionAsync()
        {
            await _cameraService.RequestPermissionAsync();
            OnPropertyChanged(nameof(NeedsPermission));
        }

        public void SelectFormat(string format)
        {
            if (!string.IsNullOrWhiteSpace(format))
                PhotoFormat = format;
        }

        public void SelectQualityPreset(int quality)
        {
            PhotoQuality = quality;
        }

        public void CycleFlashMode()
        {
            FlashMode = FlashMode switch
            {
                "auto" => "on",
                "on" => "torch",
                "torch" => "off",
                _ => "auto",
            };
        }

        public void SelectVideoResolution(string resolution)
        {
            if (!string.IsNullOrWhiteSpace(resolution))
                VideoResolution = resolution;
        }

        public void SelectVideoBitrate(int bitrateMbps)
        {
            VideoBitrateMbps = bitrateMbps;
        }

        public async Task RecordVideoAsync()
        {
            if (IsBusy || !_cameraService.IsSupported)
                return;

            IsBusy = true;
            try
            {
                CameraPhotoModel captured = await _cameraService.RecordVideoAsync(
                    VideoResolution,
                    VideoBitrateMbps,
                    UseFrontLens,
                    FlashMode,
                    VideoRecordAudio,
                    AutoSaveToGallery);
                if (captured != null)
                {
                    RefreshAfterMediaChange(captured);
                    _feedbackService?.ShowToast(_languageService.LoadTextFmt(
                        "camera_video_saved_fmt",
                        captured.FileName,
                        captured.Format.ToUpperInvariant(),
                        captured.Quality));
                }
                else
                {
                    Reload();
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task TakePhotoAsync()
        {
            if (IsBusy || !_cameraService.IsSupported)
                return;

            IsBusy = true;
            try
            {
                CameraPhotoModel captured = await _cameraService.CapturePhotoAsync(
                    PhotoFormat,
                    PhotoQuality,
                    UseFrontLens,
                    FlashMode,
                    AutoSaveToGallery);
                if (captured != null)
                {
                    // Update format/quality if changed inside the camera HUD
                    if (!string.IsNullOrEmpty(captured.Format))
                        PhotoFormat = captured.Format;
                    if (captured.Quality > 0)
                        PhotoQuality = captured.Quality;

                    RefreshAfterMediaChange(captured);
                    _feedbackService?.ShowToast(_languageService.LoadTextFmt(
                        "camera_photo_saved_fmt",
                        captured.FileName,
                        captured.Format.ToUpperInvariant(),
                        captured.Quality));
                }
                else
                {
                    Reload();
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task TakeSystemPhotoAsync()
        {
            if (IsBusy || !_cameraService.IsSupported)
                return;

            IsBusy = true;
            try
            {
                CameraPhotoModel captured = await _cameraService.CaptureWithSystemCameraAsync(
                    PhotoFormat,
                    PhotoQuality,
                    AutoSaveToGallery);
                if (captured != null)
                {
                    RefreshAfterMediaChange(captured);
                    _feedbackService?.ShowToast(_languageService.LoadTextFmt(
                        "camera_photo_saved_fmt",
                        captured.FileName,
                        captured.Format.ToUpperInvariant(),
                        captured.Quality));
                }
                else
                {
                    Reload();
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task ConvertImageAsync()
        {
            if (IsBusy)
                return;

            bool picked = await _filePickerService.PickImage();
            if (!picked)
                return;

            IsBusy = true;
            try
            {
                byte[] bytes = await _filePickerService.ReadPickedFile();
                CameraPhotoModel converted = await _cameraService.ConvertExistingImageAsync(
                    bytes,
                    PhotoFormat,
                    PhotoQuality,
                    AutoSaveToGallery);
                if (converted != null)
                {
                    RefreshAfterMediaChange(converted);
                    _feedbackService?.ShowToast(_languageService.LoadTextFmt(
                        "camera_photo_saved_fmt",
                        converted.FileName,
                        converted.Format.ToUpperInvariant(),
                        converted.Quality));
                }
                else
                {
                    _feedbackService?.ShowToast(_languageService["camera_convert_failed"], FeedbackSeverity.Warning);
                }
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["camera_convert_failed"], FeedbackSeverity.Warning);
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task ReencodePhotoAsync(CameraPhotoItemViewModel item)
        {
            if (item == null || IsBusy || !File.Exists(item.Model.FilePath))
                return;

            IsBusy = true;
            try
            {
                byte[] rawBytes = await File.ReadAllBytesAsync(item.Model.FilePath);
                CameraPhotoModel converted = await _cameraService.ConvertExistingImageAsync(
                    rawBytes,
                    PhotoFormat,
                    PhotoQuality,
                    AutoSaveToGallery);
                if (converted != null)
                {
                    RefreshAfterMediaChange(converted);
                    _feedbackService?.ShowToast(_languageService.LoadTextFmt(
                        "camera_photo_saved_fmt",
                        converted.FileName,
                        converted.Format.ToUpperInvariant(),
                        converted.Quality));
                }
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["camera_convert_failed"], FeedbackSeverity.Warning);
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task CropPhotoAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            if (_imageEditorService == null || !_imageEditorService.IsSupported)
            {
                _feedbackService?.ShowToast(_languageService["file_crop_unavailable"], FeedbackSeverity.Warning);
                return;
            }

            string path = _cameraService.GetPhotoFilePath(item.FileName);
            if (string.IsNullOrEmpty(path) || !await _imageEditorService.OpenEditorAsync(path))
                _feedbackService?.ShowToast(_languageService["file_crop_failed"], FeedbackSeverity.Warning);
            else
                RefreshAfterMediaChange(clearThumbnails: true);
        }

        public async Task OpenPhotoAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            bool opened = await _cameraService.OpenPhotoAsync(item.FileName);
            if (!opened)
                _feedbackService?.ShowToast(_languageService["clipboard_image_open_failed"], FeedbackSeverity.Warning);
        }

        public async Task SaveToGalleryAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            string savedPath = await _cameraService.SaveToPublicGalleryAsync(item.FileName);
            if (!string.IsNullOrEmpty(savedPath))
            {
                RefreshAfterMediaChange();
                _feedbackService?.ShowToast(_languageService.LoadTextFmt("camera_exported", savedPath));
            }
            else
                _feedbackService?.ShowToast(_languageService["camera_export_failed"], FeedbackSeverity.Warning);
        }

        public async Task SharePhotoAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            await _cameraService.SharePhotoAsync(item.FileName);
        }

        private void StartRename(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            _renamingFileName = item.FileName;
            _draftNewName = Path.GetFileNameWithoutExtension(item.FileName);
        }

        private void CancelRename()
        {
            _renamingFileName = null;
            _draftNewName = null;
        }

        private void SaveRename()
        {
            if (string.IsNullOrEmpty(_renamingFileName) || string.IsNullOrWhiteSpace(_draftNewName))
            {
                CancelRename();
                return;
            }

            bool ok = _cameraService.RenamePhoto(_renamingFileName, _draftNewName);
            if (!ok)
                _feedbackService?.ShowToast(_languageService["camera_rename_failed"], FeedbackSeverity.Warning);
            CancelRename();
            Reload();
        }

        public async Task DeletePhotoAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;

            MessageBoxResult answer = await _feedbackService.ShowMessageAsync(
                _languageService.LoadTextFmt("camera_delete_confirm", item.FileName),
                _languageService["camera_delete"],
                MessageBoxButtons.YesNoCancel,
                false);
            if (answer != MessageBoxResult.Yes)
                return;

            _cameraService.DeletePhoto(item.FileName);
            Reload();
        }

        public async Task OcrPhotoAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            byte[] bytes = await LoadPhotoBytesForOcrAsync(item);
            if (bytes == null)
                return;

            await RecognizeAndShowOcrAsync(bytes);
        }

        public async Task ScanDocumentOcrAsync(CameraPhotoItemViewModel item)
        {
            if (item == null)
                return;
            if (_documentCropService == null || !_documentCropService.IsSupported)
            {
                await OcrPhotoAsync(item);
                return;
            }

            if (_ocrService == null || !_ocrService.IsSupported)
            {
                _feedbackService?.ShowToast(_languageService["camera_ocr_unsupported"], FeedbackSeverity.Warning);
                return;
            }

            try
            {
                IsOcrBusy = true;
                string path = _cameraService.GetPhotoFilePath(item.FileName);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    _feedbackService?.ShowToast(_languageService["camera_ocr_failed"], FeedbackSeverity.Warning);
                    return;
                }

                byte[] bytes = await _documentCropService.CropDocumentAsync(path);
                if (bytes == null || bytes.Length == 0)
                    return;

                await RecognizeAndShowOcrAsync(bytes);
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["camera_ocr_failed"], FeedbackSeverity.Warning);
            }
            finally
            {
                IsOcrBusy = false;
            }
        }

        private async Task<byte[]> LoadPhotoBytesForOcrAsync(CameraPhotoItemViewModel item)
        {
            if (_ocrService == null || !_ocrService.IsSupported)
            {
                _feedbackService?.ShowToast(_languageService["camera_ocr_unsupported"], FeedbackSeverity.Warning);
                return null;
            }

            try
            {
                IsOcrBusy = true;
                string path = _cameraService.GetPhotoFilePath(item.FileName);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    _feedbackService?.ShowToast(_languageService["camera_ocr_failed"], FeedbackSeverity.Warning);
                    return null;
                }

                return await File.ReadAllBytesAsync(path);
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["camera_ocr_failed"], FeedbackSeverity.Warning);
                return null;
            }
            finally
            {
                IsOcrBusy = false;
            }
        }

        private async Task RecognizeAndShowOcrAsync(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return;

            try
            {
                IsOcrBusy = true;
                string text = await _ocrService.RecognizeTextAsync(bytes);
                if (string.IsNullOrWhiteSpace(text))
                {
                    _feedbackService?.ShowToast(_languageService["camera_ocr_empty"], FeedbackSeverity.Warning);
                    return;
                }

                OcrText = text;
                IsOcrVisible = true;
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["camera_ocr_failed"], FeedbackSeverity.Warning);
            }
            finally
            {
                IsOcrBusy = false;
            }
        }

        private async Task CopyOcrAsync()
        {
            if (string.IsNullOrWhiteSpace(OcrText) || _clipboardService == null)
                return;
            await _clipboardService.SetTextAsync(OcrText);
            _feedbackService?.ShowToast(_languageService["camera_ocr_copied"], FeedbackSeverity.Info);
        }

        private async Task SaveOcrNoteAsync()
        {
            if (string.IsNullOrWhiteSpace(OcrText) || _repositoryService == null)
                return;

            try
            {
                _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
                CaptureNoteHelper.CreateTextNote(repository, _languageService["camera_ocr_note_title"], OcrText);
                _repositoryService.TrySaveRepository(repository);
                _messengerService?.Send(new NotesChangedMessage());
                _feedbackService?.ShowToast(_languageService["camera_ocr_note_saved"], FeedbackSeverity.Info);
                CloseOcr();
            }
            catch (Exception)
            {
                _feedbackService?.ShowToast(_languageService["camera_ocr_failed"], FeedbackSeverity.Warning);
            }
            await Task.CompletedTask;
        }

        private void CloseOcr()
        {
            IsOcrVisible = false;
            OcrText = null;
        }

        private void SaveSettings()
        {
            _settingsService.TrySaveSettingsToLocalDevice(_settings);
        }
    }

    /// <summary>
    /// Item view model for a single captured/converted photo in the Camera tab.
    /// </summary>
    public class CameraPhotoItemViewModel
    {
        public CameraPhotoItemViewModel(CameraPhotoModel model)
        {
            Model = model;
        }

        public CameraPhotoModel Model { get; }

        public string FileName => Model.FileName;

        public string DisplayTitle => Path.GetFileNameWithoutExtension(Model.FileName);

        public string FormatBadge => (Model.Format ?? "jpg").ToUpperInvariant();

        public bool IsVideo => string.Equals(Model.Format, "mp4", StringComparison.OrdinalIgnoreCase);

        public string QualityText => IsVideo
            ? (Model.Quality > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0} Mbps", Model.Quality)
                : "MP4")
            : Model.Quality + "%";

        public string DimensionsText => (Model.Width > 0 && Model.Height > 0)
            ? string.Format(CultureInfo.InvariantCulture, "{0}×{1}", Model.Width, Model.Height)
            : string.Empty;

        public string DateText => Model.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        public string SizeText
        {
            get
            {
                long bytes = Model.SizeBytes;
                if (bytes < 1024)
                    return bytes + " B";
                if (bytes < 1024 * 1024)
                    return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", bytes / 1024.0);
                return string.Format(CultureInfo.InvariantCulture, "{0:0.00} MB", bytes / (1024.0 * 1024.0));
            }
        }

        public string ThumbnailDataUrl { get; set; }
    }
}
