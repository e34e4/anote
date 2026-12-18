// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Xml.Serialization;

namespace SilentNotes.Models
{
    /// <summary>
    /// One recorded automation run. Settings keep the newest 20.
    /// </summary>
    public class AutomationRuleRunModel
    {
        /// <summary>Gets or sets when the run finished, in UTC.</summary>
        [XmlAttribute("utc")]
        public DateTime Utc { get; set; }

        /// <summary>Gets or sets the rule id. Empty for a draft that was only tested.</summary>
        [XmlAttribute("rule_id")]
        public Guid RuleId { get; set; }

        /// <summary>Gets or sets the rule display name.</summary>
        [XmlAttribute("name")]
        public string RuleName { get; set; }

        /// <summary>Gets or sets the trigger that was evaluated.</summary>
        [XmlAttribute("trigger")]
        public string TriggerType { get; set; }

        /// <summary>Gets or sets a value indicating whether the action was skipped.</summary>
        [XmlAttribute("dry_run")]
        public bool DryRun { get; set; }

        /// <summary>Gets or sets a value indicating whether the rule matched and the action succeeded.</summary>
        [XmlAttribute("ok")]
        public bool Succeeded { get; set; }

        /// <summary>Gets or sets a short result, including the reason a match failed.</summary>
        [XmlElement("detail")]
        public string Detail { get; set; }

        /// <summary>Gets or sets the error text when <see cref="Succeeded"/> is false.</summary>
        [XmlElement("error")]
        public string Error { get; set; }
    }
}
