using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Crypto.KeyDerivation;
using SilentNotes.Crypto.SymmetricEncryption;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Stories;
using SilentNotes.Stories.SynchronizationStory;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

using Color = System.Drawing.Color;

namespace SilentNotes.ViewModels
{
    internal partial class SettingsViewModel
    {
        /// <summary>Gets the persisted automation rules.</summary>
        public IList<AutomationRuleModel> AutomationRules => Model.AutomationRules;

        /// <summary>Gets trigger options for the automation rule editor.</summary>
        public IReadOnlyList<DropdownItemViewModel> AutomationTriggerOptions { get; } = BuildAutomationTriggerOptions();

        /// <summary>Gets action options for the automation rule editor.</summary>
        public IReadOnlyList<DropdownItemViewModel> AutomationActionOptions { get; } = BuildAutomationActionOptions();

        /// <summary>Gets or sets the draft rule display name.</summary>
        public string DraftAutomationName
        {
            get { return _draftAutomationName; }
            set { SetProperty(ref _draftAutomationName, value); }
        }

        /// <summary>Gets or sets the draft trigger type.</summary>
        public string DraftAutomationTrigger
        {
            get { return _draftAutomationTrigger; }
            set { SetProperty(ref _draftAutomationTrigger, value); }
        }

        /// <summary>Gets or sets the draft match keyword.</summary>
        public string DraftAutomationKeyword
        {
            get { return _draftAutomationKeyword; }
            set { SetProperty(ref _draftAutomationKeyword, value); }
        }

        /// <summary>Gets or sets the draft action type.</summary>
        public string DraftAutomationAction
        {
            get { return _draftAutomationAction; }
            set { SetProperty(ref _draftAutomationAction, value); }
        }

        /// <summary>Gets or sets the draft action parameter.</summary>
        public string DraftAutomationParam
        {
            get { return _draftAutomationParam; }
            set { SetProperty(ref _draftAutomationParam, value); }
        }

        /// <summary>Gets or sets a value indicating whether the draft keyword is a regular expression.</summary>
        public bool DraftAutomationUseRegex
        {
            get { return _draftAutomationUseRegex; }
            set { SetProperty(ref _draftAutomationUseRegex, value); }
        }

        /// <summary>Gets or sets the draft sender or feed filter.</summary>
        public string DraftAutomationSender
        {
            get { return _draftAutomationSender; }
            set { SetProperty(ref _draftAutomationSender, value); }
        }

        /// <summary>Gets or sets the sample text used by Test rule.</summary>
        public string AutomationTestSample
        {
            get { return _automationTestSample; }
            set { SetProperty(ref _automationTestSample, value); }
        }

        /// <summary>Gets or sets the sample sender, feed, or contact used by Test rule.</summary>
        public string AutomationTestSender
        {
            get { return _automationTestSender; }
            set { SetProperty(ref _automationTestSender, value); }
        }

        /// <summary>Gets or sets a value indicating whether Test rule skips the action.</summary>
        public bool AutomationTestDryRun
        {
            get { return _automationTestDryRun; }
            set { SetProperty(ref _automationTestDryRun, value); }
        }

        /// <summary>Gets the message from the latest test.</summary>
        public string AutomationTestMessage
        {
            get { return _automationTestMessage; }
        }

        /// <summary>Gets the recorded runs, newest first.</summary>
        public IList<AutomationRuleRunModel> AutomationRunLog => Model.AutomationRunLog;

        /// <summary>Gets a value indicating whether this device can schedule the daily agenda notification.</summary>
        public bool CanScheduleAgendaNotifications
        {
            get { return _agendaScheduleService?.IsSupported == true; }
        }

        /// <summary>Gets local hours for the agenda notification picker.</summary>
        public int[] AgendaHourOptions { get; } = Enumerable.Range(0, 24).ToArray();

        /// <summary>Gets or sets whether the daily agenda notification is on.</summary>
        public bool AgendaDailyNotificationEnabled
        {
            get { return Model.AgendaDailyNotificationEnabled; }
            set
            {
                if (SetProperty(Model.AgendaDailyNotificationEnabled, value, (bool v) => Model.AgendaDailyNotificationEnabled = v))
                {
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
                    _agendaScheduleService?.Reschedule();
                }
            }
        }

