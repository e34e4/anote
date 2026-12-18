using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SilentNotes.Crypto;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace AnoteDecrypt
{
    /// <summary>
    /// Applies a note or clipboard edit to the repository the companion last showed, then merges
    /// that repository with a freshly downloaded copy using <see cref="NoteRepositoryMerger"/>
    /// before it is encrypted for WebDAV PUT.
    /// </summary>
    static class RepositoryEditor
    {
        public static int Apply(string[] args)
        {
            string code = null;
            string baselinePath = null;
            string remotePath = null;
            string editPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--code" && i + 1 < args.Length)
                    code = args[++i];
                else if (args[i] == "--baseline" && i + 1 < args.Length)
                    baselinePath = args[++i];
                else if (args[i] == "--remote" && i + 1 < args.Length)
                    remotePath = args[++i];
                else if (args[i] == "--edit" && i + 1 < args.Length)
                    editPath = args[++i];
            }

            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(baselinePath) || string.IsNullOrWhiteSpace(remotePath))
            {
                Console.Error.WriteLine("Usage: AnoteDecrypt --apply --code <transfer-code> --baseline <cipher> --remote <cipher> [--edit <json>]");
                return 1;
            }

            try
            {
                string editJson = string.IsNullOrWhiteSpace(editPath) ? "{}" : File.ReadAllText(editPath);
                byte[] merged = ApplyBytes(File.ReadAllBytes(baselinePath), File.ReadAllBytes(remotePath), code, editJson);
                using Stream stdout = Console.OpenStandardOutput();
                stdout.Write(merged, 0, merged.Length);
                stdout.Flush();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        public static byte[] ApplyBytes(byte[] baselineCipher, byte[] remoteCipher, string transferCode, string editJson)
        {
            string sanitized = Sanitize(transferCode);
            if (sanitized.Length < 5)
                throw new InvalidOperationException("Transfer code looks too short after removing spaces/dashes.");

            using SecureString password = SecureStringExtensions.StringToSecureString(sanitized);
            NoteRepositoryModel baseline = Load(Decrypt(baselineCipher, password));
            NoteRepositoryModel remote = Load(Decrypt(remoteCipher, password));
            NoteRepositoryModel merged = ApplyAndMerge(baseline, remote, editJson);
            return Encrypt(merged, remoteCipher, password);
        }

        public static NoteRepositoryModel ApplyAndMerge(NoteRepositoryModel baseline, NoteRepositoryModel remote, string editJson)
        {
            if (baseline == null)
                throw new ArgumentNullException(nameof(baseline));
            if (remote == null)
                throw new ArgumentNullException(nameof(remote));

            using JsonDocument document = JsonDocument.Parse(string.IsNullOrWhiteSpace(editJson) ? "{}" : editJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Edit JSON must be an object.");

            if (root.TryGetProperty("notes", out JsonElement notes) && notes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement edit in notes.EnumerateArray())
                    ApplyNote(baseline, remote, edit);
            }

            if (root.TryGetProperty("clipboard", out JsonElement clips) && clips.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement edit in clips.EnumerateArray())
                    ApplyClipboard(baseline, remote, edit);
            }

            var merger = new NoteRepositoryMerger();
            NoteRepositoryModel merged = merger.Merge(baseline, remote);
            merged.Clipboard = MergeClipboard(baseline.Clipboard, remote.Clipboard);
            return merged;
        }

        public static int SelfTest()
        {
            try
            {
                RunSelfTest();
                Console.WriteLine("ok");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        private static void RunSelfTest()
        {
            Guid targetId = Guid.NewGuid();
            if (!NoteWebLinks.LinksTo("<p>anote://note/" + targetId.ToString("N") + "</p>", targetId, null))
                throw new InvalidOperationException("self-test: compact note link was not detected");
            if (!NoteWebLinks.LinksTo("<p>See [[Alpha]]</p>", targetId, "Alpha"))
                throw new InvalidOperationException("self-test: title shorthand was not detected");
            if (NoteWebLinks.LinksTo("<p>[[bookmark:Alpha]]</p>", targetId, "Alpha"))
                throw new InvalidOperationException("self-test: bookmark shorthand was treated as a note link");

            var baseline = new NoteRepositoryModel();
            var kept = new NoteModel
            {
                HtmlContent = "<p>local-a</p>",
                ModifiedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            var edited = new NoteModel
            {
                HtmlContent = "<p>base-b</p>",
                ModifiedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            baseline.Notes.Add(kept);
            baseline.Notes.Add(edited);
            Guid clipId = Guid.NewGuid();
            baseline.Clipboard.Add(new ClipboardTransferItemModel
            {
                Id = clipId,
                Kind = ClipboardItemKind.Text,
                Text = "old clip",
                CreatedUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            Guid bookmarkId = Guid.NewGuid();
            baseline.Bookmarks.Add(new BookmarkModel
            {
                Id = bookmarkId,
                Title = "Local mark",
                Url = "https://example.com/local",
                ModifiedAt = new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });

            var remote = new NoteRepositoryModel { Id = baseline.Id };
            remote.Notes.Add(new NoteModel
            {
                Id = kept.Id,
                HtmlContent = "<p>remote-a</p>",
                ModifiedAt = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            remote.Notes.Add(new NoteModel
            {
                Id = edited.Id,
                HtmlContent = "<p>base-b</p>",
                ModifiedAt = edited.ModifiedAt,
            });
            var remoteOnly = new NoteModel
            {
                HtmlContent = "<p>remote-c</p>",
                ModifiedAt = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            remote.Notes.Add(remoteOnly);
            Guid remoteClipId = Guid.NewGuid();
            remote.Clipboard.Add(new ClipboardTransferItemModel
            {
                Id = clipId,
                Kind = ClipboardItemKind.Text,
                Text = "old clip",
                CreatedUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            remote.Clipboard.Add(new ClipboardTransferItemModel
            {
                Id = remoteClipId,
                Kind = ClipboardItemKind.Text,
                Text = "from phone",
                CreatedUtc = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ModifiedUtc = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            remote.Bookmarks.Add(new BookmarkModel
            {
                Id = bookmarkId,
                Title = "Remote mark",
                Url = "https://example.com/remote",
                ModifiedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });

            string edit = "{\"notes\":[{\"id\":\"" + edited.Id.ToString("D") + "\",\"html\":\"<p>edited-b</p>\"}],\"clipboard\":[{\"id\":\"" + clipId.ToString("D") + "\",\"text\":\"new clip\"}]}";
            NoteRepositoryModel merged = ApplyAndMerge(baseline, remote, edit);
            NoteModel mergedKept = merged.Notes.FindById(kept.Id);
            NoteModel mergedEdited = merged.Notes.FindById(edited.Id);
            NoteModel mergedRemote = merged.Notes.FindById(remoteOnly.Id);
            if (mergedKept == null || !mergedKept.HtmlContent.Contains("remote-a", StringComparison.Ordinal))
                throw new InvalidOperationException("self-test: newer remote note did not win");
            if (mergedEdited == null || !mergedEdited.HtmlContent.Contains("edited-b", StringComparison.Ordinal))
                throw new InvalidOperationException("self-test: companion edit did not win");
            if (mergedRemote == null)
                throw new InvalidOperationException("self-test: remote-only note was dropped");
            if (merged.Bookmarks.FindById(bookmarkId)?.Title != "Remote mark")
                throw new InvalidOperationException("self-test: newer bookmark did not win");
            ClipboardTransferItemModel mergedClip = merged.Clipboard.FindById(clipId);
            if (mergedClip == null || mergedClip.Text != "new clip")
                throw new InvalidOperationException("self-test: clipboard edit was lost");
            if (merged.Clipboard.FindById(remoteClipId) == null)
                throw new InvalidOperationException("self-test: remote clipboard item was dropped");

            try
            {
                ApplyAndMerge(baseline, remote, "{\"notes\":[{\"id\":\"" + kept.Id.ToString("D") + "\",\"html\":\"<p>too late</p>\"}]}");
                throw new InvalidOperationException("self-test: stale note edit was accepted");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("another device", StringComparison.Ordinal))
            {
            }

            const string code = "test-transfer-code";
            using SecureString password = SecureStringExtensions.StringToSecureString(Sanitize(code));
            byte[] baselineCipher = Encrypt(baseline, null, password);
            byte[] remoteCipher = Encrypt(remote, baselineCipher, password);
            byte[] stored = ApplyBytes(baselineCipher, remoteCipher, code, edit);
            NoteRepositoryModel roundTrip = Load(Decrypt(stored, password));
            if (roundTrip.Notes.FindById(edited.Id)?.HtmlContent?.Contains("edited-b", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("self-test: encrypted round-trip lost the edit");
            if (roundTrip.Clipboard.FindById(clipId)?.Text != "new clip")
                throw new InvalidOperationException("self-test: encrypted round-trip lost the clip");
        }

        private static void ApplyNote(NoteRepositoryModel local, NoteRepositoryModel remote, JsonElement edit)
        {
            if (!edit.TryGetProperty("html", out JsonElement htmlElement) || htmlElement.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("Note html is required.");

            string html = XmlUtils.SanitizeXmlString(htmlElement.GetString());
            if (string.IsNullOrWhiteSpace(html))
                throw new InvalidOperationException("Note html is empty.");

            Guid id = ReadGuid(edit);
            NoteModel note = id == Guid.Empty ? null : local.Notes.FindById(id);
            if (note == null)
            {
                if (id != Guid.Empty && remote.DeletedNotes.Any(item => item.Id == id))
                    throw new InvalidOperationException("Note was deleted on another device. Refresh and try again.");

                note = new NoteModel
                {
                    HtmlContent = html,
                    ModifiedAt = DateTime.UtcNow,
                };
                if (id != Guid.Empty)
                    note.Id = id;
                note.CreatedAt = note.ModifiedAt;
                local.Notes.Insert(0, note);
                local.RefreshOrderModifiedAt();
                return;
            }

            if (note.InRecyclingBin || note.ShoppingModeActive || IsLocked(note))
                throw new InvalidOperationException("This note cannot be edited from the companion.");

            NoteModel remoteNote = remote.Notes.FindById(note.Id);
            if (remote.DeletedNotes.Any(item => item.Id == note.Id) ||
                (remoteNote != null && remoteNote.ModifiedAt > note.ModifiedAt))
            {
                throw new InvalidOperationException("Note was updated on another device. Refresh and try again.");
            }

            note.HtmlContent = html;
            note.ModifiedAt = DateTime.UtcNow;
        }

        private static void ApplyClipboard(NoteRepositoryModel local, NoteRepositoryModel remote, JsonElement edit)
        {
            bool deleted = edit.TryGetProperty("deleted", out JsonElement deletedElement) &&
                deletedElement.ValueKind == JsonValueKind.True;
            string text = edit.TryGetProperty("text", out JsonElement textElement) && textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString()
                : null;
            if (!deleted && string.IsNullOrEmpty(text))
                throw new InvalidOperationException("Clipboard text is required.");

            Guid id = ReadGuid(edit);
            ClipboardTransferItemModel item = id == Guid.Empty ? null : local.Clipboard.FindById(id);
            ClipboardTransferItemModel remoteItem = id == Guid.Empty ? null : remote.Clipboard.FindById(id);
            if (item != null && remoteItem != null && remoteItem.ModifiedUtc > item.ModifiedUtc)
                throw new InvalidOperationException("Clipboard item was updated on another device. Refresh and try again.");

            if (item == null)
            {
                item = new ClipboardTransferItemModel
                {
                    Id = id == Guid.Empty ? Guid.NewGuid() : id,
                    Kind = ClipboardItemKind.Text,
                    CreatedUtc = DateTime.UtcNow,
                };
                local.Clipboard.Insert(0, item);
            }
            else if (item.Kind != ClipboardItemKind.Text && !deleted)
            {
                throw new InvalidOperationException("Only text clips can be edited from the companion.");
            }

            item.ModifiedUtc = DateTime.UtcNow;
            if (deleted)
            {
                item.IsDeleted = true;
                return;
            }

            item.IsDeleted = false;
            item.Text = text;
            item.ContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }

        private static ClipboardTransferListModel MergeClipboard(
            ClipboardTransferListModel local,
            ClipboardTransferListModel remote)
        {
            var map = new Dictionary<Guid, ClipboardTransferItemModel>();
            foreach (ClipboardTransferItemModel item in local ?? new ClipboardTransferListModel())
            {
                if (item != null && item.Id != Guid.Empty)
                    map[item.Id] = item.Clone();
            }

            foreach (ClipboardTransferItemModel item in remote ?? new ClipboardTransferListModel())
            {
                if (item == null || item.Id == Guid.Empty)
                    continue;
                if (!map.TryGetValue(item.Id, out ClipboardTransferItemModel existing) || item.ModifiedUtc > existing.ModifiedUtc)
                    map[item.Id] = item.Clone();
            }

            var merged = new ClipboardTransferListModel();
            foreach (ClipboardTransferItemModel item in map.Values.OrderByDescending(item => item.CreatedUtc))
                merged.Add(item);
            return merged;
        }

        private static Guid ReadGuid(JsonElement edit)
        {
            if (!edit.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.String)
                return Guid.Empty;
            string text = idElement.GetString();
            if (string.IsNullOrWhiteSpace(text))
                return Guid.Empty;
            if (!Guid.TryParse(text, out Guid id))
                throw new InvalidOperationException("Id is not a guid.");
            return id;
        }

        private static bool IsLocked(NoteModel note)
        {
            return note.SafeId.HasValue && note.SafeId.Value != Guid.Empty;
        }

        private static byte[] Decrypt(byte[] cipher, SecureString password)
        {
            var cryptor = new Cryptor("SilentNotes", null);
            return cryptor.Decrypt(cipher, password, out _);
        }

        private static byte[] Encrypt(NoteRepositoryModel repository, byte[] sampleCipher, SecureString password)
        {
            string algorithm = BouncyCastleXChaCha20.CryptoAlgorithmName;
            string kdf = Pbkdf2.CryptoKdfName;
            string compression = Cryptor.CompressionGzip;
            if (sampleCipher != null && sampleCipher.Length > 0)
            {
                try
                {
                    CryptoHeaderPacker.UnpackHeaderAndCipher(sampleCipher, "SilentNotes", out CryptoHeader header, out _);
                    if (!string.IsNullOrWhiteSpace(header.AlgorithmName))
                        algorithm = header.AlgorithmName;
                    if (!string.IsNullOrWhiteSpace(header.KdfName))
                        kdf = header.KdfName;
                    compression = string.IsNullOrWhiteSpace(header.Compression) ? null : header.Compression;
                }
                catch (Exception)
                {
                }
            }

            byte[] xml = XmlUtils.SerializeToXmlBytes(repository);
            var cryptor = new Cryptor("SilentNotes", new CryptoRandom());
            return cryptor.Encrypt(xml, password, KeyDerivationCostType.Low, algorithm, kdf, compression);
        }

        private static NoteRepositoryModel Load(byte[] plain)
        {
            using var stream = new MemoryStream(plain);
            XDocument document = XDocument.Load(stream);
            return XmlUtils.DeserializeFromXmlDocument<NoteRepositoryModel>(document);
        }

        private static string Sanitize(string code)
        {
            return (code ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty).Trim();
        }

        private sealed class CryptoRandom : ICryptoRandomSource
        {
            public byte[] GetRandomBytes(int numberOfBytes)
            {
                byte[] buffer = new byte[numberOfBytes];
                RandomNumberGenerator.Fill(buffer);
                return buffer;
            }
        }
    }
}
