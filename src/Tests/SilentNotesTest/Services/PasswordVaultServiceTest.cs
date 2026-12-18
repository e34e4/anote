using System;
using System.IO;
using System.Security;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Crypto;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace AnoteTest.Services
{
    [TestClass]
    public class PasswordVaultServiceTest
    {
        private const string Master = "vault-master";
        private const string Pin = "13579";
        private const string SecretPassword = "VaultSecret99";
        private const string TotpSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

        private string _directory;

        [TestInitialize]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "anote_vault_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TestCleanup]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_directory))
                    Directory.Delete(_directory, true);
            }
            catch
            {
            }
        }

        [TestMethod]
        public void CreateUnlock_EncryptsSecretsAndRoundTripsTotp()
        {
            var settings = new SettingsModel
            {
                SelectedEncryptionAlgorithm = BouncyCastleXChaCha20.CryptoAlgorithmName,
                SelectedKdfAlgorithm = Pbkdf2.CryptoKdfName,
            };
            var service = CreateService(settings);

            Assert.IsFalse(service.CreateVault(null));
            Assert.IsFalse(service.CreateVault(Secret("1234")));
            Assert.IsFalse(File.Exists(VaultPath));

            Assert.IsTrue(service.CreateVault(Secret(Master)));
            Assert.IsFalse(service.CreateVault(Secret(Master)));
            Assert.IsTrue(service.IsUnlocked);
            Assert.IsFalse(service.HasPin);

            service.Vault.Entries.Add(new PasswordEntryModel
            {
                Name = "Example",
                Username = "ada",
                Password = SecretPassword,
                TotpSecret = TotpSecret,
                TotpPeriod = 30,
                TotpDigits = 6,
                Uris = { "https://www.Example.com/login", "androidapp://com.Example.App" },
            });
            Assert.IsTrue(service.Save());

            byte[] stored = File.ReadAllBytes(VaultPath);
            string storedText = Encoding.UTF8.GetString(stored);
            Assert.IsFalse(storedText.Contains(SecretPassword));
            Assert.IsFalse(storedText.Contains(TotpSecret));
            Assert.IsFalse(storedText.Contains(Master));

            var locked = CreateService(settings);
            Assert.IsFalse(locked.UnlockWithMaster(Secret("wrong-password")));
            Assert.IsFalse(locked.IsUnlocked);
            Assert.AreEqual(0, locked.FindMatches("example.com").Count);

            Assert.IsTrue(locked.UnlockWithMaster(Secret(Master)));
            Assert.AreEqual(1, locked.Vault.Entries.Count);
            PasswordEntryModel entry = locked.Vault.Entries[0];
            Assert.AreEqual(SecretPassword, entry.Password);
            Assert.AreEqual(TotpSecret, entry.TotpSecret);
            Assert.AreEqual("287082", TotpService.GenerateCode(entry.TotpSecret, entry.TotpPeriod, entry.TotpDigits, DateTime.UnixEpoch.AddSeconds(59)));

            Assert.AreEqual(1, locked.FindMatches("https://example.com/account").Count);
            Assert.AreEqual(1, locked.FindMatches("androidapp://com.example.app").Count);
            Assert.AreEqual(0, locked.FindMatches("other.example").Count);

            Assert.IsTrue(locked.TryCopyMasterPassword(out SecureString copy));
            Assert.AreEqual(Master, copy.SecureStringToString());
            copy.Dispose();

            locked.Lock();
            Assert.IsFalse(locked.IsUnlocked);
            Assert.IsFalse(locked.TryCopyMasterPassword(out _));
            Assert.AreEqual(0, locked.FindMatches("example.com").Count);
        }

        [TestMethod]
        public void Pin_UnlocksWrapAndCanBeCleared()
        {
            var settings = FastSettings();
            var service = CreateService(settings);
            Assert.IsTrue(service.CreateVault(Secret(Master)));
            Assert.IsFalse(service.SetPin(Secret("1234")));
            Assert.IsFalse(service.HasPin);
            Assert.IsTrue(service.SetPin(Secret(Pin)));
            Assert.IsTrue(service.HasPin);
            Assert.IsFalse(settings.SerializeablePasswordVaultPinWrap.Contains(Master));
            Assert.IsFalse(settings.SerializeablePasswordVaultPinWrap.Contains(Pin));

            service.Lock();
            Assert.IsFalse(service.UnlockWithPin(Secret("98765")));
            Assert.IsFalse(service.IsUnlocked);
            Assert.IsTrue(service.UnlockWithPin(Secret(Pin)));
            Assert.IsTrue(service.IsUnlocked);

            service.ClearPin();
            service.Lock();
            Assert.IsFalse(service.HasPin);
            Assert.IsFalse(service.UnlockWithPin(Secret(Pin)));
            Assert.IsTrue(service.UnlockWithMaster(Secret(Master)));
        }

        [TestMethod]
        public void Merge_KeepsNewerVaultAndRejectsGarbage()
        {
            var settings = FastSettings();
            var service = CreateService(settings);
            Assert.AreEqual(PasswordVaultMergeResult.Locked, service.TryMergeRemoteCipher(new byte[64]));

            Assert.IsTrue(service.CreateVault(Secret(Master)));
            service.Vault.Entries.Add(new PasswordEntryModel { Name = "local-only", Password = "local" });
            Assert.IsTrue(service.Save());
            byte[] older = File.ReadAllBytes(VaultPath);

            Thread.Sleep(50);
            service.Vault.Entries.Add(new PasswordEntryModel { Name = "remote-new", Password = "remote" });
            Assert.IsTrue(service.Save());
            byte[] newer = File.ReadAllBytes(VaultPath);
            Assert.AreNotEqual(older.Length, newer.Length);

            Assert.IsTrue(service.WriteEncryptedBytesAndLock(older));
            Assert.IsFalse(service.IsUnlocked);
            Assert.IsTrue(service.UnlockWithMaster(Secret(Master)));
            Assert.AreEqual(1, service.Vault.Entries.Count);

            Assert.AreEqual(PasswordVaultMergeResult.RemoteApplied, service.TryMergeRemoteCipher(newer));
            CollectionAssert.AreEquivalent(
                new[] { "local-only", "remote-new" },
                service.Vault.Entries.ConvertAll(entry => entry.Name));

            Assert.AreEqual(PasswordVaultMergeResult.LocalKept, service.TryMergeRemoteCipher(older));
            Assert.AreEqual(2, service.Vault.Entries.Count);
            Assert.AreEqual(PasswordVaultMergeResult.DecryptFailed, service.TryMergeRemoteCipher(new byte[64]));
            Assert.AreEqual(2, service.Vault.Entries.Count);

            var other = CreateService(settings);
            Assert.AreEqual(PasswordVaultMergeResult.Locked, other.TryMergeRemoteCipher(newer));
        }

        private PasswordVaultService CreateService(SettingsModel settings)
        {
            return new PasswordVaultService(new DirectoryRepository(_directory), new MemorySettings(settings), CommonMocksAndStubs.CryptoRandomService());
        }

        private static SettingsModel FastSettings()
        {
            return new SettingsModel
            {
                SelectedEncryptionAlgorithm = BouncyCastleXChaCha20.CryptoAlgorithmName,
                SelectedKdfAlgorithm = Pbkdf2.CryptoKdfName,
            };
        }

        private string VaultPath
        {
            get { return Path.Combine(_directory, PasswordVaultService.VaultFileName); }
        }

        private static SecureString Secret(string text)
        {
            return CryptoUtils.StringToSecureString(text);
        }

        private sealed class MemorySettings : ISettingsService
        {
            public MemorySettings(SettingsModel model)
            {
                Model = model;
            }

            public SettingsModel Model { get; }

            public SettingsModel LoadSettingsOrDefault()
            {
                return Model;
            }

            public bool TrySaveSettingsToLocalDevice(SettingsModel model)
            {
                return true;
            }

            public byte[] TryReadSettingsFile()
            {
                return null;
            }

            public bool TryReplaceSettingsFile(byte[] content)
            {
                return false;
            }

            public void ClearCache()
            {
            }
        }

        private sealed class DirectoryRepository : IRepositoryStorageService
        {
            private readonly string _directory;

            public DirectoryRepository(string directory)
            {
                _directory = directory;
            }

            public RepositoryStorageLoadResult LoadRepositoryOrDefault(out NoteRepositoryModel repositoryModel)
            {
                repositoryModel = new NoteRepositoryModel();
                return RepositoryStorageLoadResult.CreatedNewEmptyRepository;
            }

            public bool TrySaveRepository(NoteRepositoryModel repositoryModel)
            {
                return true;
            }

            public void ClearCache()
            {
            }

            public byte[] LoadRepositoryFile()
            {
                return null;
            }

            public bool TryReplaceRepositoryFile(byte[] content)
            {
                return false;
            }

            public bool TryLoadRepositoryFromFile(byte[] fileContent, out NoteRepositoryModel repository)
            {
                repository = null;
                return false;
            }

            public string GetLocation()
            {
                return _directory;
            }
        }
    }
}
