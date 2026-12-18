// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using SilentNotes.Models;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>Shared lock for automation settings writes (run log and fire keys).</summary>
    internal static class AutomationStateLock
    {
        internal static readonly object Gate = new object();
    }

    /// <summary>A trigger the agenda wants to fire once.</summary>
    public sealed class AgendaAutomationSignal
    {
        /// <summary>Gets or sets the trigger type.</summary>
        public string TriggerType { get; set; }

        /// <summary>Gets or sets the key that suppresses a repeat of this occurrence.</summary>
        public string DedupeKey { get; set; }

        /// <summary>Gets or sets the payload passed to the rules engine.</summary>
        public AutomationRuleContext Context { get; set; }
    }

    /// <summary>
    /// Selects calendar events that are starting and contact follow-ups that are due.
    /// </summary>
    public static class AgendaAutomationTick
    {
        /// <summary>How long after the start an event can still match, so a delayed check still sees it.</summary>
        public const double LookbackMinutes = 30;

        /// <summary>How far ahead an event can match. A 15 minute check stays inside this window.</summary>
        public const double LookaheadMinutes = 20;

        /// <summary>
        /// Builds signals for events starting around <paramref name="localNow"/> and for follow-ups
        /// already on the agenda. All-day events are not treated as a start time.
        /// </summary>
        public static IReadOnlyList<AgendaAutomationSignal> Collect(IReadOnlyList<AgendaItem> items, DateTime localNow)
        {
            var signals = new List<AgendaAutomationSignal>();
            if (items == null)
                return signals;

            string dayKey = localNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            foreach (AgendaItem item in items)
            {
                if (item == null)
                    continue;

                if (item.Kind == AgendaItemKind.Calendar && !item.AllDay && item.StartUtc.HasValue)
                {
                    DateTime startLocal = AgendaComposer.AsLocal(item.StartUtc.Value);
                    double minutes = (startLocal - localNow).TotalMinutes;
                    if (minutes < -LookbackMinutes || minutes > LookaheadMinutes)
                        continue;

                    string title = item.Title ?? string.Empty;
                    signals.Add(new AgendaAutomationSignal
                    {
                        TriggerType = AutomationTriggerTypes.CalendarEventStarting,
                        DedupeKey = "cal:" + item.EventId.ToString(CultureInfo.InvariantCulture)
                            + ":" + item.StartUtc.Value.Ticks.ToString(CultureInfo.InvariantCulture),
                        Context = new AutomationRuleContext
                        {
                            EventTitle = title,
                            EventId = item.EventId,
                            EventStartUtc = item.StartUtc,
                            AppendText = string.IsNullOrWhiteSpace(item.Detail) ? title : title + "\n" + item.Detail,
                            Source = title,
                        },
                    });
                }
                else if (item.Kind == AgendaItemKind.FollowUp && item.ContactId.HasValue)
                {
                    string name = item.Title ?? string.Empty;
                    signals.Add(new AgendaAutomationSignal
                    {
                        TriggerType = AutomationTriggerTypes.ContactFollowUpDue,
                        DedupeKey = "fu:" + item.ContactId.Value.ToString("N") + ":" + dayKey,
                        Context = new AutomationRuleContext
                        {
                            ContactName = name,
                            ContactId = item.ContactId,
                            AppendText = "Follow up: " + name,
                            Source = name,
                        },
                    });
                }
            }

            return signals;
        }
    }

    /// <summary>
    /// Fires agenda signals once each. Keys are stored in settings so a 15 minute check does not repeat an action.
    /// </summary>
    public static class AgendaAutomationRunner
    {
        private const int MaxFireKeys = 80;

        /// <summary>Dispatches new signals to <paramref name="engine"/>. Network actions are not awaited.</summary>
        public static void Dispatch(
            ISettingsService settingsService,
            IAutomationRulesEngine engine,
            IReadOnlyList<AgendaItem> items,
            DateTime localNow)
        {
            foreach (AgendaAutomationSignal signal in Claim(settingsService, engine, items, localNow))
                engine.Evaluate(signal.TriggerType, signal.Context);
        }

        /// <summary>Same as <see cref="Dispatch"/>, but waits for each action to finish.</summary>
        public static async System.Threading.Tasks.Task DispatchAsync(
            ISettingsService settingsService,
            IAutomationRulesEngine engine,
            IReadOnlyList<AgendaItem> items,
            DateTime localNow)
        {
            foreach (AgendaAutomationSignal signal in Claim(settingsService, engine, items, localNow))
                await engine.EvaluateAsync(signal.TriggerType, signal.Context).ConfigureAwait(false);
        }

        private static List<AgendaAutomationSignal> Claim(
            ISettingsService settingsService,
            IAutomationRulesEngine engine,
            IReadOnlyList<AgendaItem> items,
            DateTime localNow)
        {
            var pending = new List<AgendaAutomationSignal>();
            if (settingsService == null || engine == null)
                return pending;

            IReadOnlyList<AgendaAutomationSignal> signals = AgendaAutomationTick.Collect(items, localNow);
            if (signals.Count == 0)
                return pending;

            lock (AutomationStateLock.Gate)
            {
                SettingsModel settings = settingsService.LoadSettingsOrDefault();
                if (settings == null)
                    return pending;

                bool changed = false;
                foreach (AgendaAutomationSignal signal in signals)
                {
                    if (signal == null || string.IsNullOrEmpty(signal.DedupeKey))
                        continue;
                    if (!HasEnabledRule(settings, signal.TriggerType))
                        continue;
                    if (settings.AutomationFireKeys.Contains(signal.DedupeKey))
                        continue;

                    settings.AutomationFireKeys.Add(signal.DedupeKey);
                    pending.Add(signal);
                    changed = true;
                }

                if (settings.AutomationFireKeys.Count > MaxFireKeys)
                {
                    settings.AutomationFireKeys.RemoveRange(0, settings.AutomationFireKeys.Count - MaxFireKeys);
                    changed = true;
                }

                if (changed)
                    settingsService.TrySaveSettingsToLocalDevice(settings);
            }

            return pending;
        }

        private static bool HasEnabledRule(SettingsModel settings, string triggerType)
        {
            if (settings?.AutomationRules == null)
                return false;
            foreach (AutomationRuleModel rule in settings.AutomationRules)
            {
                if (rule != null
                    && rule.Enabled
                    && string.Equals(rule.TriggerType, triggerType, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
