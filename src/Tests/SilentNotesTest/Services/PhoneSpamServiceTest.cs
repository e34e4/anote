using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SilentNotes.Models;
using SilentNotes.Services;

namespace AnoteTest.Services
{
    [TestClass]
    public class PhoneSpamServiceTest
    {
        private static (PhoneSpamService service, SettingsModel settings, Mock<ISettingsService> settingsMock, string tempDir) CreateService()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "anote-spam-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            var settings = new SettingsModel
            {
                PhoneBlocklistEnabled = true,
                PhoneAutoBlockSpam = false,
                PhoneSkipContactsWhenBlocking = true,
            };
            var settingsMock = new Mock<ISettingsService>();
            settingsMock.Setup(s => s.LoadSettingsOrDefault()).Returns(settings);

            var service = new PhoneSpamService(settingsMock.Object, tempDir);
            return (service, settings, settingsMock, tempDir);
        }

        [TestMethod]
        public void BlockRules_AddDeduplicateToggleDeleteAndMatchWildcards()
        {
            var (service, _, _, tempDir) = CreateService();
            try
            {
                PhoneBlockRuleModel r1 = service.AddBlockRule("+7903*", "Telecom prefix");
                Assert.IsNotNull(r1);
                Assert.IsTrue(r1.IsEnabled);

                // Adding equivalent normalized mask ("+7 (903)*" -> "+7903*") updates existing rule instead of duplicating
                PhoneBlockRuleModel r1Updated = service.AddBlockRule("+7 (903)*", "Updated label");
                Assert.AreEqual(r1.Id, r1Updated.Id);
                Assert.AreEqual("Updated label", r1Updated.Label);
                Assert.AreEqual(1, service.GetBlockRules().Count);

                PhoneBlockRuleModel r2 = service.AddBlockRule("*1234", "Suffix");
                Assert.AreEqual(2, service.GetBlockRules().Count);

                Assert.IsNotNull(service.FindMatchingBlockRule("+7 (903) 555-00-01"));
                Assert.IsNotNull(service.FindMatchingBlockRule("+1-555-999-1234"));
                Assert.IsNull(service.FindMatchingBlockRule("+79165550000"));

                // Disabling stops matching
                service.SetBlockRuleEnabled(r1.Id, false);
                Assert.IsNull(service.FindMatchingBlockRule("+79035550001"));

                // Deleting removes rule and persists across new service instance
                service.DeleteBlockRule(r1.Id);
                Assert.AreEqual(1, service.GetBlockRules().Count);

                var reloaded = new PhoneSpamService(new Mock<ISettingsService>().Object, tempDir);
                Assert.AreEqual(1, reloaded.GetBlockRules().Count);
                Assert.AreEqual(r2.Id, reloaded.GetBlockRules()[0].Id);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void ImportSpamData_ParsesCsvTxtAndXmlAndTranslatesCategories()
        {
            var (service, _, _, tempDir) = CreateService();
            try
            {
                string csv = string.Join("\n", new[]
                {
                    "# comment line",
                    "// another comment",
                    "123;too_short",
                    "+74950211749;marketing_telecom;Cold Sales",
                    "89031234567,fraud_call,Scammer",
                    "+79161112233|collector|Debt Agency",
                });

                int importedCsv = service.ImportSpamData(csv, "test-csv");
                Assert.AreEqual(3, importedCsv);

                PhoneSpamEntryModel telecom = service.LookupLocal("+7 (495) 021-17-49");
                Assert.IsNotNull(telecom);
                Assert.IsTrue(telecom.IsSpam);
                Assert.AreEqual("Телемаркетинг", telecom.Category);
                Assert.AreEqual("Cold Sales", telecom.Title);

                PhoneSpamEntryModel fraud = service.LookupLocal("+79031234567");
                Assert.IsNotNull(fraud);
                Assert.AreEqual("Мошенничество", fraud.Category);

                PhoneSpamEntryModel collector = service.LookupLocal("89161112233");
                Assert.IsNotNull(collector);
                Assert.AreEqual("Коллекторы", collector.Category);

                // XML import
                string xml = "<numbers><entry phone=\"+74995551234\" /><entry number=\"+78123334455\" /></numbers>";
                int importedXml = service.ImportSpamData(xml, "test-xml");
                Assert.AreEqual(2, importedXml);
                Assert.IsNotNull(service.LookupLocal("+74995551234"));
                Assert.IsNotNull(service.LookupLocal("+78123334455"));

                Assert.AreEqual(5, service.GetDatabaseStatus().LocalRecordCount);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void SearchUpsertRemoveAndClearLocalSpamEntries()
        {
            var (service, _, _, tempDir) = CreateService();
            try
            {
                service.UpsertSpamEntry(new PhoneSpamEntryModel
                {
                    Number = "+7 (999) 111-22-33",
                    Rating = PhoneSpamRating.Negative,
                    NegativeCount = 5,
                    Category = "Мошенничество",
                    Title = "Fake Bank",
                    Source = "unit-test",
                });
                service.UpsertSpamEntry(new PhoneSpamEntryModel
                {
                    Number = "+79994445566",
                    Rating = PhoneSpamRating.Positive,
                    PositiveCount = 3,
                    Category = "Доставка",
                    Title = "Courier",
                    Source = "unit-test",
                });

                Assert.AreEqual(1, service.SearchLocalSpamEntries("Fake Bank").Count);
                Assert.AreEqual(1, service.SearchLocalSpamEntries("7999111*").Count);
                Assert.AreEqual(1, service.SearchLocalSpamEntries("Доставка").Count);
                Assert.AreEqual(2, service.SearchLocalSpamEntries().Count);

                service.RemoveSpamEntry("89991112233");
                Assert.IsNull(service.LookupLocal("+79991112233"));
                Assert.AreEqual(1, service.GetDatabaseStatus().LocalRecordCount);

                service.ClearSpamDatabase();
                Assert.AreEqual(0, service.GetDatabaseStatus().LocalRecordCount);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void EvaluateIncomingCall_RespectsContactsBlocklistAndAutoBlockSpam()
        {
            var (service, settings, _, tempDir) = CreateService();
            try
            {
                PhoneBlockRuleModel rule = service.AddBlockRule("+7903*", "Promo");
                service.UpsertSpamEntry(new PhoneSpamEntryModel
                {
                    Number = "+79169998877",
                    Rating = PhoneSpamRating.Negative,
                    NegativeCount = 10,
                    Category = "Спам",
                });

                // Known contact skipped when SkipContactsWhenBlocking = true
                IncomingCallDecision knownSkipped = service.EvaluateIncomingCall("+79031234567", isKnownContact: true);
                Assert.IsFalse(knownSkipped.ShouldBlock);

                // Unknown caller matching blocklist is blocked and increments BlockedCount
                IncomingCallDecision blockedByMask = service.EvaluateIncomingCall("+79031234567", isKnownContact: false);
                Assert.IsTrue(blockedByMask.ShouldBlock);
                Assert.AreEqual(rule.Id, blockedByMask.MatchedRule.Id);
                Assert.AreEqual(1, blockedByMask.MatchedRule.BlockedCount);
                StringAssert.Contains(blockedByMask.BlockReason, "Promo");

                // Spam DB hit does NOT block when AutoBlockSpam = false, but attaches SpamEntry
                IncomingCallDecision spamNoAutoBlock = service.EvaluateIncomingCall("+79169998877", isKnownContact: false);
                Assert.IsFalse(spamNoAutoBlock.ShouldBlock);
                Assert.IsNotNull(spamNoAutoBlock.SpamEntry);

                // Enabling AutoBlockSpam causes spam DB hit to block
                service.AutoBlockSpam = true;
                Assert.IsTrue(settings.PhoneAutoBlockSpam);
                IncomingCallDecision spamAutoBlocked = service.EvaluateIncomingCall("+79169998877", isKnownContact: false);
                Assert.IsTrue(spamAutoBlocked.ShouldBlock);
                StringAssert.Contains(spamAutoBlocked.BlockReason, "Spam DB");

                // Disabling SkipContactsWhenBlocking blocks known contacts matching a rule
                service.SkipContactsWhenBlocking = false;
                IncomingCallDecision knownBlocked = service.EvaluateIncomingCall("+79031234567", isKnownContact: true);
                Assert.IsTrue(knownBlocked.ShouldBlock);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void NormalizeSourceAndMergeLookupCandidates_DeduplicateRepeatedSources()
        {
            Assert.AreEqual(
                "callerid.mbagc.ru, whocalls.ru, voprosoff.net",
                PhoneSpamEntryModel.NormalizeSource(
                    "callerid.mbagc.ru, whocalls.ru, voprosoff.net, callerid.mbagc.ru, voprosoff.net, whocalls.ru"));

            var existing = new PhoneSpamEntryModel
            {
                Number = "79112544515",
                Rating = PhoneSpamRating.Negative,
                PositiveCount = 4,
                NegativeCount = 1,
                Category = "Мошенники",
                Source = "callerid.mbagc.ru, whocalls.ru, voprosoff.net, callerid.mbagc.ru",
            };
            StringAssert.Contains(existing.SummaryText, "[callerid.mbagc.ru, whocalls.ru, voprosoff.net]");
            Assert.IsFalse(existing.IsSpam);

            // Repeated merges feeding merged back as local must never duplicate sources
            var online = new[]
            {
                new PhoneSpamEntryModel
                {
                    Number = "79112544515",
                    Rating = PhoneSpamRating.Positive,
                    PositiveCount = 4,
                    NegativeCount = 1,
                    Operator = "МТС",
                    Region = "СПб и Лен.обл., Россия",
                    Source = "callerid.mbagc.ru",
                },
                new PhoneSpamEntryModel
                {
                    Number = "79112544515",
                    Rating = PhoneSpamRating.Negative,
                    NegativeCount = 1,
                    Category = "Мошенники",
                    Source = "whocalls.ru",
                },
                new PhoneSpamEntryModel
                {
                    Number = "79112544515",
                    Rating = PhoneSpamRating.Neutral,
                    Source = "voprosoff.net",
                },
            };

            PhoneSpamEntryModel merged1 = PhoneSpamService.MergeLookupCandidates("79112544515", existing, online);
            PhoneSpamEntryModel merged2 = PhoneSpamService.MergeLookupCandidates("79112544515", merged1, online);
            PhoneSpamEntryModel merged3 = PhoneSpamService.MergeLookupCandidates("79112544515", merged2, online);

            Assert.AreEqual("callerid.mbagc.ru, whocalls.ru, voprosoff.net", merged1.Source);
            Assert.AreEqual("callerid.mbagc.ru, whocalls.ru, voprosoff.net", merged2.Source);
            Assert.AreEqual("callerid.mbagc.ru, whocalls.ru, voprosoff.net", merged3.Source);
            Assert.AreEqual(PhoneSpamRating.Positive, merged3.Rating);
            Assert.IsFalse(merged3.IsSpam);
            Assert.AreNotEqual("Мошенники", merged3.Category);
        }

        [TestMethod]
        public void PersistedEntries_DeduplicateSourcesOnLoadAndUpsert()
        {
            var (service, _, _, tempDir) = CreateService();
            try
            {
                service.UpsertSpamEntry(new PhoneSpamEntryModel
                {
                    Number = "79112544515",
                    Rating = PhoneSpamRating.Positive,
                    PositiveCount = 4,
                    NegativeCount = 1,
                    Source = "callerid.mbagc.ru, whocalls.ru, callerid.mbagc.ru, voprosoff.net, whocalls.ru",
                });

                var reloaded = new PhoneSpamService(new Mock<ISettingsService>().Object, tempDir);
                PhoneSpamEntryModel loaded = reloaded.LookupLocal("79112544515");
                Assert.IsNotNull(loaded);
                Assert.AreEqual("callerid.mbagc.ru, whocalls.ru, voprosoff.net", loaded.Source);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void MergeLookupCandidates_FreshOnlineNeutralOverridesStaleLocalNegative()
        {
            var staleLocal = new PhoneSpamEntryModel
            {
                Number = "79001112233",
                Rating = PhoneSpamRating.Negative,
                Category = "Мошенники",
                Source = "whocalls.ru",
            };
            var freshOnline = new[]
            {
                new PhoneSpamEntryModel
                {
                    Number = "79001112233",
                    Rating = PhoneSpamRating.Neutral,
                    Operator = "МегаФон",
                    Source = "callerid.mbagc.ru",
                },
            };

            PhoneSpamEntryModel merged = PhoneSpamService.MergeLookupCandidates("79001112233", staleLocal, freshOnline);
            Assert.AreEqual(PhoneSpamRating.Neutral, merged.Rating);
            Assert.IsFalse(merged.IsSpam);
            Assert.AreEqual("callerid.mbagc.ru, whocalls.ru", merged.Source);
        }

        [TestMethod]
        public void ParsersAndCategoryChecks_AvoidFalsePositiveScamLabels()
        {
            // voprosoff: 0x labels must not trigger Negative/scam
            Assert.IsNull(PhoneSpamService.ParseVoprosoffHtml("0x мошенники/обман 0x отрицательный 0x положительный", "79112544515"));

            PhoneSpamEntryModel voprosoffPos = PhoneSpamService.ParseVoprosoffHtml("1x отрицательный 4x положительный", "79112544515");
            Assert.IsNotNull(voprosoffPos);
            Assert.AreEqual(PhoneSpamRating.Positive, voprosoffPos.Rating);
            Assert.IsFalse(voprosoffPos.IsSpam);

            PhoneSpamEntryModel voprosoffTie = PhoneSpamService.ParseVoprosoffHtml("1x отрицательный 1x положительный", "79112544515");
            Assert.IsNotNull(voprosoffTie);
            Assert.AreEqual(PhoneSpamRating.Neutral, voprosoffTie.Rating);
            Assert.IsFalse(voprosoffTie.IsSpam);

            PhoneSpamEntryModel voprosoffNeg = PhoneSpamService.ParseVoprosoffHtml("3x мошенники/обман 3x отрицательный 0x положительный", "79112544515");
            Assert.IsNotNull(voprosoffNeg);
            Assert.AreEqual(PhoneSpamRating.Negative, voprosoffNeg.Rating);
            Assert.IsTrue(voprosoffNeg.IsSpam);
            Assert.AreEqual("мошенники/обман", voprosoffNeg.Category);

            // zvonili.com: navigation/dropdown text must not flag clean numbers
            Assert.IsNull(PhoneSpamService.ParseZvoniliComHtml(
                "<select><option>Мошенники</option><option>Реклама</option></select>",
                "79112544515"));

            PhoneSpamEntryModel zvoniliVerdict = PhoneSpamService.ParseZvoniliComHtml(
                "<span class=\"call-verdict\">Мошенники</span>",
                "79112544515");
            Assert.IsNotNull(zvoniliVerdict);
            Assert.AreEqual(PhoneSpamRating.Negative, zvoniliVerdict.Rating);
            Assert.AreEqual("Мошенники", zvoniliVerdict.Category);

            // Category checks
            Assert.IsFalse(PhoneSpamService.IsSpamCategoryText("Полезный звонок"));
            Assert.IsFalse(PhoneSpamService.IsSpamCategoryText("Финансовые услуги"));
            Assert.IsTrue(PhoneSpamService.IsSpamCategoryText("Мошенничество"));
            Assert.IsTrue(PhoneSpamService.IsSpamCategoryText("Сбор задолженностей"));
            Assert.IsTrue(PhoneSpamService.IsSpamCategoryText("Спам"));

            Assert.AreEqual(string.Empty, PhoneSpamService.MapMbagcCategoryId(0));
            Assert.AreEqual(string.Empty, PhoneSpamService.MapMbagcCategoryId(999));
            Assert.AreEqual("Мошенничество", PhoneSpamService.MapMbagcCategoryId(10));
        }
    }
}
