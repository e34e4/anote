using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.ViewModels;

namespace AnoteTest.ViewModels
{
    [TestClass]
    public class SmsViewModelTest
    {
        private static SmsViewModel CreateViewModel(
            NoteRepositoryModel repository = null,
            IDevicePhoneService phoneService = null)
        {
            var smsMock = new Mock<IDeviceSmsService>();
            var langMock = new Mock<ILanguageService>();
            langMock.Setup(l => l[It.IsAny<string>()]).Returns((string key) => key);
            var feedbackMock = new Mock<IFeedbackService>();
            return new SmsViewModel(smsMock.Object, langMock.Object, feedbackMock.Object, repository, phoneService);
        }

        [TestMethod]
        public async Task SearchRecipientsAsync_MergesContactsAndCallLog_DedupedWithContactsFirst()
        {
            var repo = new NoteRepositoryModel();
            repo.Contacts.Add(new ContactModel { Name = "Zoe", Phones = new List<string> { "+7 900 111-22-33" } });
            repo.Contacts.Add(new ContactModel { Name = "Alice", Phones = new List<string> { "+7 900 444-55-66" } });

            var phoneMock = new Mock<IDevicePhoneService>();
            phoneMock.Setup(p => p.IsSupported).Returns(true);
            phoneMock.Setup(p => p.HasPermissions).Returns(true);
            phoneMock.Setup(p => p.GetCallLogAsync()).ReturnsAsync(new List<CallLogEntryModel>
            {
                // Duplicate of Zoe's number in different format — contact entry should win.
                new CallLogEntryModel { Number = "89001112233", DisplayName = "Zoe CallLog" },
                // Unique call log entries.
                new CallLogEntryModel { Number = "+7 900 777-88-99", DisplayName = "Bob" },
                new CallLogEntryModel { Number = "+7 900 777-88-99", DisplayName = "Bob Older" },
                new CallLogEntryModel { Number = "+7 900 000-00-01", DisplayName = null },
            });

            var vm = CreateViewModel(repo, phoneMock.Object);
            IReadOnlyList<SmsRecipientSuggestion> results = await vm.SearchRecipientsAsync(null);

            Assert.AreEqual(4, results.Count);
            Assert.AreEqual("Alice", results[0].DisplayName);
            Assert.AreEqual(SmsRecipientSource.Contact, results[0].Source);
            Assert.AreEqual("Zoe", results[1].DisplayName);
            Assert.AreEqual(SmsRecipientSource.Contact, results[1].Source);
            Assert.AreEqual("Bob", results[2].DisplayName);
            Assert.AreEqual(SmsRecipientSource.CallLog, results[2].Source);
            Assert.IsNull(results[3].DisplayName);
            Assert.AreEqual("+7 900 000-00-01", results[3].PhoneNumber);
            Assert.AreEqual(SmsRecipientSource.CallLog, results[3].Source);

            SmsRecipientSuggestion meta = vm.GetRecipientSuggestion("+7 900 111-22-33");
            Assert.IsNotNull(meta);
            Assert.AreEqual("Zoe", meta.DisplayName);
            Assert.AreEqual(SmsRecipientSource.Contact, meta.Source);
        }

        [TestMethod]
        public async Task SearchRecipientsAsync_MatchesByNameAndDigits()
        {
            var repo = new NoteRepositoryModel();
            repo.Contacts.Add(new ContactModel { Name = "Alice Smith", Phones = new List<string> { "+1 (555) 123-4567" } });
            repo.Contacts.Add(new ContactModel { Name = "Charlie", Phones = new List<string> { "+1 (555) 987-6543" } });

            var vm = CreateViewModel(repo);

            IReadOnlyList<SmsRecipientSuggestion> byName = await vm.SearchRecipientsAsync("alice");
            Assert.AreEqual(1, byName.Count);
            Assert.AreEqual("Alice Smith", byName[0].DisplayName);

            IReadOnlyList<SmsRecipientSuggestion> byDigits = await vm.SearchRecipientsAsync("98765");
            Assert.AreEqual(1, byDigits.Count);
            Assert.AreEqual("Charlie", byDigits[0].DisplayName);
        }

        [TestMethod]
        public async Task SearchRecipientsAsync_SkipsCallLogWhenNoPermissionOrThrows()
        {
            var repo = new NoteRepositoryModel();
            repo.Contacts.Add(new ContactModel { Name = "Alice", Phones = new List<string> { "111222" } });

            var noPermMock = new Mock<IDevicePhoneService>();
            noPermMock.Setup(p => p.IsSupported).Returns(true);
            noPermMock.Setup(p => p.HasPermissions).Returns(false);

            var vmNoPerm = CreateViewModel(repo, noPermMock.Object);
            IReadOnlyList<SmsRecipientSuggestion> noPermResults = await vmNoPerm.SearchRecipientsAsync(string.Empty);
            Assert.AreEqual(1, noPermResults.Count);
            noPermMock.Verify(p => p.GetCallLogAsync(), Times.Never);

            var throwingMock = new Mock<IDevicePhoneService>();
            throwingMock.Setup(p => p.IsSupported).Returns(true);
            throwingMock.Setup(p => p.HasPermissions).Returns(true);
            throwingMock.Setup(p => p.GetCallLogAsync()).ThrowsAsync(new InvalidOperationException("denied"));

            var vmThrow = CreateViewModel(repo, throwingMock.Object);
            IReadOnlyList<SmsRecipientSuggestion> throwResults = await vmThrow.SearchRecipientsAsync(string.Empty);
            Assert.AreEqual(1, throwResults.Count);
        }

        [TestMethod]
        public async Task ComposeNew_RefreshesCachedSuggestions()
        {
            var repo = new NoteRepositoryModel();
            repo.Contacts.Add(new ContactModel { Name = "Alice", Phones = new List<string> { "111" } });

            var vm = CreateViewModel(repo);
            IReadOnlyList<SmsRecipientSuggestion> before = await vm.SearchRecipientsAsync(null);
            Assert.AreEqual(1, before.Count);

            repo.Contacts.Add(new ContactModel { Name = "Bob", Phones = new List<string> { "222" } });
            vm.ComposeNew(null);

            IReadOnlyList<SmsRecipientSuggestion> after = await vm.SearchRecipientsAsync(null);
            Assert.AreEqual(2, after.Count);
        }

        [TestMethod]
        public void OpenAddress_SetterNotifiesCanSend()
        {
            var vm = CreateViewModel();
            var changed = new List<string>();
            vm.PropertyChanged += (s, e) => changed.Add(e.PropertyName);

            vm.OpenAddress = "+1234567890";

            CollectionAssert.Contains(changed, nameof(SmsViewModel.OpenAddress));
            CollectionAssert.Contains(changed, nameof(SmsViewModel.CanSend));
        }
    }
}
