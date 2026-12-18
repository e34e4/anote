// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>Outcome of <see cref="IAutomationRulesEngine.TestAsync"/>.</summary>
    public sealed class AutomationRuleTestResult
    {
        /// <summary>Gets or sets a value indicating whether the keyword and sender filters matched.</summary>
        public bool Matched { get; set; }

        /// <summary>Gets or sets a value indicating whether the action succeeded, or the dry run was valid.</summary>
        public bool Succeeded { get; set; }

        /// <summary>Gets or sets a value indicating whether the action was not performed.</summary>
        public bool DryRun { get; set; }

        /// <summary>Gets or sets the message to show in Settings.</summary>
        public string Detail { get; set; }

        /// <summary>Gets or sets the error text when <see cref="Succeeded"/> is false.</summary>
        public string Error { get; set; }
    }
}
