// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Crypto;
using SilentNotes.Services;
using VanillaCloudStorageClient;

namespace AnoteTest.Services
{
    [TestClass]
    public class BiometricUnlockServiceTest
    {
        [TestMethod]
        public void Catalog_RoundTripsSlotsAndRejectsCorruptText()
        {
            var catalog = new BiometricSlotCatalog(BiometricSlotCatalog.ModePerUse, "anote.biometric.peruse.v1");
            catalog.Set(BiometricSecretSlots.Vault, new byte[] { 1, 2, 3 }, new byte[] { 9, 8, 7 });
            catalog.Set(BiometricSecretSlots.Safes, new byte[] { 4 }, new byte[] { 5, 6 });

            Assert.IsTrue(BiometricSlotCatalog.TryParse(catalog.Serialize(), out BiometricSlotCatalog parsed));
            Assert.AreEqual(BiometricSlotCatalog.ModePerUse, parsed.Mode);
            Assert.AreEqual("anote.biometric.peruse.v1", parsed.Alias);
            Assert.IsTrue(parsed.TryGet(BiometricSecretSlots.Vault, out BiometricSlotRecord vault));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, vault.Iv);
            CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, vault.Ciphertext);
            Assert.IsTrue(parsed.Has(BiometricSecretSlots.Safes));

