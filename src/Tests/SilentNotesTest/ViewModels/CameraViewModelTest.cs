using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.ViewModels;

namespace AnoteTest.ViewModels
{
    [TestClass]
    public class CameraViewModelTest
    {
        private static (
            CameraViewModel vm,
            SettingsModel settings,
            Mock<ICameraService> cameraMock,
            Mock<ISettingsService> settingsMock,
            Mock<IFeedbackService> feedbackMock) CreateViewModel(
            List<CameraPhotoModel> photos = null,
            bool isSupported = true,
            bool hasPermission = true,
            IOcrService ocrService = null,
            IClipboardService clipboardService = null,
            IRepositoryStorageService repositoryService = null)
        {
            var settings = new SettingsModel();
            var settingsMock = new Mock<ISettingsService>();
            settingsMock.Setup(s => s.LoadSettingsOrDefault()).Returns(settings);

            var cameraMock = new Mock<ICameraService>();
            cameraMock.Setup(c => c.IsSupported).Returns(isSupported);
            cameraMock.Setup(c => c.HasPermission).Returns(hasPermission);
            cameraMock.Setup(c => c.GetPhotos()).Returns(photos ?? new List<CameraPhotoModel>());
            cameraMock.Setup(c => c.GetPhotoPreviewDataUrlAsync(It.IsAny<string>(), It.IsAny<int>()))
                .ReturnsAsync((string)null);

            var filePickerMock = new Mock<IFilePickerService>();
            var feedbackMock = new Mock<IFeedbackService>();

            var vm = new CameraViewModel(
                cameraMock.Object,
                settingsMock.Object,
                filePickerMock.Object,
                CommonMocksAndStubs.LanguageService(),
                feedbackMock.Object,
                ocrService: ocrService,
                clipboardService: clipboardService,
                repositoryService: repositoryService);

            return (vm, settings, cameraMock, settingsMock, feedbackMock);
        }

        [TestMethod]
        public void SettingsProperties_NormalizeClampCycleAndPersist()
        {
            var (vm, settings, _, settingsMock, _) = CreateViewModel();

            vm.PhotoFormat = "WEBP";
            Assert.AreEqual("webp", vm.PhotoFormat);
            vm.PhotoFormat = "bmp"; // invalid falls back to jpg
            Assert.AreEqual("jpg", vm.PhotoFormat);

            vm.PhotoQuality = 150;
            Assert.AreEqual(100, vm.PhotoQuality);
            vm.PhotoQuality = 0;
            Assert.AreEqual(1, vm.PhotoQuality);

            vm.VideoResolution = "1080";
            Assert.AreEqual("1080", vm.VideoResolution);
            Assert.AreEqual("1080p", vm.VideoResolutionLabel);
            vm.VideoResolution = "4k"; // invalid falls back to 720
            Assert.AreEqual("720", vm.VideoResolution);

            vm.VideoBitrateMbps = 8;
            Assert.AreEqual(8, vm.VideoBitrateMbps);
            vm.VideoBitrateMbps = 99; // invalid falls back to 2
            Assert.AreEqual(2, vm.VideoBitrateMbps);

            Assert.AreEqual("auto", vm.FlashMode);
            vm.CycleFlashMode();
            Assert.AreEqual("on", vm.FlashMode);
            vm.CycleFlashMode();
            Assert.AreEqual("torch", vm.FlashMode);
            vm.CycleFlashMode();
            Assert.AreEqual("off", vm.FlashMode);
            vm.CycleFlashMode();
            Assert.AreEqual("auto", vm.FlashMode);

            vm.UseFrontLens = true;
            Assert.IsTrue(settings.CameraUseFrontLens);
            vm.AutoSaveToGallery = true;
            Assert.IsTrue(settings.CameraAutoSaveToGallery);

            settingsMock.Verify(s => s.TrySaveSettingsToLocalDevice(settings), Times.AtLeastOnce);
        }