        /// <summary>Gets or sets the local hour of the daily agenda notification.</summary>
        public int AgendaNotificationHour
        {
            get { return Math.Clamp(Model.AgendaNotificationHour, 0, 23); }
            set
            {
                int hour = Math.Clamp(value, 0, 23);
                if (SetProperty(AgendaNotificationHour, hour, (int v) => Model.AgendaNotificationHour = v))
                {
                    _settingsService.TrySaveSettingsToLocalDevice(Model);
                    _agendaScheduleService?.Reschedule();
                }
            }
        }

        /// <summary>Gets the command that adds a draft automation rule.</summary>
        public ICommand AddAutomationRuleCommand { get; }

        /// <summary>Gets the command that deletes an automation rule.</summary>
        public ICommand DeleteAutomationRuleCommand { get; }

        /// <summary>Gets the command that sets rule enabled state.</summary>
        public ICommand SetAutomationRuleEnabledCommand { get; }


        /// <summary>Gets main view tabs in current display order for the settings page.</summary>
        public IReadOnlyList<MainTabOrderItemViewModel> MainTabOrderDisplayItems { get; private set; }

        /// <summary>Gets the command to move a tab one position up in the main view header.</summary>
        public ICommand MoveMainTabUpCommand { get; }

        /// <summary>Gets the command to move a tab one position down in the main view header.</summary>
        public ICommand MoveMainTabDownCommand { get; }

        /// <summary>Gets the command to show or hide a tab in the main view header.</summary>
        public ICommand ToggleMainTabVisibilityCommand { get; }

        /// <summary>Gets the command to reset main tab order and visibility to the default.</summary>
        public ICommand ResetMainTabOrderCommand { get; }

        private void RebuildMainTabOrderDisplayItems()
        {
            var items = new List<MainTabOrderItemViewModel>();
            foreach (int tabIndex in Model.GetEffectiveMainTabOrder())
            {
                if (!MainViewTabCatalog.TryGetTab(tabIndex, out MainViewTabCatalog.TabDescriptor tab))
                    continue;
                items.Add(new MainTabOrderItemViewModel
                {
                    TabIndex = tabIndex,
                    Emoji = tab.Emoji,
                    Title = Language[tab.LanguageKey],
                    IsVisible = !Model.IsMainTabHidden(tabIndex),
                    CanToggleVisibility = SettingsModel.CanHideMainTab(tabIndex),
                });
            }

            MainTabOrderDisplayItems = items;
        }

        private void EnsureMainTabOrderMaterialized()
        {
            if (!SettingsModel.IsValidMainTabOrder(Model.MainTabOrder))
                Model.MainTabOrder = SettingsModel.GetDefaultMainTabOrder();
        }

        private void MoveMainTab(int displayIndex, int direction)
        {
            EnsureMainTabOrderMaterialized();
            int newIndex = displayIndex + direction;
            if (newIndex < 0 || newIndex >= Model.MainTabOrder.Count)
                return;

            // Voice tab stays pinned first.
            const int voiceTab = VoiceViewModel.TabIndex;
            if (Model.MainTabOrder[displayIndex] == voiceTab)
                return;
            if (newIndex == 0 || Model.MainTabOrder[newIndex] == voiceTab)
                return;

            int tabIndex = Model.MainTabOrder[displayIndex];
            Model.MainTabOrder[displayIndex] = Model.MainTabOrder[newIndex];
            Model.MainTabOrder[newIndex] = tabIndex;
            SettingsModel.PinVoiceTabFirst(Model.MainTabOrder);
            _settingsService.TrySaveSettingsToLocalDevice(Model);
            _messengerService.Send(new RedrawCurrentPageMessage());
            RebuildMainTabOrderDisplayItems();
            OnPropertyChanged(nameof(MainTabOrderDisplayItems));
        }

        private void ToggleMainTabVisibility(int tabIndex)
        {
            if (!SettingsModel.CanHideMainTab(tabIndex))
                return;

            if (Model.HiddenMainTabs.Contains(tabIndex))
                Model.HiddenMainTabs.Remove(tabIndex);
            else
                Model.HiddenMainTabs.Add(tabIndex);

            _settingsService.TrySaveSettingsToLocalDevice(Model);
            _messengerService.Send(new RedrawCurrentPageMessage());
            RebuildMainTabOrderDisplayItems();
            OnPropertyChanged(nameof(MainTabOrderDisplayItems));
        }

        private void ResetMainTabOrder()
        {
            Model.MainTabOrder = null;
            Model.HiddenMainTabs.Clear();
            _settingsService.TrySaveSettingsToLocalDevice(Model);
            _messengerService.Send(new RedrawCurrentPageMessage());
            RebuildMainTabOrderDisplayItems();
            OnPropertyChanged(nameof(MainTabOrderDisplayItems));
        }

