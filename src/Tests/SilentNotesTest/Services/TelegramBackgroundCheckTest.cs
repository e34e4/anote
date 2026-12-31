// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Services;

namespace SilentNotesTest.Services
{
    [TestClass]
    public class TelegramBackgroundCheckTest
    {
        [TestMethod]
        public void DefaultInterval_IsFifteenMinutes()
        {
            var settings = new SettingsModel();
            Assert.AreEqual(15, settings.TelegramBackgroundCheckIntervalMinutes);
        }

        [TestMethod]
        public void NormalizeIntervalMinutes_ClampsAndDisablesProperly()
        {
            Assert.AreEqual(0, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(-10));
            Assert.AreEqual(0, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(0));
            Assert.AreEqual(15, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(1));
            Assert.AreEqual(15, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(14));
            Assert.AreEqual(15, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(15));
            Assert.AreEqual(30, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(30));
            Assert.AreEqual(60, TelegramBackgroundCheckSchedule.NormalizeIntervalMinutes(60));
        }

        [TestMethod]
        public void ShouldNotifyIncomingMessage_RespectsMuteMentionAndOpenState()
        {
            // Open chat never notifies.
            Assert.IsFalse(TelegramServiceBase.ShouldNotifyIncomingMessage(isOpen: true, isMuted: false, isMention: false, isReplyToUs: false));
            Assert.IsFalse(TelegramServiceBase.ShouldNotifyIncomingMessage(isOpen: true, isMuted: true, isMention: true, isReplyToUs: true));

            // Unmuted closed chat notifies.
            Assert.IsTrue(TelegramServiceBase.ShouldNotifyIncomingMessage(isOpen: false, isMuted: false, isMention: false, isReplyToUs: false));

            // Muted closed chat stays quiet for regular messages, notifies for mentions or replies.
            Assert.IsFalse(TelegramServiceBase.ShouldNotifyIncomingMessage(isOpen: false, isMuted: true, isMention: false, isReplyToUs: false));
            Assert.IsTrue(TelegramServiceBase.ShouldNotifyIncomingMessage(isOpen: false, isMuted: true, isMention: true, isReplyToUs: false));
            Assert.IsTrue(TelegramServiceBase.ShouldNotifyIncomingMessage(isOpen: false, isMuted: true, isMention: false, isReplyToUs: true));
        }
    }
}
