// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace SilentNotes.Services
{
    /// <summary>
    /// Event payload passed to <see cref="IAutomationRulesEngine.Evaluate"/>.
    /// </summary>
    public class AutomationRuleContext
    {
        /// <summary>Gets or sets the SMS sender number.</summary>
        public string SmsPhone { get; set; }

        /// <summary>Gets or sets the SMS message body.</summary>
        public string SmsBody { get; set; }

        /// <summary>Gets or sets the RSS feed title.</summary>
        public string FeedTitle { get; set; }

        /// <summary>
        /// Gets or sets text to append or use when creating a note (SMS body, RSS snippet, etc.).
        /// </summary>
        public string AppendText { get; set; }

        /// <summary>Gets or sets clipboard text for <see cref="Models.AutomationTriggerTypes.ClipboardPatternMatch"/>.</summary>
        public string ClipboardText { get; set; }

        /// <summary>Gets or sets the calendar event title.</summary>
        public string EventTitle { get; set; }

        /// <summary>Gets or sets the calendar event id.</summary>
        public long? EventId { get; set; }

        /// <summary>Gets or sets the calendar event start.</summary>
        public DateTime? EventStartUtc { get; set; }

        /// <summary>Gets or sets the contact name for a follow-up.</summary>
        public string ContactName { get; set; }

        /// <summary>Gets or sets the contact id for a follow-up.</summary>
        public Guid? ContactId { get; set; }

        /// <summary>Gets or sets the display name of a missed caller.</summary>
        public string CallerName { get; set; }

        /// <summary>
        /// Gets or sets an extra sender/feed label. The sender filter also checks
        /// <see cref="SmsPhone"/>, <see cref="FeedTitle"/>, <see cref="ContactName"/> and <see cref="CallerName"/>.
        /// </summary>
        public string Source { get; set; }
    }
}