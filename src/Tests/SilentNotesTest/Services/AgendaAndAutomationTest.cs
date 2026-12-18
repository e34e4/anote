using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace AnoteTest.Services
{
    [TestClass]
    public class AgendaAndAutomationTest
    {
        private static readonly DateTime Today = new DateTime(2026, 12, 18);

        [TestMethod]
        public void Compose_MergesEventsNotesAndFollowUpsAndSkipsTheRest()
        {
            var repository = new NoteRepositoryModel();
            repository.Notes.Add(Note("<h1>Pay rent</h1>", Today.AddDays(-1), NoteMetadata.StatusTodo));
            repository.Notes.Add(Note("<h1>Buy milk</h1>", Today, NoteMetadata.StatusDoing));
            repository.Notes.Add(Note("<h1>Done</h1>", Today, NoteMetadata.StatusDone));
            repository.Notes.Add(Note("<h1>Later</h1>", Today.AddDays(2), NoteMetadata.StatusTodo));
            NoteModel recycled = Note("<h1>Trash</h1>", Today.AddDays(-3), NoteMetadata.StatusTodo);
            recycled.InRecyclingBin = true;
            repository.Notes.Add(recycled);
            NoteModel secret = Note("<h1>Secret</h1>", Today, NoteMetadata.StatusTodo);
            secret.SafeId = Guid.NewGuid();
            repository.Notes.Add(secret);

            repository.Contacts.Add(new ContactModel
            {
                Name = "Ada",
                NextFollowUpUtc = Today.AddDays(-1).AddHours(12),
            });
            repository.Contacts.Add(new ContactModel
            {
                Name = "Bea",
                NextFollowUpUtc = Today.AddDays(3),
            });

            var events = new[]
            {
                Event("Standup", Today.AddHours(10), Today.AddHours(11)),
                Event("Tomorrow", Today.AddDays(1).AddHours(9), Today.AddDays(1).AddHours(10)),
            };

            IReadOnlyList<AgendaItem> items = AgendaComposer.Compose(Today, events, repository, includeOpenSafeNotes: false, _ => true);

            CollectionAssert.AreEqual(
                new[] { "Pay rent", "Ada", "Buy milk", "Standup" },
                items.Select(item => item.Title).ToArray());
            Assert.IsTrue(items[0].IsOverdue);
            Assert.AreEqual(AgendaItemKind.FollowUp, items[1].Kind);
            Assert.AreEqual(AgendaItemKind.Calendar, items[3].Kind);
            StringAssert.Contains(AgendaComposer.FormatWidgetText(items), "Standup");
            StringAssert.Contains(AgendaComposer.FormatNotificationSummary(items), "1 event");
            StringAssert.Contains(AgendaComposer.FormatNotificationSummary(items), "2 notes due");
            StringAssert.Contains(AgendaComposer.FormatNotificationSummary(items), "1 follow-up");
        }

        [TestMethod]
        public void Compose_IncludesAnOpenSafeNote()
        {
            Guid safeId = Guid.NewGuid();
            var repository = new NoteRepositoryModel();
            NoteModel secret = Note("<h1>Secret</h1>", Today, NoteMetadata.StatusTodo);
            secret.SafeId = safeId;
            repository.Notes.Add(secret);

            IReadOnlyList<AgendaItem> hidden = AgendaComposer.Compose(Today, null, repository, false, id => id == safeId);
            IReadOnlyList<AgendaItem> shown = AgendaComposer.Compose(Today, null, repository, true, id => id == safeId);

            Assert.AreEqual(0, hidden.Count);
            Assert.AreEqual("Secret", shown[0].Title);
        }

        [TestMethod]
        public void Tick_SelectsStartingEventsAndDueFollowUps()
        {
            DateTime now = Today.AddHours(9);
            var items = new List<AgendaItem>
            {
                new AgendaItem
                {
                    Kind = AgendaItemKind.Calendar,
                    Title = "Soon",
                    EventId = 7,
                    StartUtc = now.AddMinutes(10),
                },
                new AgendaItem
                {
                    Kind = AgendaItemKind.Calendar,
                    Title = "Later",
                    EventId = 8,
                    StartUtc = now.AddHours(3),
                },
                new AgendaItem
                {
                    Kind = AgendaItemKind.Calendar,
                    Title = "All day",
                    AllDay = true,
                    EventId = 9,
                    StartUtc = now,
                },
                new AgendaItem
                {
                    Kind = AgendaItemKind.FollowUp,
                    Title = "Ada",
                    ContactId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                },
            };

            IReadOnlyList<AgendaAutomationSignal> signals = AgendaAutomationTick.Collect(items, now);

            Assert.AreEqual(2, signals.Count);
            Assert.AreEqual(AutomationTriggerTypes.CalendarEventStarting, signals[0].TriggerType);
            Assert.AreEqual("Soon", signals[0].Context.EventTitle);
            Assert.AreEqual(AutomationTriggerTypes.ContactFollowUpDue, signals[1].TriggerType);
            StringAssert.Contains(signals[1].DedupeKey, "20261218");
        }

        [TestMethod]
        public void Runner_FiresEachSignalOnce()
        {
            var settings = new MemorySettings();
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Enabled = true,
                TriggerType = AutomationTriggerTypes.CalendarEventStarting,
                ActionType = AutomationActionTypes.OpenTab,
            });
            DateTime now = Today.AddHours(9);
            var items = new List<AgendaItem>
            {
                new AgendaItem
                {
                    Kind = AgendaItemKind.Calendar,
                    Title = "Soon",
                    EventId = 7,
                    StartUtc = now.AddMinutes(10),
                },
            };
            var engine = new RecordingEngine();

            AgendaAutomationRunner.Dispatch(settings, engine, items, now);
            AgendaAutomationRunner.Dispatch(settings, engine, items, now);

            Assert.AreEqual(1, engine.Triggers.Count);
            Assert.AreEqual(AutomationTriggerTypes.CalendarEventStarting, engine.Triggers[0]);
            Assert.AreEqual(1, settings.Model.AutomationFireKeys.Count);
        }

        [TestMethod]
        public void Evaluate_SubstringStillCreatesANoteAndSkipsAMiss()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Name = "Codes",
                Enabled = true,
                TriggerType = AutomationTriggerTypes.SmsReceived,
                MatchKeyword = "CODE",
                ActionType = AutomationActionTypes.CreateNote,
                ActionParam = "Codes",
            });
            var engine = new AutomationRulesEngine(settings, repo);

            engine.Evaluate(AutomationTriggerTypes.SmsReceived, Sms("hello"));
            Assert.AreEqual(0, repo.Repository.Notes.Count);
            Assert.AreEqual(0, settings.Model.AutomationRunLog.Count);

            engine.Evaluate(AutomationTriggerTypes.SmsReceived, Sms("your code 1234"));
            Assert.AreEqual(1, repo.Repository.Notes.Count);
            Assert.AreEqual(1, repo.SaveCount);
            Assert.AreEqual(1, settings.Model.AutomationRunLog.Count);
            Assert.IsTrue(settings.Model.AutomationRunLog[0].Succeeded);
        }

        [TestMethod]
        public async Task EvaluateAsync_WaitsAndStillSkipsAMiss()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Enabled = true,
                TriggerType = AutomationTriggerTypes.SmsReceived,
                MatchKeyword = "CODE",
                ActionType = AutomationActionTypes.CreateNote,
            });
            var engine = new AutomationRulesEngine(settings, repo);

            await engine.EvaluateAsync(AutomationTriggerTypes.SmsReceived, Sms("hello"));
            Assert.AreEqual(0, repo.Repository.Notes.Count);

            await engine.EvaluateAsync(AutomationTriggerTypes.SmsReceived, Sms("CODE 9"));
            Assert.AreEqual(1, repo.Repository.Notes.Count);
            Assert.IsTrue(settings.Model.AutomationRunLog[0].Succeeded);
        }

        [TestMethod]
        public async Task DispatchAsync_FiresEachSignalOnce()
        {
            var settings = new MemorySettings();
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Enabled = true,
                TriggerType = AutomationTriggerTypes.ContactFollowUpDue,
                ActionType = AutomationActionTypes.CreateNote,
            });
            var items = new List<AgendaItem>
            {
                new AgendaItem
                {
                    Kind = AgendaItemKind.FollowUp,
                    Title = "Ada",
                    ContactId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                },
            };
            var engine = new RecordingEngine();

            await AgendaAutomationRunner.DispatchAsync(settings, engine, items, Today.AddHours(9));
            await AgendaAutomationRunner.DispatchAsync(settings, engine, items, Today.AddHours(9));

            Assert.AreEqual(1, engine.Triggers.Count);
            Assert.AreEqual(AutomationTriggerTypes.ContactFollowUpDue, engine.Triggers[0]);
        }

        [TestMethod]
        public async Task Test_RegexSenderAndDryRunDoNotChangeNotes()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            var rule = new AutomationRuleModel
            {
                Name = "Digits",
                Enabled = true,
                TriggerType = AutomationTriggerTypes.SmsReceived,
                MatchUseRegex = true,
                MatchKeyword = @"\b\d{4}\b",
                MatchSender = "+1555",
                ActionType = AutomationActionTypes.CreateNote,
            };
            var engine = new AutomationRulesEngine(settings, repo);

            AutomationRuleTestResult wrongSender = await engine.TestAsync(rule, Sms("code 1234", "+1999"), dryRun: true);
            Assert.IsFalse(wrongSender.Matched);

            AutomationRuleTestResult dry = await engine.TestAsync(rule, Sms("code 1234", "+15551212"), dryRun: true);
            Assert.IsTrue(dry.Matched);
            Assert.IsTrue(dry.Succeeded);
            StringAssert.Contains(dry.Detail, "Would create");
            Assert.AreEqual(0, repo.SaveCount);

            rule.MatchKeyword = "(";
            AutomationRuleTestResult broken = await engine.TestAsync(rule, Sms("1234", "+1555"), dryRun: true);
            Assert.IsFalse(broken.Matched);
            StringAssert.Contains(broken.Detail, "Invalid");
        }

        [TestMethod]
        public async Task Test_SaveUrlDryRunNamesTheUrl()
        {
            var engine = new AutomationRulesEngine(new MemorySettings(), new MemoryRepository());
            var rule = new AutomationRuleModel
            {
                Enabled = true,
                TriggerType = AutomationTriggerTypes.ClipboardPatternMatch,
                ActionType = AutomationActionTypes.SaveUrlToBooky,
            };

            AutomationRuleTestResult result = await engine.TestAsync(
                rule,
                new AutomationRuleContext { AppendText = "see https://example.com/a?utm_source=x" },
                dryRun: true);

            Assert.IsTrue(result.Succeeded);
            StringAssert.Contains(result.Detail, "https://example.com/a");
            Assert.IsFalse(result.Detail.Contains("utm_source"));
        }

        private static AutomationRuleContext Sms(string body, string phone = "+1555")
        {
            return new AutomationRuleContext
            {
                SmsPhone = phone,
                SmsBody = body,
                AppendText = body,
            };
        }

        private static NoteModel Note(string html, DateTime due, string status)
        {
            return new NoteModel
            {
                HtmlContent = html,
                DueAt = DateTime.SpecifyKind(due.Date, DateTimeKind.Utc),
                Status = status,
            };
        }

        private static DeviceEventModel Event(string title, DateTime start, DateTime end)
        {
            return new DeviceEventModel
            {
                Id = title.GetHashCode(),
                Title = title,
                StartUtc = start,
                EndUtc = end,
            };
        }

        private sealed class MemorySettings : ISettingsService
        {
            public SettingsModel Model { get; } = new SettingsModel();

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

        private sealed class MemoryRepository : IRepositoryStorageService
        {
            public NoteRepositoryModel Repository { get; } = new NoteRepositoryModel();

            public int SaveCount { get; private set; }

            public RepositoryStorageLoadResult LoadRepositoryOrDefault(out NoteRepositoryModel repositoryModel)
            {
                repositoryModel = Repository;
                return RepositoryStorageLoadResult.SuccessfullyLoaded;
            }

            public bool TrySaveRepository(NoteRepositoryModel repositoryModel)
            {
                SaveCount++;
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
                return string.Empty;
            }
        }

        private sealed class RecordingEngine : IAutomationRulesEngine
        {
            public List<string> Triggers { get; } = new List<string>();

            public void Evaluate(string triggerType, AutomationRuleContext context)
            {
                Triggers.Add(triggerType);
            }

            public Task EvaluateAsync(string triggerType, AutomationRuleContext context)
            {
                Evaluate(triggerType, context);
                return Task.CompletedTask;
            }

            public Task<AutomationRuleTestResult> TestAsync(AutomationRuleModel rule, AutomationRuleContext context, bool dryRun)
            {
                return Task.FromResult(new AutomationRuleTestResult());
            }
        }
    }
}
