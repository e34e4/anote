// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Linq;
using System.Text.RegularExpressions;
using SilentNotes.Models;

namespace SilentNotes.Services
{
    /// <summary>
    /// Decides whether one automation rule matches a trigger payload.
    /// Keyword matching stays a case-insensitive substring unless the rule opts into a regular expression.
    /// The sender/feed filter is always a case-insensitive substring.
    /// </summary>
    public static class AutomationRuleMatcher
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// Returns true when the rule should run.
        /// <paramref name="error"/> is set when a regular expression is invalid or times out.
        /// </summary>
        public static bool TryMatch(
            AutomationRuleModel rule,
            string triggerType,
            AutomationRuleContext context,
            bool requireEnabled,
            out string error)
        {
            error = null;
            if (rule == null || string.IsNullOrWhiteSpace(triggerType))
                return false;
            if (requireEnabled && !rule.Enabled)
                return false;
            if (!string.Equals(rule.TriggerType, triggerType, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!SenderMatches(rule.MatchSender, context))
                return false;
            return KeywordMatches(rule, BuildHaystack(triggerType, context), out error);
        }

        /// <summary>Gets the text a keyword or regular expression is applied to.</summary>
        public static string BuildHaystack(string triggerType, AutomationRuleContext context)
        {
            context ??= new AutomationRuleContext();
            if (string.Equals(triggerType, AutomationTriggerTypes.SmsReceived, StringComparison.OrdinalIgnoreCase))
                return (context.SmsBody ?? string.Empty).Trim();
            if (string.Equals(triggerType, AutomationTriggerTypes.RssKeywordMatch, StringComparison.OrdinalIgnoreCase))
                return ((context.AppendText ?? string.Empty) + " " + (context.FeedTitle ?? string.Empty)).Trim();
            if (string.Equals(triggerType, AutomationTriggerTypes.MissedCall, StringComparison.OrdinalIgnoreCase))
                return Join(context.CallerName, context.SmsPhone, context.AppendText);
            if (string.Equals(triggerType, AutomationTriggerTypes.ClipboardPatternMatch, StringComparison.OrdinalIgnoreCase))
                return (context.ClipboardText ?? context.AppendText ?? string.Empty).Trim();
            if (string.Equals(triggerType, AutomationTriggerTypes.CalendarEventStarting, StringComparison.OrdinalIgnoreCase))
                return Join(context.EventTitle, context.AppendText);
            if (string.Equals(triggerType, AutomationTriggerTypes.ContactFollowUpDue, StringComparison.OrdinalIgnoreCase))
                return Join(context.ContactName, context.AppendText);
            return (context.AppendText ?? string.Empty).Trim();
        }

        private static bool SenderMatches(string filter, AutomationRuleContext context)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return true;

            string haystack = Join(context?.Source, context?.SmsPhone, context?.FeedTitle, context?.ContactName, context?.CallerName);
            if (haystack.Length == 0)
                return false;
            return haystack.IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool KeywordMatches(AutomationRuleModel rule, string haystack, out string error)
        {
            error = null;
            string keyword = rule.MatchKeyword?.Trim();
            if (string.IsNullOrEmpty(keyword))
                return true;
            if (string.IsNullOrEmpty(haystack))
                return false;

            if (!rule.MatchUseRegex)
                return haystack.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;

            try
            {
                return Regex.IsMatch(
                    haystack,
                    keyword,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    RegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                error = "Regular expression timed out.";
                return false;
            }
            catch (ArgumentException)
            {
                error = "Invalid regular expression.";
                return false;
            }
        }

        private static string Join(params string[] parts)
        {
            if (parts == null || parts.Length == 0)
                return string.Empty;
            return string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part))).Trim();
        }
    }
}
