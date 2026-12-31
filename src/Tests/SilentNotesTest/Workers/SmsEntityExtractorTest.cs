// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Workers;

namespace AnoteTest.Workers
{
    [TestClass]
    public class SmsEntityExtractorTest
    {
        [TestMethod]
        public void ExtractsPhoneNumberVariations()
        {
            string[] samples =
            {
                "Call 7 911 005 27 82 please",
                "Call +79110052782 please",
                "Call 79110052782 please",
                "Call +7 911 005 27 82.",
                "Call +7 (911) 005-27-82!",
                "Call 8 (911) 005-27-82,",
                "Call 8-911-005-27-82",
                "Call 8 800 555 35 35",
                "Call +1 (415) 555-0132",
                "Call +44 20 7946 0958",
                "Call (911) 005-27-82",
                "Call 911-005-27-82",
                "tel:+79110052782",
            };

            foreach (string sample in samples)
            {
                var entities = SmsEntityExtractor.Extract(sample);
                Assert.AreEqual(1, entities.Count, $"Expected 1 entity in '{sample}', got {entities.Count}");
                Assert.AreEqual(SmsEntityKind.Phone, entities[0].Kind, $"Expected phone in '{sample}'");
            }
        }

        [TestMethod]
        public void PreservesExactPhoneTextAndOffsets()
        {
            const string body = "Номер курьера: 7 911 005 27 82, звоните.";
            var entities = SmsEntityExtractor.Extract(body);

            Assert.AreEqual(1, entities.Count);
            Assert.AreEqual(SmsEntityKind.Phone, entities[0].Kind);
            Assert.AreEqual("7 911 005 27 82", entities[0].Value);
            Assert.AreEqual("7 911 005 27 82", body.Substring(entities[0].Start, entities[0].Length));
        }

        [TestMethod]
        public void ExtractsUrlsAndTrimsTrailingPunctuation()
        {
            const string body = "See https://example.com/path?a=1&b=2, or www.test.ru/page.";
            var entities = SmsEntityExtractor.Extract(body);

            Assert.AreEqual(2, entities.Count);
            Assert.AreEqual(SmsEntityKind.Url, entities[0].Kind);
            Assert.AreEqual("https://example.com/path?a=1&b=2", entities[0].Value);
            Assert.AreEqual(SmsEntityKind.Url, entities[1].Kind);
            Assert.AreEqual("www.test.ru/page", entities[1].Value);
        }

        [TestMethod]
        public void ExtractsBothUrlAndPhoneInOrderWithoutOverlap()
        {
            const string body = "Order 482913 ready at https://shop.example.com/123456789012. Support: +7 911 005 27 82";
            var entities = SmsEntityExtractor.Extract(body);

            Assert.AreEqual(2, entities.Count);
            Assert.AreEqual(SmsEntityKind.Url, entities[0].Kind);
            Assert.AreEqual("https://shop.example.com/123456789012", entities[0].Value);
            Assert.AreEqual(SmsEntityKind.Phone, entities[1].Kind);
            Assert.AreEqual("+7 911 005 27 82", entities[1].Value);
        }

        [TestMethod]
        public void ExtractsUniqueEntitiesByCanonicalPhone()
        {
            const string body = "Call +7 911 005 27 82 or +79110052782 or https://example.com and HTTPS://example.com";
            var unique = SmsEntityExtractor.ExtractUnique(body);

            Assert.AreEqual(2, unique.Count);
            Assert.AreEqual(SmsEntityKind.Phone, unique[0].Kind);
            Assert.AreEqual(SmsEntityKind.Url, unique[1].Kind);
        }

        [TestMethod]
        public void ExtractsBareDomainLinksAndIgnoresEmails()
        {
            const string body = "Visit sberbank.ru/sms or email test@example.com";
            var entities = SmsEntityExtractor.Extract(body);

            Assert.AreEqual(1, entities.Count);
            Assert.AreEqual(SmsEntityKind.Url, entities[0].Kind);
            Assert.AreEqual("sberbank.ru/sms", entities[0].Value);
        }

        [TestMethod]
        public void IgnoresOtpCodesDatesIpsAndCardNumbers()
        {
            Assert.AreEqual(0, SmsEntityExtractor.Extract("Your code is 123456").Count);
            Assert.AreEqual(0, SmsEntityExtractor.Extract("OTP: 1234 5678").Count);
            Assert.AreEqual(0, SmsEntityExtractor.Extract("Date: 2026-12-31").Count);
            Assert.AreEqual(0, SmsEntityExtractor.Extract("Server 192.168.100.101 is up").Count);
            Assert.AreEqual(0, SmsEntityExtractor.Extract("Card 1234 5678 9012 3456").Count);
            Assert.AreEqual(0, SmsEntityExtractor.Extract(null).Count);
            Assert.AreEqual(0, SmsEntityExtractor.Extract("   ").Count);
        }

        [TestMethod]
        public void NonBreakingSpacePhoneNumberIsDetected()
        {
            string body = "Call 7\u00A0911\u00A0005\u00A027\u00A082";
            var entities = SmsEntityExtractor.Extract(body);

            Assert.AreEqual(1, entities.Count);
            Assert.AreEqual(SmsEntityKind.Phone, entities[0].Kind);
            Assert.AreEqual("7\u00A0911\u00A0005\u00A027\u00A082", entities[0].Value);
        }

        [TestMethod]
        public void KeepsBalancedParensInUrls()
        {
            const string body = "Info: https://en.wikipedia.org/wiki/SMS_(text).";
            var entities = SmsEntityExtractor.Extract(body);

            Assert.AreEqual(1, entities.Count);
            Assert.AreEqual("https://en.wikipedia.org/wiki/SMS_(text)", entities[0].Value);
        }
    }
}
