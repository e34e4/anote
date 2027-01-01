// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Crypto;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace SilentNotes.ViewModels
{
    public partial class FileViewModel
    {

        /// <summary>Opens a configured storage location as a new path tab at its root folder.</summary>
        public async Task OpenCloudLocationAsNewTabAsync(string locationId)
        {
            SaveCurrentPathToActiveTab();
            string label = ResolveLocationLabel(locationId);
            _pathTabs.Add(new PathTabSessionModel
            {
                LocationId = locationId ?? CloudFileLocationModel.PrimaryLocationId,
                Path = string.Empty,
                Label = label,
            });
            _activePathTabIndex = _pathTabs.Count - 1;
            PersistPathTabs();
            await ApplyActivePathTabAsync();
        }

        /// <summary>Adds a blank extra cloud location row in the settings overlay.</summary>
        public void AddExtraCloudLocation()
        {
            _editCloudLocations.Add(new CloudFileLocationModel
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = _languageService["file_cloud_new_location"],
                ProviderId = CloudFileLocationModel.ProviderWebdav,
            });
            OnPropertyChanged(nameof(EditCloudLocations));
        }

        /// <summary>Removes an extra cloud location row from the settings overlay.</summary>
        public void RemoveExtraCloudLocation(CloudFileLocationModel location)
        {
            if (location == null)
                return;
            _editCloudLocations.Remove(location);
            OnPropertyChanged(nameof(EditCloudLocations));
        }

        /// <summary>True when this location already has usable OAuth tokens.</summary>
        public bool IsCloudLocationConnected(CloudFileLocationModel location)
        {
            if (location == null || !IsOAuthProvider(location.ProviderId))
                return false;
            if (HasUsableToken(location.CloudCredentials?.Token))
                return true;
            if (!location.UseRepositoryCredentials)
                return false;
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            return settings.Credentials != null
                && string.Equals(settings.Credentials.CloudStorageId, MapProviderToCloudStorageId(location.ProviderId), StringComparison.OrdinalIgnoreCase)
                && HasUsableToken(settings.Credentials.Token);
        }

        /// <summary>Starts browser OAuth for Dropbox / Google Drive / OneDrive.</summary>
        public async Task ConnectCloudLocationAsync(CloudFileLocationModel location)
        {
            if (location == null || !IsOAuthProvider(location.ProviderId))
                return;
            if (_nativeBrowserService == null || _randomService == null || _cloudStorageClientFactory == null)
            {
                _feedbackService?.ShowToast(_languageService["file_cloud_oauth_unavailable"], FeedbackSeverity.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(location.Id))
                location.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(location.DisplayName))
                location.DisplayName = _languageService["file_cloud_new_location"];

            string cloudStorageId = MapProviderToCloudStorageId(location.ProviderId);
            ICloudStorageClient client = _cloudStorageClientFactory.GetByKey(cloudStorageId);
            if (client is not IOAuth2CloudStorageClient oauthClient)
            {
                _feedbackService?.ShowToast(_languageService["file_cloud_oauth_unavailable"], FeedbackSeverity.Warning);
                return;
            }

            string state = SilentNotes.FileOAuthSession.StatePrefix + CryptoUtils.GenerateRandomBase62String(16, _randomService);
            string verifier = CryptoUtils.GenerateRandomBase62String(64, _randomService);
            var pending = new FileOAuthPending
            {
                LocationId = location.Id,
                CloudStorageId = cloudStorageId,
                ProviderId = location.ProviderId,
                DisplayName = location.DisplayName,
                RemoteFolder = location.RemoteFolder,
                State = state,
                CodeVerifier = verifier,
            };
            if (!WriteOAuthPending(pending))
            {
                _feedbackService?.ShowToast(_languageService["file_cloud_oauth_unavailable"], FeedbackSeverity.Warning);
                return;
            }

            // Keep the row in settings so a successful redirect can find it even if the overlay closed.
            UpsertEditLocationIntoSettings(location);

            string url = oauthClient.BuildAuthorizationRequestUrl(state, verifier);
            _nativeBrowserService.OpenWebsiteInApp(url);
            _feedbackService?.ShowToast(_languageService["file_cloud_oauth_waiting"]);
            await Task.CompletedTask;
        }

        /// <summary>Clears OAuth tokens for a File-tab cloud location.</summary>
        public void DisconnectCloudLocation(CloudFileLocationModel location)
        {
            if (location == null)
                return;

            location.CloudCredentials = null;
            location.UseRepositoryCredentials = false;
            UpsertEditLocationIntoSettings(location);
            TryDeleteLocationOAuthFiles(location.Id);
            OnPropertyChanged(nameof(EditCloudLocations));
            _feedbackService?.ShowToast(_languageService["file_cloud_disconnected"]);
        }

        /// <summary>Completes OAuth after the custom-scheme redirect returns to the app.</summary>
        public async Task FinishCloudOAuthAsync(string redirectUrl)
        {
            if (string.IsNullOrEmpty(redirectUrl) || redirectUrl == _handledOAuthRedirect)
                return;

            _handledOAuthRedirect = redirectUrl;
            SilentNotes.FileOAuthSession.Clear(redirectUrl);

            FileOAuthPending pending = ReadOAuthPending();
            if (pending == null || string.IsNullOrEmpty(pending.State) || string.IsNullOrEmpty(pending.CodeVerifier))
            {
                _feedbackService?.ShowToast(_languageService["file_cloud_oauth_failed"], FeedbackSeverity.Warning);
                return;
            }

            IsBusy = true;
            try
            {
                ICloudStorageClient client = _cloudStorageClientFactory?.GetByKey(pending.CloudStorageId);
                if (client is not IOAuth2CloudStorageClient oauthClient)
                    throw new InvalidOperationException(_languageService["file_cloud_oauth_unavailable"]);

                CloudStorageToken token = await oauthClient.FetchTokenAsync(redirectUrl, pending.State, pending.CodeVerifier);
                ClearOAuthPending();
                if (token == null)
                {
                    _feedbackService?.ShowToast(_languageService["file_cloud_oauth_failed"], FeedbackSeverity.Warning);
                    return;
                }

                var credentials = new SerializeableCloudStorageCredentials
                {
                    CloudStorageId = pending.CloudStorageId,
                    Token = token,
                };

                CloudFileLocationModel editLocation = _editCloudLocations.FirstOrDefault(l =>
                    l != null && string.Equals(l.Id, pending.LocationId, StringComparison.Ordinal));
                if (editLocation == null)
                {
                    editLocation = new CloudFileLocationModel
                    {
                        Id = pending.LocationId,
                        DisplayName = string.IsNullOrWhiteSpace(pending.DisplayName)
                            ? _languageService["file_cloud_new_location"]
                            : pending.DisplayName,
                        ProviderId = pending.ProviderId,
                        RemoteFolder = pending.RemoteFolder,
                    };
                    _editCloudLocations.Add(editLocation);
                }

                editLocation.CloudCredentials = credentials;
                editLocation.UseRepositoryCredentials = false;
                UpsertEditLocationIntoSettings(editLocation);
                WriteOAuthResponseToDisk(editLocation.Id, pending.CloudStorageId, token);

                OnPropertyChanged(nameof(EditCloudLocations), nameof(ExtraCloudLocations));
                _feedbackService?.ShowToast(_languageService["file_cloud_oauth_ok"]);
            }
            catch (Exception ex)
            {
                _feedbackService?.ShowToast(_languageService["file_cloud_oauth_failed"] + ": " + ex.Message, FeedbackSeverity.Warning);
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(IsConfigured));
                NotifyChanged();
            }
        }

        private async Task UploadBytesAsync(string fileName, byte[] content)
        {
            if (_useCloudClient)
            {
                ICloudStorageClient client = _cloudStorageClientFactory?.GetByKey(_effectiveCloudStorageId);
                CloudStorageCredentials credentials = BuildCloudCredentialsForList();
                if (client == null || credentials == null)
                    throw new InvalidOperationException(_languageService["file_cloud_oauth_required"]);
                await client.UploadFileAsync(fileName, content ?? Array.Empty<byte>(), credentials);
                return;
            }

            string remoteFolder = CombinePaths(EffectiveFolder, _currentSubPath);
            await _webdavService.UploadFileAsync(
                EffectiveUrl, remoteFolder, fileName, content, EffectiveUsername, EffectivePassword);
        }

        private async Task DeleteRemoteItemAsync(WebdavFileItemViewModel item)
        {
            if (_useCloudClient)
            {
                if (item.IsDirectory)
                    throw new InvalidOperationException(_languageService["file_cloud_mkdir_unsupported"]);

                ICloudStorageClient client = _cloudStorageClientFactory?.GetByKey(_effectiveCloudStorageId);
                CloudStorageCredentials credentials = BuildCloudCredentialsForList();
                if (client == null || credentials == null)
                    throw new InvalidOperationException(_languageService["file_cloud_oauth_required"]);
                await client.DeleteFileAsync(item.Name, credentials);
                return;
            }

            string remoteFolder = CombinePaths(EffectiveFolder, _currentSubPath);
            await _webdavService.DeleteItemAsync(
                EffectiveUrl, remoteFolder, item.Name, item.IsDirectory, EffectiveUsername, EffectivePassword);
        }

        private void UpsertEditLocationIntoSettings(CloudFileLocationModel location)
        {
            if (location == null || string.IsNullOrWhiteSpace(location.Id))
                return;

            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            if (settings.CloudFileLocations == null)
                settings.CloudFileLocations = new List<CloudFileLocationModel>();

            CloudFileLocationModel existing = settings.CloudFileLocations.FirstOrDefault(l =>
                l != null && string.Equals(l.Id, location.Id, StringComparison.Ordinal));
            CloudFileLocationModel clone = CloneCloudLocation(location);
            if (existing == null)
                settings.CloudFileLocations.Add(clone);
            else
            {
                int index = settings.CloudFileLocations.IndexOf(existing);
                settings.CloudFileLocations[index] = clone;
            }

            _settingsService.TrySaveSettingsToLocalDevice(settings);
        }

        private static bool HasUsableToken(CloudStorageToken token)
        {
            return token != null
                && (!string.IsNullOrEmpty(token.AccessToken) || !string.IsNullOrEmpty(token.RefreshToken));
        }

        private bool WriteOAuthPending(FileOAuthPending pending)
        {
            if (pending == null || _fileOAuthSecretStore == null)
                return false;
            try
            {
                string json = JsonSerializer.Serialize(pending);
                if (!_fileOAuthSecretStore.TryWritePending(json))
                    return false;
                AbroSecretMigration.DeleteLegacyOAuthPending(_legacyAnoteRootDirectories);
                return true;
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("Secrets", "Could not write pending OAuth request", ex);
                return false;
            }
        }

        private FileOAuthPending ReadOAuthPending()
        {
            if (_fileOAuthSecretStore == null || !_fileOAuthSecretStore.TryReadPending(out string json))
                return null;
            try
            {
                return JsonSerializer.Deserialize<FileOAuthPending>(json);
            }
            catch
            {
                return null;
            }
        }

        private void ClearOAuthPending()
        {
            try
            {
                _fileOAuthSecretStore?.TryDeletePending();
            }
            catch
            {
            }

            AbroSecretMigration.DeleteLegacyOAuthPending(_legacyAnoteRootDirectories);
        }

        private void WriteOAuthResponseToDisk(string locationId, string cloudStorageId, CloudStorageToken token)
        {
            if (token == null || _fileOAuthSecretStore == null)
                return;

            var payload = new
            {
                cloudStorageId,
                connectedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                accessToken = token.AccessToken,
                refreshToken = token.RefreshToken,
                expiryDate = token.ExpiryDate?.ToString("o", CultureInfo.InvariantCulture),
            };
            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            if (!_fileOAuthSecretStore.TryWriteResponse(locationId, json))
                AnoteFileLog.Warn("Secrets", "Could not save encrypted OAuth response for location " + locationId);
            else
                AbroSecretMigration.DeleteLegacyOAuthLocation(locationId, _legacyAnoteRootDirectories);
        }

        private void TryDeleteLocationOAuthFiles(string locationId)
        {
            if (string.IsNullOrWhiteSpace(locationId))
                return;

            try
            {
                _fileOAuthSecretStore?.TryDeleteLocation(locationId);
            }
            catch (Exception)
            {
            }

            AbroSecretMigration.DeleteLegacyOAuthLocation(locationId, _legacyAnoteRootDirectories);
        }

        private sealed class FileOAuthPending
        {
            public string LocationId { get; set; }
            public string CloudStorageId { get; set; }
            public string ProviderId { get; set; }
            public string DisplayName { get; set; }
            public string RemoteFolder { get; set; }
            public string State { get; set; }
            public string CodeVerifier { get; set; }
        }

        private void LoadCredentialsFromSettings()
        {
            _useCloudClient = false;
            _effectiveCloudStorageId = null;
            _cloudCredentials = null;

            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            string locationId = _activeLocationId ?? CloudFileLocationModel.PrimaryLocationId;

            if (!string.IsNullOrEmpty(locationId) && !string.Equals(locationId, CloudFileLocationModel.PrimaryLocationId, StringComparison.Ordinal))
            {
                CloudFileLocationModel location = FindLocationById(locationId);
                if (location == null)
                {
                    ClearEffectiveCredentials();
                    return;
                }

                ApplyCloudFileLocation(settings, location);
                return;
            }

            if (!string.IsNullOrWhiteSpace(settings.FileWebdavUrl))
            {
                EffectiveUrl = settings.FileWebdavUrl;
                EffectiveFolder = settings.FileWebdavFolder ?? string.Empty;
                EffectiveUsername = settings.FileWebdavUsername ?? string.Empty;
                EffectivePassword = settings.FileWebdavPassword ?? string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(settings.BookySyncUrl))
            {
                EffectiveUrl = settings.BookySyncUrl;
                EffectiveFolder = string.Empty;
                EffectiveUsername = settings.BookySyncUsername ?? string.Empty;
                EffectivePassword = settings.BookySyncPassword ?? string.Empty;
            }
            else if (settings.Credentials != null &&
                string.Equals(settings.Credentials.CloudStorageId, CloudStorageClientFactory.CloudStorageIdWebdav, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(settings.Credentials.Url))
            {
                EffectiveUrl = settings.Credentials.Url;
                EffectiveFolder = string.Empty;
                EffectiveUsername = settings.Credentials.Username ?? string.Empty;
                EffectivePassword = settings.Credentials.UnprotectedPassword ?? string.Empty;
            }
            else
            {
                ClearEffectiveCredentials();
            }
        }

        private void ApplyCloudFileLocation(SettingsModel settings, CloudFileLocationModel location)
        {
            if (location.IsMegaStub)
            {
                ClearEffectiveCredentials();
                return;
            }

            if (IsOAuthProvider(location.ProviderId))
            {
                CloudStorageCredentials credentials = ResolveOAuthCredentials(settings, location);
                if (credentials == null || _cloudStorageClientFactory == null)
                {
                    ClearEffectiveCredentials();
                    return;
                }

                _useCloudClient = true;
                _effectiveCloudStorageId = MapProviderToCloudStorageId(location.ProviderId);
                _cloudCredentials = credentials;
                EffectiveUrl = string.Empty;
                EffectiveFolder = location.RemoteFolder ?? string.Empty;
                EffectiveUsername = string.Empty;
                EffectivePassword = string.Empty;
                return;
            }

            EffectiveUrl = location.Url ?? string.Empty;
            EffectiveFolder = location.RemoteFolder ?? string.Empty;
            EffectiveUsername = location.Username ?? string.Empty;
            EffectivePassword = location.Password ?? string.Empty;
        }

        private static bool IsOAuthProvider(string providerId)
        {
            return string.Equals(providerId, CloudFileLocationModel.ProviderDropbox, StringComparison.OrdinalIgnoreCase)
                || string.Equals(providerId, CloudFileLocationModel.ProviderGoogleDrive, StringComparison.OrdinalIgnoreCase)
                || string.Equals(providerId, CloudFileLocationModel.ProviderOneDrive, StringComparison.OrdinalIgnoreCase);
        }

        private static string MapProviderToCloudStorageId(string providerId)
        {
            if (string.Equals(providerId, CloudFileLocationModel.ProviderDropbox, StringComparison.OrdinalIgnoreCase))
                return CloudStorageClientFactory.CloudStorageIdDropbox;
            if (string.Equals(providerId, CloudFileLocationModel.ProviderGoogleDrive, StringComparison.OrdinalIgnoreCase))
                return CloudStorageClientFactory.CloudStorageIdGoogleDrive;
            if (string.Equals(providerId, CloudFileLocationModel.ProviderOneDrive, StringComparison.OrdinalIgnoreCase))
                return CloudStorageClientFactory.CloudStorageIdOneDrive;
            return providerId;
        }

        private CloudStorageCredentials ResolveOAuthCredentials(SettingsModel settings, CloudFileLocationModel location)
        {
            SerializeableCloudStorageCredentials serialized = null;
            if (location.CloudCredentials != null)
                serialized = location.CloudCredentials;
            else if (location.UseRepositoryCredentials && settings.Credentials != null
                && string.Equals(settings.Credentials.CloudStorageId, MapProviderToCloudStorageId(location.ProviderId), StringComparison.OrdinalIgnoreCase))
                serialized = settings.Credentials;

            if (serialized == null)
                return null;

            return new CloudStorageCredentials
            {
                CloudStorageId = serialized.CloudStorageId,
                Token = serialized.Token,
                Username = serialized.Username,
                UnprotectedPassword = serialized.UnprotectedPassword,
                Url = CombinePaths(location.RemoteFolder, _currentSubPath),
                Secure = serialized.Secure,
                AcceptInvalidCertificate = serialized.AcceptInvalidCertificate,
            };
        }

        private CloudStorageCredentials BuildCloudCredentialsForList()
        {
            if (_cloudCredentials == null)
                return null;

            return new CloudStorageCredentials
            {
                CloudStorageId = _cloudCredentials.CloudStorageId,
                Token = _cloudCredentials.Token,
                Username = _cloudCredentials.Username,
                UnprotectedPassword = _cloudCredentials.UnprotectedPassword,
                Url = CombinePaths(EffectiveFolder, _currentSubPath),
                Secure = _cloudCredentials.Secure,
                AcceptInvalidCertificate = _cloudCredentials.AcceptInvalidCertificate,
            };
        }

        private async Task<byte[]> DownloadFileBytesAsync(string fileName)
        {
            if (_useCloudClient)
            {
                ICloudStorageClient client = _cloudStorageClientFactory?.GetByKey(_effectiveCloudStorageId);
                CloudStorageCredentials credentials = BuildCloudCredentialsForList();
                if (client == null || credentials == null)
                    throw new InvalidOperationException(_languageService["file_cloud_oauth_required"]);
                return await client.DownloadFileAsync(fileName, credentials);
            }

            string remoteFolder = CombinePaths(EffectiveFolder, _currentSubPath);
            return await _webdavService.DownloadFileAsync(
                EffectiveUrl, remoteFolder, fileName, EffectiveUsername, EffectivePassword);
        }

        private void ClearEffectiveCredentials()
        {
            EffectiveUrl = string.Empty;
            EffectiveFolder = string.Empty;
            EffectiveUsername = string.Empty;
            EffectivePassword = string.Empty;
        }

        private CloudFileLocationModel FindLocationById(string locationId)
        {
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            if (settings.CloudFileLocations == null)
                return null;
            return settings.CloudFileLocations.FirstOrDefault(l =>
                l != null && string.Equals(l.Id, locationId, StringComparison.Ordinal));
        }

        private string ResolveLocationLabel(string locationId)
        {
            if (string.IsNullOrEmpty(locationId) || string.Equals(locationId, CloudFileLocationModel.PrimaryLocationId, StringComparison.Ordinal))
                return _languageService["file_cloud_location_primary"];

            CloudFileLocationModel location = FindLocationById(locationId);
            if (location != null && !string.IsNullOrWhiteSpace(location.DisplayName))
                return location.DisplayName;
            return locationId;
        }

        private static CloudFileLocationModel CloneCloudLocation(CloudFileLocationModel source)
        {
            if (source == null)
                return null;

            var clone = new CloudFileLocationModel
            {
                Id = string.IsNullOrWhiteSpace(source.Id) ? Guid.NewGuid().ToString("N") : source.Id,
                DisplayName = source.DisplayName,
                ProviderId = source.ProviderId,
                Url = source.Url,
                RemoteFolder = source.RemoteFolder,
                Username = source.Username,
                Password = source.Password,
                UseRepositoryCredentials = source.UseRepositoryCredentials,
            };
            if (source.CloudCredentials != null)
            {
                clone.CloudCredentials = new SerializeableCloudStorageCredentials
                {
                    CloudStorageId = source.CloudCredentials.CloudStorageId,
                    Token = source.CloudCredentials.Token,
                    Username = source.CloudCredentials.Username,
                    UnprotectedPassword = source.CloudCredentials.UnprotectedPassword,
                    Url = source.CloudCredentials.Url,
                    Secure = source.CloudCredentials.Secure,
                    AcceptInvalidCertificate = source.CloudCredentials.AcceptInvalidCertificate,
                };
            }

            return clone;
        }

        private static string CombinePaths(string first, string second)
        {
            string a = (first ?? string.Empty).Trim().Trim('/');
            string b = (second ?? string.Empty).Trim().Trim('/');
            if (string.IsNullOrEmpty(a))
                return b;
            if (string.IsNullOrEmpty(b))
                return a;
            return a + "/" + b;
        }

        private void LoadPathTabsFromSettings()
        {
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            _pathTabs = settings.FilePathTabs != null && settings.FilePathTabs.Count > 0
                ? new List<PathTabSessionModel>(settings.FilePathTabs)
                : new List<PathTabSessionModel> { new PathTabSessionModel { Path = string.Empty, Label = "/" } };
            _activePathTabIndex = Math.Clamp(settings.FilePathTabIndex, 0, _pathTabs.Count - 1);
            _currentSubPath = _pathTabs[_activePathTabIndex].Path ?? string.Empty;
            _activeLocationId = _pathTabs[_activePathTabIndex].LocationId ?? CloudFileLocationModel.PrimaryLocationId;
            LoadCredentialsFromSettings();
            OnPropertyChanged(nameof(PathTabs), nameof(ActivePathTabIndex), nameof(CurrentPathDisplay), nameof(CanNavigateUp), nameof(IsConfigured));
        }

        private void PersistPathTabs()
        {
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            settings.FilePathTabs = _pathTabs.Select(t => new PathTabSessionModel
            {
                Path = t.Path ?? string.Empty,
                Label = t.Label ?? string.Empty,
                LocationId = t.LocationId ?? string.Empty,
            }).ToList();
            settings.FilePathTabIndex = _activePathTabIndex;
            _settingsService.TrySaveSettingsToLocalDevice(settings);
        }

        private void SaveCurrentPathToActiveTab()
        {
            if (_activePathTabIndex < 0 || _activePathTabIndex >= _pathTabs.Count)
                return;
            _pathTabs[_activePathTabIndex].Path = _currentSubPath ?? string.Empty;
            _pathTabs[_activePathTabIndex].Label = MakePathLabel(_currentSubPath);
            OnPropertyChanged(nameof(PathTabs));
        }

        private async Task ApplyActivePathTabAsync()
        {
            if (_activePathTabIndex < 0 || _activePathTabIndex >= _pathTabs.Count)
                _activePathTabIndex = 0;
            _currentSubPath = _pathTabs[_activePathTabIndex].Path ?? string.Empty;
            _activeLocationId = _pathTabs[_activePathTabIndex].LocationId ?? CloudFileLocationModel.PrimaryLocationId;
            LoadCredentialsFromSettings();
            OnPropertyChanged(nameof(PathTabs), nameof(ActivePathTabIndex), nameof(CurrentPathDisplay), nameof(CanNavigateUp), nameof(IsConfigured));
            await RefreshAsync();
        }

        private static string MakePathLabel(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "/";
            string trimmed = path.Trim('/').Trim();
            int slash = trimmed.LastIndexOf('/');
            return slash >= 0 ? trimmed.Substring(slash + 1) : trimmed;
        }

        private void SetSortMode(string modeKey)
        {
            if (string.IsNullOrEmpty(modeKey))
                return;
            if (string.Equals(modeKey, "name", StringComparison.OrdinalIgnoreCase))
                SortMode = FileBrowserSortMode.NameAsc;
            else if (string.Equals(modeKey, "size", StringComparison.OrdinalIgnoreCase))
                SortMode = FileBrowserSortMode.SizeDesc;
            else
                SortMode = FileBrowserSortMode.DateDesc;
            NotifyChanged();
        }

        private List<WebdavFileItemViewModel> SortItems(IEnumerable<WebdavFileItemViewModel> items)
        {
            return FileBrowserSort.Apply(
                items,
                _sortMode,
                i => i.IsDirectory,
                i => i.Name,
                i => i.Model.LastModifiedUtc?.ToLocalTime() ?? DateTime.MinValue,
                i => i.Model.SizeBytes);
        }

        private void LoadSortModeFromSettings()
        {
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            _sortMode = FileBrowserSort.ParseOrDefault(settings.FileSortMode);
        }

        private void PersistSortMode()
        {
            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            settings.FileSortMode = _sortMode.ToString();
            _settingsService.TrySaveSettingsToLocalDevice(settings);
        }
    }
}