        private static List<DropdownItemViewModel> BuildAutomationTriggerOptions()
        {
            return new List<DropdownItemViewModel>
            {
                new DropdownItemViewModel { Value = AutomationTriggerTypes.SmsReceived, Description = "automation_trigger_sms" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.AlarmFired, Description = "automation_trigger_alarm_fired" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.AlarmDismissed, Description = "automation_trigger_alarm_dismissed" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.TimerFinished, Description = "automation_trigger_timer" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.RssKeywordMatch, Description = "automation_trigger_rss" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.MissedCall, Description = "automation_trigger_missed_call" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.CalendarEventStarting, Description = "automation_trigger_calendar" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.ClipboardPatternMatch, Description = "automation_trigger_clipboard" },
                new DropdownItemViewModel { Value = AutomationTriggerTypes.ContactFollowUpDue, Description = "automation_trigger_follow_up" },
            };
        }

        private static List<DropdownItemViewModel> BuildAutomationActionOptions()
        {
            return new List<DropdownItemViewModel>
            {
                new DropdownItemViewModel { Value = AutomationActionTypes.OpenTab, Description = "automation_action_open_tab" },
                new DropdownItemViewModel { Value = AutomationActionTypes.OpenDailyNote, Description = "automation_action_open_daily" },
                new DropdownItemViewModel { Value = AutomationActionTypes.OpenRssTab, Description = "automation_action_open_rss" },
                new DropdownItemViewModel { Value = AutomationActionTypes.AppendToNote, Description = "automation_action_append" },
                new DropdownItemViewModel { Value = AutomationActionTypes.CreateNote, Description = "automation_action_create" },
                new DropdownItemViewModel { Value = AutomationActionTypes.SaveUrlToBooky, Description = "automation_action_booky" },
                new DropdownItemViewModel { Value = AutomationActionTypes.ForwardToTelegram, Description = "automation_action_telegram" },
                new DropdownItemViewModel { Value = AutomationActionTypes.ForwardToMail, Description = "automation_action_mail" },
                new DropdownItemViewModel { Value = AutomationActionTypes.RunAiSummaryIntoDailyNote, Description = "automation_action_ai_daily" },
            };
        }

        private void AddAutomationRule()
        {
            if (string.IsNullOrWhiteSpace(DraftAutomationTrigger) || string.IsNullOrWhiteSpace(DraftAutomationAction))
                return;

            var rule = new AutomationRuleModel
            {
                Name = string.IsNullOrWhiteSpace(DraftAutomationName)
                    ? DraftAutomationTrigger + " → " + DraftAutomationAction
                    : DraftAutomationName.Trim(),
                TriggerType = DraftAutomationTrigger,
                MatchKeyword = DraftAutomationKeyword?.Trim(),
                MatchUseRegex = DraftAutomationUseRegex,
                MatchSender = string.IsNullOrWhiteSpace(DraftAutomationSender) ? null : DraftAutomationSender.Trim(),
                ActionType = DraftAutomationAction,
                ActionParam = string.IsNullOrWhiteSpace(DraftAutomationParam) ? null : DraftAutomationParam.Trim(),
            };
            Model.AutomationRules.Add(rule);
            _settingsService.TrySaveSettingsToLocalDevice(Model);
            _agendaScheduleService?.Reschedule();
            DraftAutomationName = string.Empty;
            DraftAutomationKeyword = string.Empty;
            DraftAutomationSender = string.Empty;
            DraftAutomationParam = string.Empty;
            DraftAutomationUseRegex = false;
            OnPropertyChanged(nameof(AutomationRules));
        }

        private void DeleteAutomationRule(AutomationRuleModel rule)
        {
            if (rule == null)
                return;
            Model.AutomationRules.Remove(rule);
            _settingsService.TrySaveSettingsToLocalDevice(Model);
            _agendaScheduleService?.Reschedule();
            OnPropertyChanged(nameof(AutomationRules));
        }

        private void SetAutomationRuleEnabled(AutomationRuleToggleArgs args)
        {
            if (args?.Rule == null)
                return;
            args.Rule.Enabled = args.Enabled;
            _settingsService.TrySaveSettingsToLocalDevice(Model);
            _agendaScheduleService?.Reschedule();
            OnPropertyChanged(nameof(AutomationRules));
        }

