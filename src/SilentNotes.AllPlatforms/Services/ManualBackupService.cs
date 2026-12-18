// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SilentNotes.Crypto;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// Result of a manual backup.
    /// </summary>
    public class ManualBackupResult
    {
        /// <summary>Gets or sets a value indicating whether the backup was created successfully.</summary>
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the folder which contains the created backup.
        /// For an encrypted archive this is the parent folder; the archive path is <see cref="ArchivePath"/>.
        /// </summary>
        public string Folder { get; set; }

        /// <summary>Gets or sets the full path of the encrypted archive, when one was written.</summary>
        public string ArchivePath { get; set; }

        /// <summary>Gets or sets a value indicating whether the backup is a password-encrypted archive.</summary>
        public bool Encrypted { get; set; }

        /// <summary>Gets or sets a value indicating whether a scheduled run did nothing because it was not due.</summary>
        public bool Skipped { get; set; }

        /// <summary>Gets or sets the error message if the backup failed.</summary>
        public string Error { get; set; }

        /// <summary>Gets the list of written files (relative to <see cref="Folder"/>, or the archive name).</summary>
        public List<string> Files { get; } = new List<string>();
    }

    /// <summary>Options for creating a backup.</summary>
    public class ManualBackupRequest
    {
        /// <summary>Gets or sets the target folder, or null to use the default folder.</summary>
        public string Folder { get; set; }

        /// <summary>Gets or sets a value indicating whether the backup is sealed into an encrypted archive.</summary>
        public bool Encrypt { get; set; }

        /// <summary>Gets or sets the archive password. Required when <see cref="Encrypt"/> is true. Minimum length is 5.</summary>
        public string Password { get; set; }

        /// <summary>Gets or sets how many timestamped backups to keep. Zero keeps all of them.</summary>
        public int RetentionCount { get; set; }

        /// <summary>Gets or sets the key-derivation cost. Production backups use <see cref="KeyDerivationCostType.High"/>.</summary>
        public KeyDerivationCostType CostType { get; set; } = KeyDerivationCostType.High;

        /// <summary>Gets or sets an optional encryption algorithm name. When empty, the settings selection is used.</summary>
        public string EncryptorName { get; set; }

        /// <summary>Gets or sets an optional KDF name. When empty, the settings selection is used.</summary>
        public string KdfName { get; set; }
    }

    /// <summary>How a backup is applied onto the device.</summary>
    public enum ManualBackupRestoreMode
    {
        /// <summary>Keep the newer note, contact, bookmark and clipboard item. Settings stay as they are.</summary>
        Merge,

        /// <summary>Overwrite local notes, clipboard, article cache, vault, settings and attachments.</summary>
        Replace,
    }

    /// <summary>Options for restoring a backup folder or encrypted archive.</summary>
    public class ManualBackupRestoreRequest
    {
        /// <summary>Gets or sets a backup folder, a parent folder, or the path of an <c>.anotebak</c> file.</summary>
        public string SourcePath { get; set; }

        /// <summary>Gets or sets archive bytes picked by the user, used instead of <see cref="SourcePath"/> when set.</summary>
        public byte[] ArchiveContent { get; set; }

        /// <summary>Gets or sets the password for an encrypted archive.</summary>
        public string Password { get; set; }

        /// <summary>Gets or sets how the backup is applied.</summary>
        public ManualBackupRestoreMode Mode { get; set; }
    }

    /// <summary>Result of restoring a backup.</summary>
    public class ManualBackupRestoreResult
    {
        /// <summary>Gets or sets a value indicating whether the restore finished without a hard failure.</summary>
        public bool Success { get; set; }

        /// <summary>Gets or sets the error message when the restore failed.</summary>
        public string Error { get; set; }

        /// <summary>Gets or sets a short description of what was restored or left in place.</summary>
        public string Summary { get; set; }

        /// <summary>Gets or sets a value indicating whether the note repository was written.</summary>
        public bool RepositoryRestored { get; set; }

        /// <summary>Gets or sets a value indicating whether the clipboard history was written.</summary>
        public bool ClipboardRestored { get; set; }

        /// <summary>Gets or sets a value indicating whether the article cache was written.</summary>
        public bool RssRestored { get; set; }

        /// <summary>Gets or sets a value indicating whether the password vault file was written.</summary>
        public bool VaultRestored { get; set; }

        /// <summary>Gets or sets a value indicating whether the settings file was written.</summary>
        public bool SettingsRestored { get; set; }

        /// <summary>Gets or sets a value indicating whether note attachments were copied.</summary>
        public bool AttachmentsRestored { get; set; }
    }

    /// <summary>One timestamped backup found in the backup folder.</summary>
    public class ManualBackupEntry
    {
        /// <summary>Gets or sets the full path of the backup folder or archive.</summary>
        public string Path { get; set; }

        /// <summary>Gets or sets the file or folder name.</summary>
        public string Name { get; set; }

        /// <summary>Gets or sets a value indicating whether this entry is an encrypted archive.</summary>
        public bool IsEncrypted { get; set; }

        /// <summary>Gets or sets the local time encoded in the backup name.</summary>
        public DateTime CreatedLocal { get; set; }
    }

    /// <summary>
    /// Creates an on-demand backup of the local app data: the note repository, the clipboard
    /// history with its images, the SQLite article cache, the encrypted password vault, the
    /// settings file, note attachments, and human readable Markdown/JSON bundles.
    /// An optional password seals that tree into a Cryptor-encrypted zip (<c>.anotebak</c>).
    /// </summary>
    public interface IManualBackupService
    {
        /// <summary>Gets the default folder for backups, e.g. <c>/sdcard/anote/bak</c>.</summary>
        string DefaultFolder { get; }

        /// <summary>
        /// Creates a complete backup in a timestamped sub folder of <paramref name="folder"/>.
        /// </summary>
        /// <param name="folder">The target folder, or null/empty to use <see cref="DefaultFolder"/>.</param>
        /// <returns>The result of the backup.</returns>
        Task<ManualBackupResult> CreateBackupAsync(string folder);

        /// <summary>Creates a backup using <paramref name="request"/>.</summary>
        Task<ManualBackupResult> CreateBackupAsync(ManualBackupRequest request);

        /// <summary>Restores or merges a backup folder or encrypted archive.</summary>
        Task<ManualBackupRestoreResult> RestoreAsync(ManualBackupRestoreRequest request);

        /// <summary>Lists timestamped backups in <paramref name="folder"/>, newest first.</summary>
        IReadOnlyList<ManualBackupEntry> ListBackups(string folder);

        /// <summary>
        /// Deletes older timestamped backups in <paramref name="folder"/> until <paramref name="keepCount"/> remain.
        /// Zero keeps every backup.
        /// </summary>
        /// <returns>The number of backups removed.</returns>
        int ApplyRetention(string folder, int keepCount);

        /// <summary>
        /// Creates a backup when the saved schedule says one is due.
        /// </summary>
        /// <param name="utcNow">The clock to compare against the last run. Null uses the current UTC time.</param>
        Task<ManualBackupResult> RunScheduledBackupIfDueAsync(DateTime? utcNow = null);

        /// <summary>Gets the UTC time of the last scheduled run recorded for <paramref name="folder"/>.</summary>
        DateTime? GetLastScheduledRunUtc(string folder);
    }

    /// <inheritdoc/>
    public partial class ManualBackupService : IManualBackupService
    {
        /// <summary>Cryptor package name written into an encrypted backup archive.</summary>
        public const string CryptorPackageName = "AnoteBackup";

        /// <summary>File extension of a password-encrypted backup archive.</summary>
        public const string ArchiveExtension = ".anotebak";

        /// <summary>Name prefix of a timestamped backup folder or archive.</summary>
        public const string ArchivePrefix = "anote-backup-";

        /// <summary>Backup tree format written into <c>manifest.json</c>.</summary>
        public const int FormatVersion = 2;

        /// <summary>Minimum password length accepted by <see cref="Cryptor"/>.</summary>
        public const int MinPasswordLength = 5;

        private const string AttachmentFolderName = "attachments";
        private const string StateFileName = ".anote-backup-state.json";
        private const string ManifestFileName = "manifest.json";

        private static readonly Regex BackupNameRegex = new Regex(
            @"^anote-backup-(\d{8}-\d{6})(?:-(\d{2}))?(?:\.anotebak)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly IRepositoryStorageService _repositoryStorageService;
        private readonly IClipboardHistoryService _clipboardHistoryService;
        private readonly IRssArticleCacheService _rssArticleCacheService;
        private readonly IPasswordVaultService _passwordVaultService;
        private readonly ISettingsService _settingsService;
        private readonly ICryptoRandomService _randomService;
        private readonly object _syncRoot = new object();

        /// <summary>
        /// Initializes a new instance of the <see cref="ManualBackupService"/> class.
        /// </summary>
        public ManualBackupService(
            IRepositoryStorageService repositoryStorageService,
            IClipboardHistoryService clipboardHistoryService,
            IRssArticleCacheService rssArticleCacheService,
            IPasswordVaultService passwordVaultService = null,
            ISettingsService settingsService = null,
            ICryptoRandomService randomService = null)
        {
            _repositoryStorageService = repositoryStorageService;
            _clipboardHistoryService = clipboardHistoryService;
            _rssArticleCacheService = rssArticleCacheService;
            _passwordVaultService = passwordVaultService;
            _settingsService = settingsService;
            _randomService = randomService;
        }

        /// <inheritdoc/>
        public string DefaultFolder
        {
            get { return Path.Combine(AnotePaths.GetRootDirectory(), "bak"); }
        }

        /// <inheritdoc/>
        public Task<ManualBackupResult> CreateBackupAsync(string folder)
        {
            return CreateBackupAsync(new ManualBackupRequest { Folder = folder });
        }

        /// <inheritdoc/>
        public Task<ManualBackupResult> CreateBackupAsync(ManualBackupRequest request)
        {
            return Task.Run(() =>
            {
                lock (_syncRoot)
                {
                    return CreateBackup(request ?? new ManualBackupRequest());
                }
            });
        }

        /// <inheritdoc/>
        public IReadOnlyList<ManualBackupEntry> ListBackups(string folder)
        {
            lock (_syncRoot)
            {
                return ListBackupEntries(ResolveFolder(folder));
            }
        }

        /// <inheritdoc/>
        public int ApplyRetention(string folder, int keepCount)
        {
            lock (_syncRoot)
            {
                return ApplyRetentionCore(ResolveFolder(folder), keepCount);
            }
        }

        /// <inheritdoc/>
        public DateTime? GetLastScheduledRunUtc(string folder)
        {
            lock (_syncRoot)
            {
                return ReadLastRun(ResolveFolder(folder));
            }
        }

        /// <inheritdoc/>
        public Task<ManualBackupResult> RunScheduledBackupIfDueAsync(DateTime? utcNow = null)
        {
            return Task.Run(() =>
            {
                lock (_syncRoot)
                {
                    return RunScheduledBackupIfDue(utcNow ?? DateTime.UtcNow);
                }
            });
        }

        private ManualBackupResult RunScheduledBackupIfDue(DateTime utcNow)
        {
            if (_settingsService == null)
                return new ManualBackupResult { Success = false, Error = "Settings are not available." };

            SettingsModel settings = _settingsService.LoadSettingsOrDefault();
            if (settings == null || !settings.ManualBackupScheduleEnabled)
                return new ManualBackupResult { Success = true, Skipped = true };

            string folder = ResolveFolder(settings.ManualBackupFolder);
            int intervalHours = settings.ManualBackupIntervalHours < 1 ? 24 : settings.ManualBackupIntervalHours;
            DateTime? lastRun = ReadLastRun(folder);
            if (lastRun.HasValue && utcNow < lastRun.Value.AddHours(intervalHours))
                return new ManualBackupResult { Success = true, Skipped = true, Folder = folder };

            if (settings.ManualBackupEncrypt && !IsPasswordAcceptable(settings.ManualBackupPassword))
            {
                return new ManualBackupResult
                {
                    Success = false,
                    Error = "The backup password must be at least " + MinPasswordLength + " characters.",
                };
            }

            WriteLastRun(folder, utcNow);
            try
            {
                ManualBackupResult created = CreateBackup(new ManualBackupRequest
                {
                    Folder = folder,
                    Encrypt = settings.ManualBackupEncrypt,
                    Password = settings.ManualBackupPassword,
                    RetentionCount = settings.ManualBackupRetentionCount,
                    CostType = KeyDerivationCostType.High,
                });
                if (!created.Success)
                {
                    WriteLastRun(folder, lastRun);
                    AnoteFileLog.Warn("Backup", "Scheduled backup failed: " + created.Error);
                }
                else
                {
                    AnoteFileLog.Info("Backup", "Scheduled backup written to " + (created.ArchivePath ?? created.Folder));
                }
                return created;
            }
            catch (Exception ex)
            {
                try
                {
                    WriteLastRun(folder, lastRun);
                }
                catch (Exception)
                {
                }
                AnoteFileLog.Error("Backup", "Scheduled backup failed", ex);
                return new ManualBackupResult { Success = false, Error = ex.Message };
            }
        }

        private ManualBackupResult CreateBackup(ManualBackupRequest request)
        {
            var result = new ManualBackupResult();
            string buildFolder = null;
            bool encrypt = false;
            try
            {
                request = request ?? new ManualBackupRequest();
                encrypt = request.Encrypt;
                if (encrypt && !IsPasswordAcceptable(request.Password))
                {
                    result.Error = "The backup password must be at least " + MinPasswordLength + " characters.";
                    return result;
                }
                if (encrypt && _randomService == null)
                {
                    result.Error = "Encryption is not available.";
                    return result;
                }

                RepositoryStorageLoadResult loadResult = _repositoryStorageService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
                if (loadResult == RepositoryStorageLoadResult.InvalidRepository)
                {
                    result.Error = "The note repository could not be loaded.";
                    return result;
                }

                string rootFolder = ResolveFolder(request.Folder);
                Directory.CreateDirectory(rootFolder);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                buildFolder = encrypt
                    ? Path.Combine(Path.GetTempPath(), "anote-backup-build-" + Guid.NewGuid().ToString("N"))
                    : AllocateEntryPath(rootFolder, stamp, false);
                Directory.CreateDirectory(buildFolder);
                result.Folder = buildFolder;

                CopyRawFiles(buildFolder, result);
                WriteNoteBundles(buildFolder, repository, result);
                WriteClipboardBundle(buildFolder, result);
                WriteContactAndBookmarkBundles(buildFolder, repository, result);
                WriteManifest(buildFolder, result);

                if (encrypt)
                {
                    string archivePath = AllocateEntryPath(rootFolder, stamp, true);
                    byte[] zip = ZipDirectory(buildFolder);
                    byte[] cipher = EncryptArchive(zip, request);
                    WriteFile(archivePath, cipher);
                    result.Folder = rootFolder;
                    result.ArchivePath = archivePath;
                    result.Encrypted = true;
                    result.Files.Clear();
                    result.Files.Add(Path.GetFileName(archivePath));
                }

                try
                {
                    if (request.RetentionCount > 0)
                        ApplyRetentionCore(rootFolder, request.RetentionCount);
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Backup", "Retention cleanup failed", ex);
                }

                result.Success = true;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
            }
            finally
            {
                if (encrypt && !string.IsNullOrEmpty(buildFolder) && Directory.Exists(buildFolder))
                {
                    try
                    {
                        Directory.Delete(buildFolder, true);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            return result;
        }

        private string ResolveFolder(string folder)
        {
            return string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder.Trim();
        }

        private void CopyRawFiles(string backupFolder, ManualBackupResult result)
        {
            string rawFolder = Path.Combine(backupFolder, "raw");
            Directory.CreateDirectory(rawFolder);

            // Note repository (the main data file).
            byte[] repositoryBytes = _repositoryStorageService.LoadRepositoryFile();
            if (repositoryBytes != null && repositoryBytes.Length > 0)
            {
                WriteFile(Path.Combine(rawFolder, NoteRepositoryModel.RepositoryFileName), repositoryBytes);
                result.Files.Add("raw/" + NoteRepositoryModel.RepositoryFileName);
            }

            // Clipboard history and its images.
            string historyFile = _clipboardHistoryService.GetHistoryFilePath();
            if (!string.IsNullOrEmpty(historyFile) && File.Exists(historyFile))
            {
                WriteFile(Path.Combine(rawFolder, Path.GetFileName(historyFile)), File.ReadAllBytes(historyFile));
                result.Files.Add("raw/" + Path.GetFileName(historyFile));
            }

            string imageFolder = _clipboardHistoryService.GetImagesDirectoryPath();
            if (!string.IsNullOrEmpty(imageFolder) && Directory.Exists(imageFolder))
            {
                string imageTarget = Path.Combine(rawFolder, "clipboard_images");
                Directory.CreateDirectory(imageTarget);
                foreach (string imageFile in Directory.GetFiles(imageFolder))
                {
                    WriteFile(Path.Combine(imageTarget, Path.GetFileName(imageFile)), File.ReadAllBytes(imageFile));
                    result.Files.Add("raw/clipboard_images/" + Path.GetFileName(imageFile));
                }
            }

            // SQLite article cache (including its journal files when present).
            string databaseFile = _rssArticleCacheService.GetDatabaseFilePath();
            if (!string.IsNullOrEmpty(databaseFile))
            {
                foreach (string suffix in new[] { string.Empty, "-wal", "-shm" })
                {
                    string source = databaseFile + suffix;
                    if (!File.Exists(source))
                        continue;
                    string name = Path.GetFileName(source);
                    WriteFile(Path.Combine(rawFolder, name), File.ReadAllBytes(source));
                    result.Files.Add("raw/" + name);
                }
            }

            CopySensitiveStores(rawFolder, result);
        }

        /// <summary>
        /// Copies the password vault, settings and note attachments in the form already stored on
        /// disk. Vault entries and attachment bytes stay ciphertext. Settings secrets stay wrapped
        /// by the device keystore.
        /// </summary>
        private void CopySensitiveStores(string rawFolder, ManualBackupResult result)
        {
            byte[] vaultBytes = _passwordVaultService?.TryReadEncryptedBytes();
            if (vaultBytes != null && vaultBytes.Length > 0)
            {
                WriteFile(Path.Combine(rawFolder, PasswordVaultService.VaultFileName), vaultBytes);
                result.Files.Add("raw/" + PasswordVaultService.VaultFileName);
            }

            byte[] settingsBytes = _settingsService?.TryReadSettingsFile();
            if (settingsBytes != null && settingsBytes.Length > 0)
            {
                WriteFile(Path.Combine(rawFolder, SettingsModel.UserSettingsFileName), settingsBytes);
                result.Files.Add("raw/" + SettingsModel.UserSettingsFileName);
            }

            string location = null;
            try
            {
                location = _repositoryStorageService.GetLocation();
            }
            catch (Exception)
            {
                location = null;
            }
            if (string.IsNullOrEmpty(location))
                return;

            string attachments = Path.Combine(location, AttachmentFolderName);
            if (!Directory.Exists(attachments))
                return;

            CopyDirectory(
                attachments,
                Path.Combine(rawFolder, AttachmentFolderName),
                "raw/" + AttachmentFolderName,
                result);
        }

        private void WriteNoteBundles(string backupFolder, NoteRepositoryModel repository, ManualBackupResult result)
        {
            List<NoteModel> notes = repository.Notes
                .Where(note => !note.InRecyclingBin)
                .OrderByDescending(note => note.ModifiedAt)
                .ToList();

            string notesFolder = Path.Combine(backupFolder, "notes");
            Directory.CreateDirectory(notesFolder);

            var markdown = new StringBuilder();
            markdown.Append("# aNote backup ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).AppendLine();
            markdown.AppendLine();

            using (var jsonStream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(jsonStream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("exportedAt", DateTime.UtcNow.ToString("o"));
                    writer.WriteString("repositoryId", repository.Id.ToString());
                    writer.WriteNumber("noteCount", notes.Count);
                    writer.WriteStartArray("notes");
                    foreach (NoteModel note in notes)
                    {
                        bool locked = note.SafeId.HasValue && note.SafeId.Value != Guid.Empty;
                        string title = locked ? "Encrypted note" : NoteHtmlUtils.GetTitle(note.HtmlContent);
                        if (string.IsNullOrWhiteSpace(title))
                            title = "Untitled note";

                        writer.WriteStartObject();
                        writer.WriteString("id", note.Id.ToString());
                        writer.WriteString("title", title);
                        writer.WriteString("noteType", note.NoteType.ToString());
                        writer.WriteString("createdAt", note.CreatedAt.ToString("o"));
                        writer.WriteString("modifiedAt", note.ModifiedAt.ToString("o"));
                        writer.WriteBoolean("pinned", note.IsPinned);
                        writer.WriteBoolean("locked", locked);
                        writer.WriteStartArray("tags");
                        foreach (string tag in note.Tags ?? new List<string>())
                            writer.WriteStringValue(tag);
                        writer.WriteEndArray();
                        if (!locked)
                        {
                            writer.WriteString("html", note.HtmlContent);
                            writer.WriteString("markdown", SimpleHtmlToMarkdown.Convert(note.HtmlContent));
                        }
                        writer.WriteEndObject();

                        markdown.Append("## ").Append(title).AppendLine();
                        markdown.Append("_").Append(note.ModifiedAt.ToString("yyyy-MM-dd HH:mm")).Append("_");
                        if (note.Tags != null && note.Tags.Count > 0)
                            markdown.Append(" · ").Append(string.Join(", ", note.Tags));
                        markdown.AppendLine().AppendLine();
                        if (locked)
                        {
                            markdown.AppendLine("> This note is protected by a safe, its content is only available in the encrypted repository.");
                        }
                        else
                        {
                            markdown.AppendLine(SimpleHtmlToMarkdown.Convert(note.HtmlContent));
                            WriteFile(
                                Path.Combine(notesFolder, NoteHtmlUtils.Slugify(title) + "-" + note.Id.ToString("N") + ".md"),
                                Encoding.UTF8.GetBytes(SimpleHtmlToMarkdown.Convert(note.HtmlContent)));
                        }
                        markdown.AppendLine();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                WriteFile(Path.Combine(backupFolder, "notes.json"), jsonStream.ToArray());
                result.Files.Add("notes.json");
            }

            WriteFile(Path.Combine(backupFolder, "notes.md"), Encoding.UTF8.GetBytes(markdown.ToString()));
            result.Files.Add("notes.md");
            result.Files.Add("notes/");
        }

        private void WriteClipboardBundle(string backupFolder, ManualBackupResult result)
        {
            ClipboardHistoryModel history = _clipboardHistoryService.LoadHistoryOrDefault();
            List<ClipboardItemModel> items = history.Items
                .Where(item => !item.IsDeleted)
                .OrderByDescending(item => item.CreatedUtc)
                .ToList();

            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("exportedAt", DateTime.UtcNow.ToString("o"));
                    writer.WriteNumber("itemCount", items.Count);
                    writer.WriteStartArray("items");
                    foreach (ClipboardItemModel item in items)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", item.Id.ToString());
                        writer.WriteString("createdAt", item.CreatedUtc.ToString("o"));
                        writer.WriteBoolean("favorite", item.IsFavorite);
                        writer.WriteString("kind", item.Kind.ToString());
                        if (item.Kind == ClipboardItemKind.Text)
                            writer.WriteString("text", item.Text);
                        else
                            writer.WriteString("imageFileName", item.ImageFileName);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                WriteFile(Path.Combine(backupFolder, "clipboard.json"), stream.ToArray());
                result.Files.Add("clipboard.json");
            }
        }

        private void WriteContactAndBookmarkBundles(string backupFolder, NoteRepositoryModel repository, ManualBackupResult result)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteStartArray("contacts");
                    foreach (ContactModel contact in repository.Contacts)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", contact.Id.ToString());
                        writer.WriteString("name", contact.Name);
                        writer.WriteStartArray("phones");
                        foreach (string phone in contact.Phones)
                            writer.WriteStringValue(phone);
                        writer.WriteEndArray();
                        if (!string.IsNullOrEmpty(contact.Notes))
                            writer.WriteString("notes", contact.Notes);
                        if (contact.FollowUpIntervalDays != 0)
                            writer.WriteNumber("followUpIntervalDays", contact.FollowUpIntervalDays);
                        if (contact.LastInteractionUtc.HasValue)
                            writer.WriteString("lastInteractionUtc", contact.LastInteractionUtc.Value.ToString("o"));
                        if (contact.NextFollowUpUtc.HasValue)
                            writer.WriteString("nextFollowUpUtc", contact.NextFollowUpUtc.Value.ToString("o"));
                        if (contact.InteractionLog.Count > 0)
                        {
                            writer.WriteStartArray("interactionLog");
                            foreach (ContactInteractionEntryModel entry in contact.InteractionLog)
                            {
                                writer.WriteStartObject();
                                writer.WriteString("utc", entry.Utc.ToString("o"));
                                writer.WriteString("summary", entry.Summary);
                                writer.WriteEndObject();
                            }
                            writer.WriteEndArray();
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                WriteFile(Path.Combine(backupFolder, "contacts.json"), stream.ToArray());
                result.Files.Add("contacts.json");
            }

            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteStartArray("bookmarks");
                    foreach (BookmarkModel bookmark in repository.Bookmarks)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", bookmark.Id.ToString());
                        writer.WriteString("title", bookmark.Title);
                        writer.WriteString("url", bookmark.Url);
                        writer.WriteString("quote", bookmark.Quote);
                        writer.WriteString("note", bookmark.Note);
                        writer.WriteString("modifiedAt", bookmark.ModifiedAt.ToString("o"));
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                WriteFile(Path.Combine(backupFolder, "bookmarks.json"), stream.ToArray());
                result.Files.Add("bookmarks.json");
            }
        }

        private static void WriteManifest(string backupFolder, ManualBackupResult result)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("format", FormatVersion);
                    writer.WriteString("createdAt", DateTime.UtcNow.ToString("o"));
                    writer.WriteString("app", "anote");
                    writer.WriteEndObject();
                }
                WriteFile(Path.Combine(backupFolder, ManifestFileName), stream.ToArray());
            }
            result.Files.Add(ManifestFileName);
        }

        private byte[] EncryptArchive(byte[] zip, ManualBackupRequest request)
        {
            SecureString password = CryptoUtils.StringToSecureString(request.Password);
            try
            {
                string encryptorName = request.EncryptorName;
                string kdfName = request.KdfName;
                if (string.IsNullOrWhiteSpace(encryptorName) || string.IsNullOrWhiteSpace(kdfName))
                {
                    SettingsModel settings = _settingsService?.LoadSettingsOrDefault();
                    if (string.IsNullOrWhiteSpace(encryptorName))
                        encryptorName = settings?.SelectedEncryptionAlgorithm ?? SettingsModel.GetDefaultEncryptionAlgorithmName();
                    if (string.IsNullOrWhiteSpace(kdfName))
                        kdfName = settings?.SelectedKdfAlgorithm ?? SettingsModel.GetDefaultKdfAlgorithmName();
                }

                ICryptor cryptor = new Cryptor(CryptorPackageName, _randomService);
                return cryptor.Encrypt(zip, password, request.CostType, encryptorName, kdfName);
            }
            finally
            {
                password?.Dispose();
            }
        }

        private static byte[] DecryptArchive(byte[] cipher, string password)
        {
            SecureString secure = CryptoUtils.StringToSecureString(password);
            try
            {
                ICryptor cryptor = new Cryptor(CryptorPackageName, null);
                return cryptor.Decrypt(cipher, secure, out _);
            }
            finally
            {
                secure?.Dispose();
            }
        }

        private static bool IsPasswordAcceptable(string password)
        {
            return !string.IsNullOrEmpty(password) && password.Length >= MinPasswordLength;
        }

        private static byte[] ZipDirectory(string directory)
        {
            using (var output = new MemoryStream())
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    {
                        string relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
                        if (string.IsNullOrEmpty(relative) || relative.Contains("..", StringComparison.Ordinal))
                            continue;
                        ZipArchiveEntry entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
                        using (Stream entryStream = entry.Open())
                        using (FileStream input = File.OpenRead(file))
                        {
                            input.CopyTo(entryStream);
                        }
                    }
                }
                return output.ToArray();
            }
        }

        private static void ExtractZipToDirectory(byte[] zipBytes, string destination)
        {
            string root = Path.GetFullPath(destination);
            string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;

            using (var input = new MemoryStream(zipBytes))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    string relative = (entry.FullName ?? string.Empty).Replace('\\', '/').Trim();
                    if (relative.StartsWith("/", StringComparison.Ordinal) ||
                        Path.IsPathRooted(relative) ||
                        relative.Split('/').Any(segment => segment == ".."))
                    {
                        throw new InvalidDataException("The backup archive contains an unsafe path.");
                    }

                    string target = Path.GetFullPath(Path.Combine(root, relative));
                    if (!target.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The backup archive contains an unsafe path.");

                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, overwrite: true);
                }
            }
        }

        private static bool LooksLikeZip(byte[] data)
        {
            return data != null && data.Length > 4 && data[0] == 0x50 && data[1] == 0x4B;
        }

        private static bool IsBackupTree(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return false;
            return File.Exists(Path.Combine(directory, ManifestFileName))
                || File.Exists(Path.Combine(directory, "notes.json"))
                || Directory.Exists(Path.Combine(directory, "raw"));
        }

        private static string AllocateEntryPath(string root, string stamp, bool encrypted)
        {
            for (int sequence = 0; sequence < 100; sequence++)
            {
                string suffix = sequence == 0
                    ? string.Empty
                    : "-" + sequence.ToString("00", CultureInfo.InvariantCulture);
                string name = ArchivePrefix + stamp + suffix + (encrypted ? ArchiveExtension : string.Empty);
                string path = Path.Combine(root, name);
                if (!Directory.Exists(path) && !File.Exists(path))
                    return path;
            }
            throw new IOException("Could not allocate a backup name.");
        }

        private List<ManualBackupEntry> ListBackupEntries(string folder)
        {
            var result = new List<ManualBackupEntry>();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return result;

            foreach (string path in Directory.EnumerateFileSystemEntries(folder))
            {
                string name = Path.GetFileName(path);
                if (!TryParseBackupName(name, out DateTime stamp, out int sequence, out bool encrypted))
                    continue;
                if (encrypted && !File.Exists(path))
                    continue;
                if (!encrypted && !Directory.Exists(path))
                    continue;
                result.Add(new ManualBackupEntry
                {
                    Path = path,
                    Name = name,
                    IsEncrypted = encrypted,
                    CreatedLocal = stamp.AddMilliseconds(sequence),
                });
            }

            result.Sort((left, right) => right.CreatedLocal.CompareTo(left.CreatedLocal));
            return result;
        }

        private static bool TryParseBackupName(string name, out DateTime stamp, out int sequence, out bool encrypted)
        {
            stamp = default;
            sequence = 0;
            encrypted = false;
            if (string.IsNullOrEmpty(name))
                return false;

            Match match = BackupNameRegex.Match(name);
            if (!match.Success)
                return false;
            if (!DateTime.TryParseExact(
                match.Groups[1].Value,
                "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out stamp))
            {
                return false;
            }
            if (match.Groups[2].Success)
                sequence = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            encrypted = name.EndsWith(ArchiveExtension, StringComparison.OrdinalIgnoreCase);
            return true;
        }

        private int ApplyRetentionCore(string folder, int keepCount)
        {
            if (keepCount <= 0 || string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return 0;

            List<ManualBackupEntry> entries = ListBackupEntries(folder);
            if (entries.Count <= keepCount)
                return 0;

            int removed = 0;
            for (int i = keepCount; i < entries.Count; i++)
            {
                try
                {
                    if (Directory.Exists(entries[i].Path))
                        Directory.Delete(entries[i].Path, true);
                    else if (File.Exists(entries[i].Path))
                        File.Delete(entries[i].Path);
                    removed++;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Backup", "Could not delete old backup " + entries[i].Path, ex);
                }
            }
            return removed;
        }

        private static string StateFilePath(string folder)
        {
            return Path.Combine(folder, StateFileName);
        }

        private static DateTime? ReadLastRun(string folder)
        {
            try
            {
                string path = StateFilePath(folder);
                if (!File.Exists(path))
                    return null;
                using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(path)))
                {
                    if (!document.RootElement.TryGetProperty("lastRunUtc", out JsonElement property))
                        return null;
                    string text = property.GetString();
                    if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                        return parsed.ToUniversalTime();
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static void WriteLastRun(string folder, DateTime? utc)
        {
            Directory.CreateDirectory(folder);
            string path = StateFilePath(folder);
            if (!utc.HasValue)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            string json = "{\"lastRunUtc\":\"" + utc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) + "\"}";
            WriteFile(path, Encoding.UTF8.GetBytes(json));
        }

        private static void CopyDirectory(string source, string target, string relativePrefix, ManualBackupResult result, bool overwrite = true)
        {
            if (!Directory.Exists(source))
                return;

            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(source, file).Replace('\\', '/');
                if (string.IsNullOrEmpty(relative) || relative.Split('/').Any(segment => segment == ".."))
                    continue;
                string destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!overwrite && File.Exists(destination))
                    continue;
                WriteFile(destination, File.ReadAllBytes(file));
                if (result != null && relativePrefix != null)
                    result.Files.Add(relativePrefix + "/" + relative);
            }
        }

        private static void WriteFile(string path, byte[] content)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllBytes(path, content);
        }
    }
}