        [TestMethod]
        public void Filter_MatchesFileNameAndFormatBadge()
        {
            var photos = new List<CameraPhotoModel>
            {
                new CameraPhotoModel { FileName = "receipt_01.jpg", Format = "jpg", SizeBytes = 500 },
                new CameraPhotoModel { FileName = "diagram.png", Format = "png", SizeBytes = 2048 },
                new CameraPhotoModel { FileName = "clip.mp4", Format = "mp4", SizeBytes = 2 * 1024 * 1024 },
            };

            var (vm, _, _, _, _) = CreateViewModel(photos);

            Assert.IsFalse(vm.IsEmpty);
            Assert.AreEqual(3, vm.FilteredPhotos.Count);
            Assert.IsFalse(vm.HasNoMatches);

            vm.Filter = "receipt";
            Assert.AreEqual(1, vm.FilteredPhotos.Count);
            Assert.AreEqual("receipt_01.jpg", vm.FilteredPhotos[0].FileName);

            vm.Filter = "PNG";
            Assert.AreEqual(1, vm.FilteredPhotos.Count);
            Assert.AreEqual("diagram.png", vm.FilteredPhotos[0].FileName);

            vm.Filter = "nonexistent";
            Assert.AreEqual(0, vm.FilteredPhotos.Count);
            Assert.IsTrue(vm.HasNoMatches);
        }