        /// <summary>Tests the draft rule without saving it.</summary>
        public Task TestDraftAutomationRuleAsync()
        {
            if (string.IsNullOrWhiteSpace(DraftAutomationTrigger) || string.IsNullOrWhiteSpace(DraftAutomationAction))
            {
                _automationTestMessage = Language["automation_rule_test_missing"];
                OnPropertyChanged(nameof(AutomationTestMessage));
                return Task.CompletedTask;
            }

            var rule = new AutomationRuleModel
            {
                Name = string.IsNullOrWhiteSpace(DraftAutomationName)
                    ? DraftAutomationTrigger + " → " + DraftAutomationAction
                    : DraftAutomationName.Trim(),
                TriggerType = DraftAutomationTrigger,
                MatchKeyword = DraftAutomationKeyword?.Trim(),
                MatchUseRegex = DraftAutomationUseRegex,
                MatchSender = string.IsNullOrWhiteSpace(DraftAutomationSender) ? null : DraftAutomationSender.Trim(),
                ActionType = DraftAutomationAction,
                ActionParam = string.IsNullOrWhiteSpace(DraftAutomationParam) ? null : DraftAutomationParam.Trim(),
                Enabled = true,
            };
            return TestAutomationRuleAsync(rule);
        }

        /// <summary>Tests a saved or draft rule against the sample fields.</summary>
        public async Task TestAutomationRuleAsync(AutomationRuleModel rule)
        {
            if (rule == null)
                return;
            if (_automationRulesEngine == null)
            {
                _automationTestMessage = Language["automation_rule_test_unavailable"];
                OnPropertyChanged(nameof(AutomationTestMessage));
                OnPropertyChanged(nameof(AutomationRunLog));
                return;
            }

            string text = AutomationTestSample ?? string.Empty;
            string sender = AutomationTestSender ?? string.Empty;
            var context = new AutomationRuleContext
            {
                AppendText = text,
                SmsBody = text,
                SmsPhone = sender,
                FeedTitle = sender,
                ClipboardText = text,
                EventTitle = text,
                ContactName = string.IsNullOrWhiteSpace(sender) ? text : sender,
                CallerName = sender,
                Source = sender,
            };
            AutomationRuleTestResult result = await _automationRulesEngine.TestAsync(rule, context, AutomationTestDryRun);
            _automationTestMessage = result?.Detail ?? string.Empty;
            OnPropertyChanged(nameof(AutomationTestMessage));
            OnPropertyChanged(nameof(AutomationRunLog));
        }

        /// <summary>Resolves a localized label for a trigger type in the settings UI.</summary>
        public string DescribeAutomationTrigger(string triggerType)
        {
            DropdownItemViewModel item = AutomationTriggerOptions.FirstOrDefault(
                candidate => string.Equals(candidate.Value, triggerType, StringComparison.OrdinalIgnoreCase));
            if (item != null && !string.IsNullOrEmpty(item.Description))
                return Language[item.Description];
            return triggerType ?? string.Empty;
        }

        /// <summary>Resolves a localized label for an action type in the settings UI.</summary>
        public string DescribeAutomationAction(string actionType)
        {
            DropdownItemViewModel item = AutomationActionOptions.FirstOrDefault(
                candidate => string.Equals(candidate.Value, actionType, StringComparison.OrdinalIgnoreCase));
            if (item != null && !string.IsNullOrEmpty(item.Description))
                return Language[item.Description];
            return actionType ?? string.Empty;
        }
    }

    /// <summary>Payload for enabling or disabling an automation rule.</summary>
    public sealed class AutomationRuleToggleArgs
    {
        /// <summary>Gets or sets the rule to update.</summary>
        public AutomationRuleModel Rule { get; set; }

        /// <summary>Gets or sets the new enabled flag.</summary>
        public bool Enabled { get; set; }
    }

    /// <summary>One row in the main tab order settings list.</summary>
    public sealed class MainTabOrderItemViewModel
    {
        /// <summary>Gets or sets the stable tab index.</summary>
        public int TabIndex { get; set; }

        /// <summary>Gets or sets the emoji label.</summary>
        public string Emoji { get; set; }

        /// <summary>Gets or sets the localized tab title.</summary>
        public string Title { get; set; }

        /// <summary>Gets or sets a value indicating whether the tab is shown in the main view bar.</summary>
        public bool IsVisible { get; set; } = true;

        /// <summary>Gets or sets a value indicating whether the user may hide this tab.</summary>
        public bool CanToggleVisibility { get; set; } = true;
    }
}