            parsed.Remove(BiometricSecretSlots.Vault);
            Assert.IsFalse(parsed.Has(BiometricSecretSlots.Vault));
            Assert.IsFalse(BiometricSlotCatalog.TryParse("nope", out _));
            Assert.IsFalse(BiometricSlotCatalog.TryParse("v1\nperuse\nalias\nslot vault\n!!!\nYQ==\n", out _));
        }

        [TestMethod]
        public async Task EnableVault_StoresUtf8PasswordAndWipesTheBuffer()
        {
            var store = new FakeSecretStore();
            var service = new BiometricUnlockService(store, new Mock<IPasswordVaultService>().Object);
            SecureString password = CryptoUtils.StringToSecureString("correct-password");

            BiometricAuthStatus status = await service.EnableVaultAsync(password, Prompt());

            Assert.AreEqual(BiometricAuthStatus.Success, status);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("correct-password"), store.CopiedSecret);
            Assert.IsTrue(store.SeenSecret.All(b => b == 0));
            Assert.IsTrue(service.HasVaultSecret);
            password.Dispose();
        }

        [TestMethod]
        public async Task TryUnlockVault_UnlocksWithTheWrappedMasterPassword()
        {
            var store = new FakeSecretStore();
            string seen = null;
            var vault = new Mock<IPasswordVaultService>();
            vault.Setup(v => v.UnlockWithMaster(It.IsAny<SecureString>()))
                .Returns((SecureString secret) =>
                {
                    seen = secret.SecureStringToString();
                    return true;
                });
            var service = new BiometricUnlockService(store, vault.Object);
            store.Slots[BiometricSecretSlots.Vault] = Encoding.UTF8.GetBytes("correct-password");

            BiometricAuthStatus status = await service.TryUnlockVaultAsync(Prompt());

            Assert.AreEqual(BiometricAuthStatus.Success, status);
            Assert.AreEqual("correct-password", seen);
            Assert.IsTrue(store.ReturnedSecret.All(b => b == 0));
        }

        [TestMethod]
        public async Task TryUnlockVault_DropsTheWrapWhenTheMasterPasswordNoLongerMatches()
        {
            var store = new FakeSecretStore();
            var vault = new Mock<IPasswordVaultService>();
            vault.Setup(v => v.UnlockWithMaster(It.IsAny<SecureString>())).Returns(false);
            var service = new BiometricUnlockService(store, vault.Object);
            store.Slots[BiometricSecretSlots.Vault] = Encoding.UTF8.GetBytes("old-password");

            BiometricAuthStatus status = await service.TryUnlockVaultAsync(Prompt());

            Assert.AreEqual(BiometricAuthStatus.SecretRejected, status);
            Assert.IsFalse(store.Slots.ContainsKey(BiometricSecretSlots.Vault));
        }

        [TestMethod]
        public async Task TryUnlockVault_DropsTheWrapWhenTheKeyIsInvalidated()
        {
            var store = new FakeSecretStore { UnprotectStatus = BiometricAuthStatus.KeyInvalidated };
            var vault = new Mock<IPasswordVaultService>();
            var service = new BiometricUnlockService(store, vault.Object);
            store.Slots[BiometricSecretSlots.Vault] = Encoding.UTF8.GetBytes("correct-password");

            BiometricAuthStatus status = await service.TryUnlockVaultAsync(Prompt());

            Assert.AreEqual(BiometricAuthStatus.KeyInvalidated, status);
            vault.Verify(v => v.UnlockWithMaster(It.IsAny<SecureString>()), Times.Never);
            Assert.IsFalse(service.HasVaultSecret);
        }

        [TestMethod]
        public async Task TryUnlockVault_LeavesTheWrapWhenTheUserCancels()
        {
            var store = new FakeSecretStore { UnprotectStatus = BiometricAuthStatus.Cancelled };
            var vault = new Mock<IPasswordVaultService>();
            var service = new BiometricUnlockService(store, vault.Object);
            store.Slots[BiometricSecretSlots.Vault] = Encoding.UTF8.GetBytes("correct-password");

            BiometricAuthStatus status = await service.TryUnlockVaultAsync(Prompt());

            Assert.AreEqual(BiometricAuthStatus.Cancelled, status);
            vault.Verify(v => v.UnlockWithMaster(It.IsAny<SecureString>()), Times.Never);
            Assert.IsTrue(service.HasVaultSecret);
        }

        [TestMethod]
        public async Task TryReadSafePassword_ReturnsThePasswordAndDisableRemovesIt()
        {
            var store = new FakeSecretStore();
            var service = new BiometricUnlockService(store, new Mock<IPasswordVaultService>().Object);
            SecureString password = CryptoUtils.StringToSecureString("safe-password");
            await service.EnableSafeAsync(password, Prompt());

            BiometricSecretResult result = await service.TryReadSafePasswordAsync(Prompt());
            using (result)
            {
                Assert.AreEqual(BiometricAuthStatus.Success, result.Status);
                Assert.AreEqual("safe-password", result.Secret.SecureStringToString());
            }

            service.DisableSafe();
            Assert.IsFalse(service.HasSafeSecret);
            password.Dispose();
        }

        [TestMethod]
        public async Task UnsupportedStore_DoesNotEnroll()
        {
            var service = new BiometricUnlockService(new UnsupportedBiometricSecretStore(), new Mock<IPasswordVaultService>().Object);
            SecureString password = CryptoUtils.StringToSecureString("correct-password");

            Assert.IsFalse(service.CanEnroll);
            Assert.AreEqual(BiometricAuthStatus.Unavailable, await service.EnableVaultAsync(password, Prompt()));
            Assert.AreEqual(BiometricAuthStatus.Unavailable, await service.TryUnlockVaultAsync(Prompt()));
            password.Dispose();
        }

        private static BiometricPromptText Prompt()
        {
            return new BiometricPromptText { Title = "Unlock", Description = "Confirm", Cancel = "Use password" };
        }

        private sealed class FakeSecretStore : IBiometricSecretStore
        {
            public Dictionary<string, byte[]> Slots { get; } = new Dictionary<string, byte[]>();

            public byte[] CopiedSecret { get; private set; }

            public byte[] SeenSecret { get; private set; }

            public byte[] ReturnedSecret { get; private set; }

            public BiometricAuthStatus UnprotectStatus { get; set; } = BiometricAuthStatus.Success;

            public bool IsSupported
            {
                get { return true; }
            }

            public BiometricAvailability GetAvailability()
            {
                return BiometricAvailability.Available;
            }

            public bool HasSecret(string slotId)
            {
                return Slots.ContainsKey(slotId);
            }

            public Task<BiometricAuthStatus> ProtectAsync(string slotId, byte[] secret, BiometricPromptText prompt, CancellationToken cancellationToken = default)
            {
                SeenSecret = secret;
                CopiedSecret = (byte[])secret.Clone();
                Slots[slotId] = CopiedSecret;
                return Task.FromResult(BiometricAuthStatus.Success);
            }

            public Task<BiometricUnprotectResult> UnprotectAsync(string slotId, BiometricPromptText prompt, CancellationToken cancellationToken = default)
            {
                if (UnprotectStatus != BiometricAuthStatus.Success)
                    return Task.FromResult(BiometricUnprotectResult.FromStatus(UnprotectStatus));
                ReturnedSecret = (byte[])Slots[slotId].Clone();
                return Task.FromResult(new BiometricUnprotectResult(BiometricAuthStatus.Success, ReturnedSecret));
            }

            public void Remove(string slotId)
            {
                Slots.Remove(slotId);
            }
        }
    }
}
