using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;

namespace AnoteTest.Services
{
    [TestClass]
    public class AutomationRulesEngineTest
    {
        [TestMethod]
        public void Evaluate_SkipsDisabledRulesAndOtherTriggers()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Enabled = false,
                TriggerType = AutomationTriggerTypes.SmsReceived,
                ActionType = AutomationActionTypes.CreateNote,
                ActionParam = "Skipped",
            });
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Enabled = true,
                TriggerType = AutomationTriggerTypes.MissedCall,
                ActionType = AutomationActionTypes.CreateNote,
            });
            var engine = new AutomationRulesEngine(settings, repo);

            engine.Evaluate(null, new AutomationRuleContext());
            engine.Evaluate(AutomationTriggerTypes.SmsReceived, new AutomationRuleContext { SmsBody = "hello", AppendText = "hello" });

            Assert.AreEqual(0, repo.Repository.Notes.Count);
            Assert.AreEqual(0, settings.Model.AutomationRunLog.Count);
        }

        [TestMethod]
        public void Evaluate_AppendsToATitledNoteDailyNoteOrScratchpad()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            repo.Repository.Notes.Add(new NoteModel
            {
                HtmlContent = "<h1>Inbox</h1><p>keep</p>",
            });
            settings.Model.AutomationRules.Add(Rule(AutomationActionTypes.AppendToNote, "Inbox"));
            settings.Model.AutomationRules.Add(Rule(AutomationActionTypes.AppendToNote, "daily"));
            settings.Model.AutomationRules.Add(Rule(AutomationActionTypes.AppendToNote, "missing-title"));
            var engine = new AutomationRulesEngine(settings, repo);
            var context = new AutomationRuleContext { AppendText = "added line" };

            engine.Evaluate(AutomationTriggerTypes.ClipboardPatternMatch, context);

            NoteModel inbox = repo.Repository.Notes.First(note => NoteHtmlUtils.GetTitle(note.HtmlContent) == "Inbox");
            StringAssert.Contains(inbox.HtmlContent, "keep");
            StringAssert.Contains(inbox.HtmlContent, "added line");

            NoteModel daily = repo.Repository.Notes.First(note => note.Tags.Contains(DailyNoteHelper.DailyTag));
            StringAssert.Contains(daily.HtmlContent, "added line");
            Assert.AreEqual(DailyNoteHelper.GetTodayTitle(), NoteHtmlUtils.GetTitle(daily.HtmlContent));

            NoteModel scratch = repo.Repository.Notes.First(note => note.Id == CaptureNoteHelper.ScratchpadNoteId);
            Assert.IsTrue(scratch.Tags.Contains(CaptureNoteHelper.ScratchpadTag));
            StringAssert.Contains(scratch.HtmlContent, "added line");
            Assert.AreEqual(3, settings.Model.AutomationRunLog.Count);
            Assert.IsTrue(settings.Model.AutomationRunLog.All(entry => entry.Succeeded));
        }

        [TestMethod]
        public void Evaluate_UnknownActionIsLoggedAndDoesNotEscape()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            settings.Model.AutomationRules.Add(new AutomationRuleModel
            {
                Name = "Broken",
                Enabled = true,
                TriggerType = AutomationTriggerTypes.SmsReceived,
                ActionType = "not-an-action",
            });
            var engine = new AutomationRulesEngine(settings, repo);

            engine.Evaluate(AutomationTriggerTypes.SmsReceived, new AutomationRuleContext { AppendText = "text" });

            Assert.AreEqual(0, repo.Repository.Notes.Count);
            Assert.AreEqual(1, settings.Model.AutomationRunLog.Count);
            Assert.IsFalse(settings.Model.AutomationRunLog[0].Succeeded);
            StringAssert.Contains(settings.Model.AutomationRunLog[0].Error, "Unknown");
        }

        [TestMethod]
        public async Task TestAsync_CapsTheRunLogAndSavesABookmarkOnce()
        {
            var settings = new MemorySettings();
            var repo = new MemoryRepository();
            var rule = new AutomationRuleModel
            {
                Name = "Clip",
                Enabled = true,
                TriggerType = AutomationTriggerTypes.ClipboardPatternMatch,
                ActionType = AutomationActionTypes.SaveUrlToBooky,
            };
            var engine = new AutomationRulesEngine(settings, repo);
            var context = new AutomationRuleContext { AppendText = "see https://example.com/a" };

            for (int i = 0; i < 25; i++)
                await engine.TestAsync(rule, context, dryRun: i > 0);

            Assert.AreEqual(20, settings.Model.AutomationRunLog.Count);
            Assert.AreEqual(1, repo.Repository.Bookmarks.Count);
            Assert.AreEqual("https://example.com/a", repo.Repository.Bookmarks[0].Url);
            Assert.IsTrue(settings.Model.AutomationRunLog.All(entry => entry.RuleName == "Clip"));
        }

        private static AutomationRuleModel Rule(string action, string param)
        {
            return new AutomationRuleModel
            {
                Enabled = true,
                TriggerType = AutomationTriggerTypes.ClipboardPatternMatch,
                ActionType = action,
                ActionParam = param,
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

            public RepositoryStorageLoadResult LoadRepositoryOrDefault(out NoteRepositoryModel repositoryModel)
            {
                repositoryModel = Repository;
                return RepositoryStorageLoadResult.SuccessfullyLoaded;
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
                return string.Empty;
            }
        }
    }
}
