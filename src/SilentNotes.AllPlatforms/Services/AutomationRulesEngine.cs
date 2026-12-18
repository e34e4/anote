// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using SilentNotes;
using SilentNotes.Models;
using SilentNotes.ViewModels;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// Best-effort executor for local automation rules.
    /// Callers of <see cref="Evaluate"/> never see an exception. Matched runs and errors are kept
    /// in <see cref="SettingsModel.AutomationRunLog"/> (newest 20).
    /// </summary>
    public class AutomationRulesEngine : IAutomationRulesEngine
    {
        private const int MaxRunLog = 20;
        private readonly ISettingsService _settingsService;
        private readonly IRepositoryStorageService _repositoryService;
        private readonly IMessengerService _messengerService;
        private readonly ITelegramService _telegramService;
        private readonly IMailService _mailService;
        private readonly IAiActionService _aiActionService;

        /// <summary>
        /// Initializes a new instance of the <see cref="AutomationRulesEngine"/> class.
        /// </summary>
        public AutomationRulesEngine(
            ISettingsService settingsService,
            IRepositoryStorageService repositoryService,
            IMessengerService messengerService = null,
            ITelegramService telegramService = null,
            IMailService mailService = null,
            IAiActionService aiActionService = null)
        {
            _settingsService = settingsService;
            _repositoryService = repositoryService;
            _messengerService = messengerService;
            _telegramService = telegramService;
            _mailService = mailService;
            _aiActionService = aiActionService;
        }

        /// <inheritdoc/>
        public void Evaluate(string triggerType, AutomationRuleContext context)
        {
            try
            {
                EvaluateCore(triggerType, context, waitForNetwork: false).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        /// <inheritdoc/>
        public Task EvaluateAsync(string triggerType, AutomationRuleContext context)
        {
            return EvaluateCore(triggerType, context, waitForNetwork: true);
        }

        private async Task EvaluateCore(string triggerType, AutomationRuleContext context, bool waitForNetwork)
        {
            if (string.IsNullOrWhiteSpace(triggerType) || _settingsService == null)
                return;

            try
            {
                SettingsModel settings = _settingsService.LoadSettingsOrDefault();
                if (settings?.AutomationRules == null || settings.AutomationRules.Count == 0)
                    return;

                context ??= new AutomationRuleContext();
                foreach (AutomationRuleModel rule in settings.AutomationRules.ToList())
                {
                    if (rule == null || !rule.Enabled)
                        continue;
                    if (!string.Equals(rule.TriggerType, triggerType, StringComparison.OrdinalIgnoreCase))
                        continue;

                    Task<AutomationRuleTestResult> run = RunAndLogAsync(rule, triggerType, context, dryRun: false, logMisses: false);
                    if (waitForNetwork || !IsNetwork(rule.ActionType))
                        await run.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <inheritdoc/>
        public Task<AutomationRuleTestResult> TestAsync(AutomationRuleModel rule, AutomationRuleContext context, bool dryRun)
        {
            context ??= new AutomationRuleContext();
            if (rule == null)
            {
                return Task.FromResult(new AutomationRuleTestResult
                {
                    Detail = "Rule is missing.",
                    Error = "Rule is missing.",
                    DryRun = dryRun,
                });
            }

            return RunAndLogAsync(rule, rule.TriggerType, context, dryRun, logMisses: true);
        }

        private async Task<AutomationRuleTestResult> RunAndLogAsync(
            AutomationRuleModel rule,
            string triggerType,
            AutomationRuleContext context,
            bool dryRun,
            bool logMisses)
        {
            var result = new AutomationRuleTestResult { DryRun = dryRun };
            bool log = false;
            try
            {
                bool matched = AutomationRuleMatcher.TryMatch(rule, triggerType, context, requireEnabled: !logMisses, out string error);
                result.Matched = matched;
                if (!matched)
                {
                    result.Succeeded = false;
                    result.Error = error;
                    result.Detail = string.IsNullOrEmpty(error) ? "Did not match." : error;
                    log = logMisses || !string.IsNullOrEmpty(error);
                    return result;
                }

                if (dryRun)
                    result.Detail = Describe(rule, context);
                else if (IsNetwork(rule.ActionType))
                    result.Detail = await ExecuteNetworkAsync(rule, context).ConfigureAwait(false);
                else
                    result.Detail = ExecuteLocal(rule, context);

                result.Succeeded = true;
                log = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Succeeded = false;
                result.Error = ex.Message;
                result.Detail = string.IsNullOrWhiteSpace(ex.Message) ? "The action failed." : ex.Message;
                log = true;
                return result;
            }
            finally
            {
                if (log)
                    AppendLog(rule, triggerType, result);
            }
        }

        private static bool IsNetwork(string action)
        {
            return string.Equals(action, AutomationActionTypes.ForwardToTelegram, StringComparison.OrdinalIgnoreCase)
                || string.Equals(action, AutomationActionTypes.ForwardToMail, StringComparison.OrdinalIgnoreCase)
                || string.Equals(action, AutomationActionTypes.RunAiSummaryIntoDailyNote, StringComparison.OrdinalIgnoreCase);
        }

        private string Describe(AutomationRuleModel rule, AutomationRuleContext context)
        {
            string action = rule.ActionType ?? string.Empty;
            if (string.Equals(action, AutomationActionTypes.OpenTab, StringComparison.OrdinalIgnoreCase))
            {
                if (ResolveTabIndex(rule.ActionParam) == null)
                    throw new InvalidOperationException("Unknown tab.");
                return "Would open a tab.";
            }

            if (string.Equals(action, AutomationActionTypes.OpenRssTab, StringComparison.OrdinalIgnoreCase))
                return "Would open the RSS tab.";
            if (string.Equals(action, AutomationActionTypes.OpenDailyNote, StringComparison.OrdinalIgnoreCase))
                return "Would open today's note.";
            if (string.Equals(action, AutomationActionTypes.AppendToNote, StringComparison.OrdinalIgnoreCase))
            {
                RequireText(context);
                return "Would append to a note.";
            }

            if (string.Equals(action, AutomationActionTypes.CreateNote, StringComparison.OrdinalIgnoreCase))
            {
                RequireText(context);
                return "Would create a note.";
            }

            if (string.Equals(action, AutomationActionTypes.SaveUrlToBooky, StringComparison.OrdinalIgnoreCase))
                return "Would save " + RequireUrl(context) + " to Booky.";
            if (string.Equals(action, AutomationActionTypes.ForwardToTelegram, StringComparison.OrdinalIgnoreCase))
            {
                RequireText(context);
                return "Would forward to Telegram Saved Messages.";
            }

            if (string.Equals(action, AutomationActionTypes.ForwardToMail, StringComparison.OrdinalIgnoreCase))
                return "Would send mail to " + RequireMailAddress(rule) + ".";
            if (string.Equals(action, AutomationActionTypes.RunAiSummaryIntoDailyNote, StringComparison.OrdinalIgnoreCase))
            {
                RequireText(context);
                return "Would summarize into today's note.";
            }

            throw new InvalidOperationException("Unknown action.");
        }

        private string ExecuteLocal(AutomationRuleModel rule, AutomationRuleContext context)
        {
            string action = rule.ActionType ?? string.Empty;
            if (string.Equals(action, AutomationActionTypes.OpenTab, StringComparison.OrdinalIgnoreCase))
            {
                int? tabIndex = ResolveTabIndex(rule.ActionParam);
                if (tabIndex == null)
                    throw new InvalidOperationException("Unknown tab.");
                OpenTab(tabIndex.Value);
                return "Opened a tab.";
            }

            if (string.Equals(action, AutomationActionTypes.OpenRssTab, StringComparison.OrdinalIgnoreCase))
            {
                OpenTab(RssViewModel.TabIndex);
                return "Opened the RSS tab.";
            }

            if (string.Equals(action, AutomationActionTypes.OpenDailyNote, StringComparison.OrdinalIgnoreCase))
            {
                OpenDailyNote();
                return "Opened today's note.";
            }

            if (string.Equals(action, AutomationActionTypes.AppendToNote, StringComparison.OrdinalIgnoreCase))
            {
                AppendOrCreate(rule, context, create: false);
                return "Appended to a note.";
            }

            if (string.Equals(action, AutomationActionTypes.CreateNote, StringComparison.OrdinalIgnoreCase))
            {
                AppendOrCreate(rule, context, create: true);
                return "Created a note.";
            }

            if (string.Equals(action, AutomationActionTypes.SaveUrlToBooky, StringComparison.OrdinalIgnoreCase))
                return SaveUrl(rule, context);

            throw new InvalidOperationException("Unknown action.");
        }

        private async Task<string> ExecuteNetworkAsync(AutomationRuleModel rule, AutomationRuleContext context)
        {
            string action = rule.ActionType ?? string.Empty;
            if (string.Equals(action, AutomationActionTypes.ForwardToTelegram, StringComparison.OrdinalIgnoreCase))
            {
                if (_telegramService == null)
                    throw new InvalidOperationException("Telegram is not available.");
                string text = TrimTelegram(RequireText(context));
                TelegramOperationResult sent = await _telegramService.SendToSavedMessagesAsync(text).ConfigureAwait(false);
                if (sent == null || !sent.Success)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(sent?.ErrorMessage) ? "Telegram send failed." : sent.ErrorMessage);
                return "Forwarded to Telegram Saved Messages.";
            }

            if (string.Equals(action, AutomationActionTypes.ForwardToMail, StringComparison.OrdinalIgnoreCase))
            {
                if (_mailService == null)
                    throw new InvalidOperationException("Mail is not available.");
                string to = RequireMailAddress(rule);
                MailStoreModel store = _mailService.LoadStore();
                MailAccountModel account = store?.Accounts?.FirstOrDefault(candidate =>
                    candidate != null && !string.IsNullOrWhiteSpace(candidate.EmailAddress));
                if (account == null)
                    throw new InvalidOperationException("No mail account is set up.");

                var message = new MailMessageModel
                {
                    From = account.EmailAddress,
                    To = to,
                    Subject = string.IsNullOrWhiteSpace(rule.Name) ? "aNote" : rule.Name.Trim(),
                    BodyText = RequireText(context),
                };
                MailOperationResult sent = await _mailService.SendMessageAsync(account, message).ConfigureAwait(false);
                if (sent == null || !sent.Success)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(sent?.ErrorMessage) ? "Mail send failed." : sent.ErrorMessage);
                return "Sent mail to " + to + ".";
            }

            if (string.Equals(action, AutomationActionTypes.RunAiSummaryIntoDailyNote, StringComparison.OrdinalIgnoreCase))
            {
                if (_aiActionService == null || !_aiActionService.IsConfigured)
                    throw new InvalidOperationException("No AI provider is configured.");
                string summary = await _aiActionService.RunAsync(AiTextAction.Summarize, RequireText(context)).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(summary))
                    throw new InvalidOperationException("AI returned an empty summary.");
                NoteRepositoryModel repository = LoadRepositoryOrThrow();
                AppendToNoteTarget(repository, "daily", "AI summary\n" + summary.Trim());
                if (!_repositoryService.TrySaveRepository(repository))
                    throw new InvalidOperationException("Could not save the note.");
                _messengerService?.Send(new NotesChangedMessage());
                return "Added an AI summary to today's note.";
            }

            throw new InvalidOperationException("Unknown action.");
        }

        private string SaveUrl(AutomationRuleModel rule, AutomationRuleContext context)
        {
            string url = RequireUrl(context);
            NoteRepositoryModel repository = LoadRepositoryOrThrow();
            bool exists = repository.Bookmarks.Any(bookmark =>
                bookmark != null && string.Equals(bookmark.Url, url, StringComparison.OrdinalIgnoreCase));
            if (exists)
                return "Bookmark already exists.";

            string title = rule.ActionParam?.Trim();
            if (string.IsNullOrEmpty(title) || BookyUrlUtils.LooksLikeUrl(title))
                title = BookyUrlUtils.HostOf(url);

            repository.Bookmarks.Insert(0, new BookmarkModel
            {
                Url = url,
                Title = title,
            });
            if (!_repositoryService.TrySaveRepository(repository))
                throw new InvalidOperationException("Could not save the bookmark.");
            _messengerService?.Send(new BookyChangedMessage());
            return "Saved " + url + " to Booky.";
        }

        private void AppendOrCreate(AutomationRuleModel rule, AutomationRuleContext context, bool create)
        {
            string text = RequireText(context);
            NoteRepositoryModel repository = LoadRepositoryOrThrow();
            if (create)
            {
                string title = string.IsNullOrWhiteSpace(rule.ActionParam) ? "Automation" : rule.ActionParam.Trim();
                CaptureNoteHelper.CreateTextNote(repository, title, text);
            }
            else
            {
                AppendToNoteTarget(repository, rule.ActionParam, text);
            }

            if (!_repositoryService.TrySaveRepository(repository))
                throw new InvalidOperationException("Could not save the note.");
            _messengerService?.Send(new NotesChangedMessage());
        }

        private NoteRepositoryModel LoadRepositoryOrThrow()
        {
            if (_repositoryService == null)
                throw new InvalidOperationException("The note repository is not available.");
            RepositoryStorageLoadResult loadResult = _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
            if (loadResult == RepositoryStorageLoadResult.InvalidRepository
                || repository == null
                || object.ReferenceEquals(repository, NoteRepositoryModel.InvalidRepository))
                throw new InvalidOperationException("The note repository is not available.");
            return repository;
        }

        private static string RequireText(AutomationRuleContext context)
        {
            string text = FirstText(context);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("There is no text to use.");
            return text;
        }

        private static string RequireUrl(AutomationRuleContext context)
        {
            string url = BookyUrlUtils.FirstUrl(RequireText(context));
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("No URL in the text.");
            return UrlCheckUtils.CleanTrackingParams(url, out _);
        }

        private static string RequireMailAddress(AutomationRuleModel rule)
        {
            string to = rule.ActionParam?.Trim();
            if (string.IsNullOrWhiteSpace(to) || to.IndexOf('@') < 0)
                throw new InvalidOperationException("The action parameter must be the recipient email address.");
            return to;
        }

        private static string FirstText(AutomationRuleContext context)
        {
            if (context == null)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(context.AppendText))
                return context.AppendText.Trim();
            if (!string.IsNullOrWhiteSpace(context.SmsBody))
                return FormatSmsCapture(context.SmsPhone, context.SmsBody);
            if (!string.IsNullOrWhiteSpace(context.ClipboardText))
                return context.ClipboardText.Trim();
            if (!string.IsNullOrWhiteSpace(context.EventTitle))
                return context.EventTitle.Trim();
            if (!string.IsNullOrWhiteSpace(context.ContactName))
                return context.ContactName.Trim();
            return string.Empty;
        }

        private static string TrimTelegram(string text)
        {
            if (text != null && text.Length > 4000)
                return text.Substring(0, 4000);
            return text ?? string.Empty;
        }

        private void AppendLog(AutomationRuleModel rule, string triggerType, AutomationRuleTestResult result)
        {
            if (_settingsService == null || result == null)
                return;

            try
            {
                lock (AutomationStateLock.Gate)
                {
                    SettingsModel settings = _settingsService.LoadSettingsOrDefault();
                    if (settings == null)
                        return;

                    settings.AutomationRunLog.Insert(0, new AutomationRuleRunModel
                    {
                        Utc = DateTime.UtcNow,
                        RuleId = rule?.Id ?? Guid.Empty,
                        RuleName = rule?.Name,
                        TriggerType = triggerType,
                        DryRun = result.DryRun,
                        Succeeded = result.Succeeded,
                        Detail = TrimDetail(result.Detail),
                        Error = TrimDetail(result.Error),
                    });
                    while (settings.AutomationRunLog.Count > MaxRunLog)
                        settings.AutomationRunLog.RemoveAt(settings.AutomationRunLog.Count - 1);
                    _settingsService.TrySaveSettingsToLocalDevice(settings);
                }
            }
            catch (Exception)
            {
            }
        }

        private static string TrimDetail(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            value = value.Trim();
            return value.Length <= 300 ? value : value.Substring(0, 300);
        }

        private static string FormatSmsCapture(string phone, string body)
        {
            string from = string.IsNullOrWhiteSpace(phone) ? "SMS" : phone.Trim();
            return from + "\n" + (body ?? string.Empty).Trim();
        }

        private static bool AppendToNoteTarget(NoteRepositoryModel repository, string param, string text)
        {
            string target = (param ?? string.Empty).Trim();
            if (string.Equals(target, "scratch", StringComparison.OrdinalIgnoreCase)
                || string.Equals(target, "scratchpad", StringComparison.OrdinalIgnoreCase))
            {
                CaptureNoteHelper.AppendScratchpad(repository, text);
                return true;
            }

            if (string.Equals(target, "daily", StringComparison.OrdinalIgnoreCase))
            {
                NoteModel daily = DailyNoteHelper.EnsureTodayWithoutCalendar(repository, out _);
                AppendParagraph(daily, text);
                daily.RefreshModifiedAt();
                return true;
            }

            if (!string.IsNullOrWhiteSpace(target))
            {
                NoteModel note = repository.Notes.FirstOrDefault(candidate =>
                    string.Equals(NoteHtmlUtils.GetTitle(candidate.HtmlContent), target, StringComparison.OrdinalIgnoreCase));
                if (note != null)
                {
                    AppendParagraph(note, text);
                    note.RefreshModifiedAt();
                    return true;
                }
            }

            CaptureNoteHelper.AppendScratchpad(repository, text);
            return true;
        }

        private static void AppendParagraph(NoteModel note, string text)
        {
            if (note == null)
                return;

            string encoded = WebUtility.HtmlEncode((text ?? string.Empty).Trim()).Replace("\n", "<br/>");
            string block = "<p>" + encoded + "</p>";
            string html = note.HtmlContent ?? string.Empty;
            note.HtmlContent = string.IsNullOrEmpty(html) ? block : html + block;
        }

        private static int? ResolveTabIndex(string param)
        {
            string raw = (param ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw))
                return 0;

            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
                && MainViewTabCatalog.TryGetTab(index, out _))
                return index;

            foreach (MainViewTabCatalog.TabDescriptor tab in MainViewTabCatalog.AllTabs)
            {
                if (string.Equals(tab.LanguageKey, raw, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tab.Emoji, raw, StringComparison.Ordinal))
                    return tab.Index;
            }

            string lowered = raw.ToLowerInvariant();
            foreach (MainViewTabCatalog.TabDescriptor tab in MainViewTabCatalog.AllTabs)
            {
                if (tab.LanguageKey != null && tab.LanguageKey.IndexOf(lowered, StringComparison.OrdinalIgnoreCase) >= 0)
                    return tab.Index;
            }

            return null;
        }

        private void OpenTab(int tabIndex)
        {
            TabIntentRequest.Pending = new TabIntentRequest { TabIndex = tabIndex };
            _messengerService?.Send(new TabIntentMessage());
        }

        private void OpenDailyNote()
        {
            if (_repositoryService == null)
            {
                OpenTab(0);
                return;
            }

            RepositoryStorageLoadResult loadResult = _repositoryService.LoadRepositoryOrDefault(out NoteRepositoryModel repository);
            if (loadResult == RepositoryStorageLoadResult.InvalidRepository
                || repository == null
                || object.ReferenceEquals(repository, NoteRepositoryModel.InvalidRepository))
            {
                OpenTab(0);
                return;
            }

            NoteModel note = DailyNoteHelper.EnsureTodayWithoutCalendar(repository, out bool changed);
            if (changed)
                _repositoryService.TrySaveRepository(repository);
            _messengerService?.Send(new NotesChangedMessage());
            if (note != null && note.Id != Guid.Empty)
            {
                RouteIntentRequest.Pending = new RouteIntentRequest
                {
                    Route = RouteNames.Combine(RouteNames.Note, note.Id),
                };
                _messengerService?.Send(new RouteIntentMessage());
            }
            else
            {
                OpenTab(0);
            }
        }
    }
}
