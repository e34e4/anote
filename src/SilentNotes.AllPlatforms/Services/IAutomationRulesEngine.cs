// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System.Threading.Tasks;
using SilentNotes.Models;

namespace SilentNotes.Services
{
    /// <summary>
    /// Evaluates device-local automation rules stored in settings.
    /// </summary>
    public interface IAutomationRulesEngine
    {
        /// <summary>
        /// Runs all enabled rules matching <paramref name="triggerType"/>.
        /// Matching failures and action errors are written to the run log. This method does not throw.
        /// </summary>
        /// <param name="triggerType">A value from <see cref="AutomationTriggerTypes"/>.</param>
        /// <param name="context">Trigger-specific data; may be null.</param>
        void Evaluate(string triggerType, AutomationRuleContext context);

        /// <summary>
        /// Same as <see cref="Evaluate"/>, but waits until every matched action has finished,
        /// including Telegram, mail, and AI. Background alarms use this so the process stays up
        /// for the send. This method does not throw.
        /// </summary>
        Task EvaluateAsync(string triggerType, AutomationRuleContext context);

        /// <summary>
        /// Evaluates one rule against <paramref name="context"/> and records the result.
        /// When <paramref name="dryRun"/> is true the action is described and not performed.
        /// A disabled rule can still be tested.
        /// </summary>
        Task<AutomationRuleTestResult> TestAsync(AutomationRuleModel rule, AutomationRuleContext context, bool dryRun);
    }
}