        [TestMethod]
        public async Task TakePhotoAsync_CapturesUpdatesSettingsReloadsAndShowsToast()
        {
            var photos = new List<CameraPhotoModel>();
            var (vm, _, cameraMock, _, feedbackMock) = CreateViewModel(photos);

            var captured = new CameraPhotoModel
            {
                FileName = "IMG_20261217.webp",
                Format = "webp",
                Quality = 80,
                Width = 1920,
                Height = 1080,
                SizeBytes = 123456,
            };
            cameraMock
                .Setup(c => c.CapturePhotoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Callback(() => photos.Add(captured))
                .ReturnsAsync(captured);

            await vm.TakePhotoAsync();

            Assert.IsFalse(vm.IsBusy);
            Assert.AreEqual("webp", vm.PhotoFormat);
            Assert.AreEqual(80, vm.PhotoQuality);
            Assert.AreEqual(1, vm.FilteredPhotos.Count);
            Assert.AreEqual("IMG_20261217.webp", vm.FilteredPhotos[0].FileName);
            feedbackMock.Verify(f => f.ShowToast(It.IsAny<string>(), It.IsAny<FeedbackSeverity>()), Times.Once);
        }

        [TestMethod]
        public async Task RenameAndDeletePhoto_RespectConfirmationAndCallService()
        {
            var photo = new CameraPhotoModel { FileName = "old_name.jpg", Format = "jpg" };
            var photos = new List<CameraPhotoModel> { photo };
            var (vm, _, cameraMock, _, feedbackMock) = CreateViewModel(photos);

            var item = vm.FilteredPhotos[0];
            vm.StartRenameCommand.Execute(item);
            Assert.IsTrue(vm.IsRenaming(item));
            Assert.AreEqual("old_name", vm.DraftNewName);

            cameraMock.Setup(c => c.RenamePhoto("old_name.jpg", "new_name")).Returns(true);
            vm.DraftNewName = "new_name";
            vm.SaveRenameCommand.Execute(null);
            Assert.IsFalse(vm.IsRenaming(item));
            cameraMock.Verify(c => c.RenamePhoto("old_name.jpg", "new_name"), Times.Once);

            // Delete cancelled
            feedbackMock
                .Setup(f => f.ShowMessageAsync(It.IsAny<string>(), It.IsAny<string>(), MessageBoxButtons.YesNoCancel, false))
                .ReturnsAsync(MessageBoxResult.No);
            await vm.DeletePhotoAsync(item);
            cameraMock.Verify(c => c.DeletePhoto(It.IsAny<string>()), Times.Never);

            // Delete confirmed
            feedbackMock
                .Setup(f => f.ShowMessageAsync(It.IsAny<string>(), It.IsAny<string>(), MessageBoxButtons.YesNoCancel, false))
                .ReturnsAsync(MessageBoxResult.Yes);
            await vm.DeletePhotoAsync(item);
            cameraMock.Verify(c => c.DeletePhoto("old_name.jpg"), Times.Once);
        }

        [TestMethod]
        public async Task OcrPhotoAsync_RecognizesTextCopiesSavesNoteAndClosesOverlay()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "anote-ocr-test-" + Guid.NewGuid().ToString("N") + ".jpg");
            File.WriteAllBytes(tempFile, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
            try
            {
                var photo = new CameraPhotoModel { FileName = Path.GetFileName(tempFile), FilePath = tempFile, Format = "jpg" };
                var ocrMock = new Mock<IOcrService>();
                ocrMock.Setup(o => o.IsSupported).Returns(true);
                ocrMock.Setup(o => o.RecognizeTextAsync(It.IsAny<byte[]>())).ReturnsAsync("Recognized invoice #42");

                var clipboardMock = new Mock<IClipboardService>();
                NoteRepositoryModel repo = new NoteRepositoryModel();
                var repoMock = new Mock<IRepositoryStorageService>();
                repoMock.Setup(r => r.LoadRepositoryOrDefault(out repo))
                    .Returns(RepositoryStorageLoadResult.SuccessfullyLoaded);

                var (vm, _, cameraMock, _, _) = CreateViewModel(
                    photos: new List<CameraPhotoModel> { photo },
                    ocrService: ocrMock.Object,
                    clipboardService: clipboardMock.Object,
                    repositoryService: repoMock.Object);
                cameraMock.Setup(c => c.GetPhotoFilePath(photo.FileName)).Returns(tempFile);

                await vm.OcrPhotoAsync(vm.FilteredPhotos[0]);
                Assert.IsTrue(vm.IsOcrVisible);
                Assert.AreEqual("Recognized invoice #42", vm.OcrText);

                vm.CopyOcrCommand.Execute(null);
                clipboardMock.Verify(c => c.SetTextAsync("Recognized invoice #42"), Times.Once);

                vm.SaveOcrNoteCommand.Execute(null);
                Assert.IsFalse(vm.IsOcrVisible);
                Assert.IsNull(vm.OcrText);
                Assert.AreEqual(1, repo.Notes.Count);
                StringAssert.Contains(repo.Notes[0].HtmlContent, "Recognized invoice #42");
                repoMock.Verify(r => r.TrySaveRepository(repo), Times.Once);
            }
            finally
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
        }

        [TestMethod]
        public void CameraPhotoItemViewModel_FormatsMetadataCorrectly()
        {
            var jpgItem = new CameraPhotoItemViewModel(new CameraPhotoModel
            {
                FileName = "photo_1.jpg",
                Format = "jpg",
                Quality = 75,
                Width = 1280,
                Height = 720,
                SizeBytes = 2048,
                CreatedAtUtc = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc),
            });

            Assert.AreEqual("photo_1", jpgItem.DisplayTitle);
            Assert.AreEqual("JPG", jpgItem.FormatBadge);
            Assert.IsFalse(jpgItem.IsVideo);
            Assert.AreEqual("75%", jpgItem.QualityText);
            Assert.AreEqual("1280×720", jpgItem.DimensionsText);
            Assert.AreEqual("2.0 KB", jpgItem.SizeText);

            var mp4Item = new CameraPhotoItemViewModel(new CameraPhotoModel
            {
                FileName = "vid.mp4",
                Format = "mp4",
                Quality = 4,
                SizeBytes = 2 * 1024 * 1024,
            });
            Assert.IsTrue(mp4Item.IsVideo);
            Assert.AreEqual("4 Mbps", mp4Item.QualityText);
            Assert.AreEqual("2.00 MB", mp4Item.SizeText);
        }
    }
}
