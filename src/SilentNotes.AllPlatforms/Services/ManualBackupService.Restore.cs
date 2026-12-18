// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    public partial class ManualBackupService
    {
        /// <inheritdoc/>
        public Task<ManualBackupRestoreResult> RestoreAsync(ManualBackupRestoreRequest request)
        {
            return Task.Run(() =>
            {
                lock (_syncRoot)
                {
                    return Restore(request ?? new ManualBackupRestoreRequest());
                }
            });
        }

        private ManualBackupRestoreResult Restore(ManualBackupRestoreRequest request)
        {
            var result = new ManualBackupRestoreResult();
            string tempDirectory = null;
            try
            {
                string tree = Materialize(request, out tempDirectory, out string error);
                if (tree == null)
                {
                    result.Error = error ?? "The backup could not be opened.";
                    return result;
                }
                if (!IsBackupTree(tree))
                {
                    result.Error = "The selected file is not an aNote backup.";
                    return result;
                }

                var notes = new List<string>();
                if (!RestoreRepository(tree, request.Mode, result, out string repositoryError))
                {
                    result.Error = repositoryError;
                    return result;
                }

                RestoreAttachments(tree, request.Mode, result, notes);
                RestoreClipboard(tree, request.Mode, result, notes);
                RestoreRssCache(tree, request.Mode, result, notes);
                RestoreVault(tree, request.Mode, result, notes);
                RestoreSettings(tree, request.Mode, result, notes);

                result.Success = true;
                result.Summary = string.Join(Environment.NewLine, notes.Where(line => !string.IsNullOrWhiteSpace(line)));
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempDirectory) && Directory.Exists(tempDirectory))
                {
                    try
                    {
                        Directory.Delete(tempDirectory, true);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            return result;
        }

        private string Materialize(ManualBackupRestoreRequest request, out string tempDirectory, out string error)
        {
            tempDirectory = null;
            error = null;
            if (request.ArchiveContent != null && request.ArchiveContent.Length > 0)
                return MaterializeBytes(request.ArchiveContent, request.Password, out tempDirectory, out error);

            string path = request.SourcePath == null ? null : request.SourcePath.Trim();
            if (string.IsNullOrEmpty(path))
            {
                error = "Choose a backup folder or archive.";
                return null;
            }
            if (File.Exists(path))
                return MaterializeBytes(File.ReadAllBytes(path), request.Password, out tempDirectory, out error);
            if (!Directory.Exists(path))
            {
                error = "The backup path does not exist.";
                return null;
            }
            if (IsBackupTree(path))
                return path;

            ManualBackupEntry newest = ListBackupEntries(path).FirstOrDefault();
            if (newest == null)
            {
                error = "No backup was found in that folder.";
                return null;
            }
            if (File.Exists(newest.Path))
                return MaterializeBytes(File.ReadAllBytes(newest.Path), request.Password, out tempDirectory, out error);
            return newest.Path;
        }

        private static string MaterializeBytes(byte[] content, string password, out string tempDirectory, out string error)
        {
            tempDirectory = null;
            error = null;
            byte[] zip = content;
            if (!LooksLikeZip(content))
            {
                if (!IsPasswordAcceptable(password))
                {
                    error = "This backup is encrypted. Enter the backup password (at least " + MinPasswordLength + " characters).";
                    return null;
                }
                try
                {
                    zip = DecryptArchive(content, password);
                }
                catch (Exception ex)
                {
                    error = "Could not decrypt the backup. " + ex.Message;
                    return null;
                }
            }

            if (!LooksLikeZip(zip))
            {
                error = "The backup archive is not a zip file.";
                return null;
            }

            tempDirectory = Path.Combine(Path.GetTempPath(), "anote-restore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
            try
            {
                ExtractZipToDirectory(zip, tempDirectory);
                return tempDirectory;
            }
            catch (Exception ex)
            {
                try
                {
                    Directory.Delete(tempDirectory, true);
                }
                catch (Exception)
                {
                }
                tempDirectory = null;
                error = ex.Message;
                return null;
            }
        }

        private bool RestoreRepository(string tree, ManualBackupRestoreMode mode, ManualBackupRestoreResult result, out string error)
        {
            error = null;
            string repositoryPath = FindRawFile(tree, NoteRepositoryModel.RepositoryFileName);
            if (repositoryPath == null)
                return true;

            byte[] repoBytes = File.ReadAllBytes(repositoryPath);
            if (!_repositoryStorageService.TryLoadRepositoryFromFile(repoBytes, out NoteRepositoryModel backupRepository) || backupRepository == null)
            {
                error = "The backup repository is not valid.";
                return false;
            }

            if (mode == ManualBackupRestoreMode.Replace)
            {
                if (!_repositoryStorageService.TryReplaceRepositoryFile(repoBytes))
                {
                    error = "The note repository could not be restored.";
                    return false;
                }
                result.RepositoryRestored = true;
                return true;
            }

            RepositoryStorageLoadResult load = _repositoryStorageService.LoadRepositoryOrDefault(out NoteRepositoryModel local);
            if (load == RepositoryStorageLoadResult.InvalidRepository
                || local == null
                || object.ReferenceEquals(local, NoteRepositoryModel.InvalidRepository))
            {
                error = "The local repository could not be loaded. Use Replace to overwrite it.";
                return false;
            }

            NoteRepositoryModel merged = new NoteRepositoryMerger().Merge(local, backupRepository);
            if (!_repositoryStorageService.TrySaveRepository(merged))
            {
                error = "The merged repository could not be saved.";
                return false;
            }
            result.RepositoryRestored = true;
            return true;
        }

        private void RestoreAttachments(string tree, ManualBackupRestoreMode mode, ManualBackupRestoreResult result, List<string> notes)
        {
            string source = Path.Combine(tree, "raw", AttachmentFolderName);
            if (!Directory.Exists(source))
                return;

            string location;
            try
            {
                location = _repositoryStorageService.GetLocation();
            }
            catch (Exception)
            {
                location = null;
            }
            if (string.IsNullOrEmpty(location))
            {
                notes.Add("Note attachments were skipped because their folder is not available.");
                return;
            }

            string target = Path.Combine(location, AttachmentFolderName);
            if (mode == ManualBackupRestoreMode.Replace && Directory.Exists(target))
                Directory.Delete(target, true);

            CopyDirectory(source, target, null, null, overwrite: mode == ManualBackupRestoreMode.Replace);
            result.AttachmentsRestored = true;
        }

        private void RestoreClipboard(string tree, ManualBackupRestoreMode mode, ManualBackupRestoreResult result, List<string> notes)
        {
            if (_clipboardHistoryService == null)
                return;

            string historyName = SafeFileName(_clipboardHistoryService.GetHistoryFilePath());
            string historyPath = FindRawFile(
                tree,
                historyName,
                "anote_clipboard_history.config",
                "anote_clipboard_history_dev.config");
            if (historyPath == null)
                return;

            byte[] bytes = File.ReadAllBytes(historyPath);
            string imagesSource = Path.Combine(tree, "raw", "clipboard_images");
            string imagesTarget = _clipboardHistoryService.GetImagesDirectoryPath();

            if (mode == ManualBackupRestoreMode.Replace)
            {
                string destination = _clipboardHistoryService.GetHistoryFilePath();
                if (string.IsNullOrEmpty(destination))
                {
                    notes.Add("Clipboard history was skipped because its file is not available.");
                    return;
                }
                WriteFile(destination, bytes);
                ReplaceOrMergeImages(imagesSource, imagesTarget, overwrite: true);
                result.ClipboardRestored = true;
                return;
            }

            ClipboardHistoryModel backupHistory = DeserializeXml<ClipboardHistoryModel>(bytes);
            if (backupHistory == null)
            {
                notes.Add("Clipboard history could not be read.");
                return;
            }

            ClipboardHistoryModel local = _clipboardHistoryService.LoadHistoryOrDefault() ?? new ClipboardHistoryModel();
            ClipboardHistoryModel merged = MergeClipboard(local, backupHistory);
            if (!_clipboardHistoryService.TrySaveHistory(merged))
            {
                notes.Add("Clipboard history could not be saved.");
                return;
            }
            ReplaceOrMergeImages(imagesSource, imagesTarget, overwrite: false);
            result.ClipboardRestored = true;
        }

        private static ClipboardHistoryModel MergeClipboard(ClipboardHistoryModel local, ClipboardHistoryModel backup)
        {
            var map = new Dictionary<Guid, ClipboardItemModel>();
            foreach (ClipboardItemModel item in local.Items)
            {
                if (item != null && item.Id != Guid.Empty)
                    map[item.Id] = item;
            }
            foreach (ClipboardItemModel item in backup.Items)
            {
                if (item == null || item.Id == Guid.Empty)
                    continue;
                if (!map.TryGetValue(item.Id, out ClipboardItemModel existing) || item.ModifiedUtc > existing.ModifiedUtc)
                    map[item.Id] = item;
            }

            var merged = new ClipboardHistoryModel();
            merged.Items = map.Values
                .OrderByDescending(item => item.CreatedUtc)
                .ThenByDescending(item => item.ModifiedUtc)
                .ToList();
            return merged;
        }

        private static void ReplaceOrMergeImages(string source, string target, bool overwrite)
        {
            if (string.IsNullOrEmpty(target))
                return;
            if (overwrite && Directory.Exists(target))
                Directory.Delete(target, true);
            if (Directory.Exists(source))
                CopyDirectory(source, target, null, null, overwrite);
        }

        private void RestoreRssCache(string tree, ManualBackupRestoreMode mode, ManualBackupRestoreResult result, List<string> notes)
        {
            if (mode != ManualBackupRestoreMode.Replace || _rssArticleCacheService == null)
                return;

            string databasePath = _rssArticleCacheService.GetDatabaseFilePath();
            if (string.IsNullOrEmpty(databasePath))
                return;

            string name = Path.GetFileName(databasePath);
            string sourceDb = FindRawFile(tree, name);
            if (sourceDb == null)
                return;

            WriteFile(databasePath, File.ReadAllBytes(sourceDb));
            string raw = Path.Combine(tree, "raw");
            foreach (string suffix in new[] { "-wal", "-shm" })
            {
                string source = Path.Combine(raw, name + suffix);
                string destination = databasePath + suffix;
                if (File.Exists(source))
                    WriteFile(destination, File.ReadAllBytes(source));
                else if (File.Exists(destination))
                    File.Delete(destination);
            }
            result.RssRestored = true;
            notes.Add("Article cache replaced.");
        }

        private void RestoreVault(string tree, ManualBackupRestoreMode mode, ManualBackupRestoreResult result, List<string> notes)
        {
            string vaultPath = FindRawFile(tree, PasswordVaultService.VaultFileName);
            if (vaultPath == null || _passwordVaultService == null)
                return;

            byte[] vaultBytes = File.ReadAllBytes(vaultPath);
            if (mode == ManualBackupRestoreMode.Replace || !_passwordVaultService.VaultExists)
            {
                result.VaultRestored = _passwordVaultService.WriteEncryptedBytesAndLock(vaultBytes);
                notes.Add(result.VaultRestored
                    ? "Password vault restored."
                    : "Password vault could not be written.");
                return;
            }

            switch (_passwordVaultService.TryMergeRemoteCipher(vaultBytes))
            {
                case PasswordVaultMergeResult.RemoteApplied:
                    result.VaultRestored = true;
                    notes.Add("Password vault updated from the backup.");
                    break;
                case PasswordVaultMergeResult.LocalKept:
                    notes.Add("Password vault kept because the local vault is newer.");
                    break;
                case PasswordVaultMergeResult.Locked:
                    notes.Add("Password vault kept because it is locked.");
                    break;
                default:
                    notes.Add("Password vault kept because the backup could not be opened with the current master password.");
                    break;
            }
        }

        private void RestoreSettings(string tree, ManualBackupRestoreMode mode, ManualBackupRestoreResult result, List<string> notes)
        {
            string settingsPath = FindRawFile(
                tree,
                SettingsModel.UserSettingsFileName,
                "silentnotes_user_settings.config",
                "silentnotes_user_settings_dev.config");
            if (settingsPath == null)
                return;

            if (mode != ManualBackupRestoreMode.Replace || _settingsService == null)
            {
                notes.Add("Settings were left unchanged.");
                return;
            }

            result.SettingsRestored = _settingsService.TryReplaceSettingsFile(File.ReadAllBytes(settingsPath));
            notes.Add(result.SettingsRestored
                ? "Settings restored."
                : "Settings could not be restored.");
        }

        private static string FindRawFile(string tree, params string[] names)
        {
            string raw = Path.Combine(tree, "raw");
            if (!Directory.Exists(raw))
                return null;
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name))
                    continue;
                string path = Path.Combine(raw, name);
                if (File.Exists(path))
                    return path;
            }
            return null;
        }

        private static string SafeFileName(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            return Path.GetFileName(path);
        }

        private static T DeserializeXml<T>(byte[] bytes)
            where T : class
        {
            try
            {
                using (var stream = new MemoryStream(bytes))
                {
                    XDocument xml = XDocument.Load(stream);
                    return XmlUtils.DeserializeFromXmlDocument<T>(xml);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
