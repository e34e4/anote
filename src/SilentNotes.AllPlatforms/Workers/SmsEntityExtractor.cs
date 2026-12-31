// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Kind of entity detected inside an SMS message body.
    /// </summary>
    public enum SmsEntityKind
    {
        /// <summary>An HTTP(S), www, or bare-domain URL.</summary>
        Url,

        /// <summary>A phone number.</summary>
        Phone,
    }

    /// <summary>
    /// Represents a URL or phone number located in an SMS message body.
    /// </summary>
    public sealed class SmsEntity
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SmsEntity"/> class.
        /// </summary>
        public SmsEntity(SmsEntityKind kind, string value, int start, int length)
        {
            Kind = kind;
            Value = value;
            Start = start;
            Length = length;
        }

        /// <summary>Gets the entity kind.</summary>
        public SmsEntityKind Kind { get; }

        /// <summary>Gets the matched text (with trailing punctuation trimmed).</summary>
        public string Value { get; }

        /// <summary>Gets the zero-based start index in the source text.</summary>
        public int Start { get; }

        /// <summary>Gets the length of the matched span in the source text.</summary>
        public int Length { get; }
    }

    /// <summary>
    /// Automatically identifies URL links and phone numbers in SMS message text.
    /// </summary>
    public static class SmsEntityExtractor
    {
        private static readonly Regex UrlRegex = new Regex(
            @"(?<![A-Za-z0-9_@/\-])(?:https?://[^\s<>""'\]]+|www\.[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+(?:/[^\s<>""'\]]*)?|(?:[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?\.)+(?:com|org|net|ru|su|by|kz|ua|uk|de|fr|eu|io|me|co|info|biz|app|dev|link|ly|gl|cc|tv|xyz|site|online|shop|store|club|pro|tech|ai|gg|to|im|in|us|ca|au|jp|cn|рф)(?::\d{1,5})?(?:/[^\s<>""'\]]*)?)(?![A-Za-z0-9_])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Ipv4Regex = new Regex(
            @"^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$",
            RegexOptions.Compiled);

        private static readonly char[] TrailingUrlPunctuation = { '.', ',', ';', ':', '!', '?', ')', ']', '}', '»', '”', '"' };

        /// <summary>
        /// Extracts all detected URLs and phone numbers from the text in order of appearance.
        /// URLs take precedence over phone numbers when spans overlap.
        /// </summary>
        public static IReadOnlyList<SmsEntity> Extract(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return Array.Empty<SmsEntity>();

            var entities = new List<SmsEntity>();
            var urlRanges = new List<(int Start, int End)>();

            // 1. Detect URLs first so digits inside URLs are never misread as phone numbers.
            foreach (Match match in UrlRegex.Matches(text))
            {
                if (!match.Success || match.Length == 0)
                    continue;

                string raw = match.Value;
                string trimmed = TrimTrailingUrlPunctuation(raw);
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                // Ensure bare domains are not part of an email address or preceded by another dot.
                if (match.Index > 0 && text[match.Index - 1] == '.')
                    continue;

                // Avoid matching file names or decimals if a match has no scheme and no path.
                if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase) &&
                    IsFollowedByAt(text, match.Index + trimmed.Length))
                    continue;

                entities.Add(new SmsEntity(SmsEntityKind.Url, trimmed, match.Index, trimmed.Length));
                urlRanges.Add((match.Index, match.Index + trimmed.Length));
            }

            // 2. Scan for phone numbers in non-URL regions.
            ExtractPhones(text, urlRanges, entities);

            if (entities.Count > 1)
                entities.Sort((a, b) => a.Start.CompareTo(b.Start));

            return entities;
        }

        /// <summary>
        /// Extracts unique URLs and phone numbers while preserving the order of first appearance.
        /// </summary>
        public static IReadOnlyList<SmsEntity> ExtractUnique(string text)
        {
            IReadOnlyList<SmsEntity> all = Extract(text);
            if (all.Count <= 1)
                return all;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unique = new List<SmsEntity>(all.Count);
            foreach (SmsEntity entity in all)
            {
                string key = entity.Kind == SmsEntityKind.Phone
                    ? "P:" + NormalizePhoneDigits(entity.Value)
                    : "U:" + entity.Value;
                if (seen.Add(key))
                    unique.Add(entity);
            }
            return unique;
        }

        /// <summary>
        /// Returns a digits-only representation of a phone number (preserving a leading '+').
        /// </summary>
        public static string NormalizePhoneDigits(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var chars = new char[value.Length];
            int count = 0;
            foreach (char c in value)
            {
                if (c == '+' && count == 0)
                    chars[count++] = c;
                else if (c >= '0' && c <= '9')
                    chars[count++] = c;
            }
            return new string(chars, 0, count);
        }

        private static void ExtractPhones(string text, List<(int Start, int End)> urlRanges, List<SmsEntity> entities)
        {
            int n = text.Length;
            int i = 0;

            while (i < n)
            {
                char c = text[i];
                bool startsWithPlus = c == '+' && i + 1 < n && (IsAsciiDigit(text[i + 1]) || text[i + 1] == '(' || IsSpaceChar(text[i + 1]));
                bool startsWithParen = c == '(' && i + 1 < n && IsAsciiDigit(text[i + 1]);
                bool startsWithDigit = IsAsciiDigit(c);

                if (!startsWithPlus && !startsWithParen && !startsWithDigit)
                {
                    i++;
                    continue;
                }

                // Boundary check: must not immediately follow a letter, digit, or underscore.
                if (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_'))
                {
                    i++;
                    continue;
                }

                int start = i;
                if (startsWithPlus)
                    i++;

                int digitCount = 0;
                int lastDigitIndex = -1;
                int openParens = 0;

                while (i < n)
                {
                    char ch = text[i];
                    if (IsAsciiDigit(ch))
                    {
                        digitCount++;
                        lastDigitIndex = i;
                        i++;
                    }
                    else if (IsPhoneSeparator(ch))
                    {
                        // Do not consume a separator if it is not followed by more digits or '('
                        // within allowed separators.
                        if (ch == '(')
                            openParens++;
                        else if (ch == ')')
                        {
                            if (openParens == 0)
                                break;
                            openParens--;
                        }
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }

                // Trim trailing separators back to the last digit (keep matching closing paren? no, trim for clean copy).
                int end = lastDigitIndex >= start ? lastDigitIndex + 1 : start;
                if (end <= start)
                {
                    i = Math.Max(i, start + 1);
                    continue;
                }

                // If the candidate started with '(' and has a matching ')' right after the area code,
                // keep the leading '(' only if the area code closed inside the span.
                if (text[start] == '(')
                {
                    int closeIdx = text.IndexOf(')', start, end - start);
                    if (closeIdx < 0)
                    {
                        start++;
                        if (start >= end)
                            continue;
                    }
                }

                // Reject if the phone number runs straight into a letter, digit, or underscore.
                if (end < n && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
                {
                    i = Math.Max(i, end);
                    continue;
                }

                // Reject if it starts immediately after another digit/letter after any trim.
                if (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
                {
                    continue;
                }

                int minDigits = text[start] == '+' ? 9 : 10;
                const int maxDigits = 15;
                if (digitCount < minDigits || digitCount > maxDigits)
                    continue;

                if (OverlapsAny(start, end, urlRanges))
                    continue;

                string candidate = text.Substring(start, end - start).Trim();
                if (candidate.Length == 0)
                    continue;

                // Reject IPv4 addresses like 192.168.100.101.
                if (Ipv4Regex.IsMatch(candidate))
                    continue;

                // Reject strings that contain unbalanced opening parenthesis.
                if (HasUnbalancedParen(candidate))
                    continue;

                entities.Add(new SmsEntity(SmsEntityKind.Phone, candidate, start, end - start));
            }
        }

        private static bool IsAsciiDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static bool IsSpaceChar(char c)
        {
            return c == ' ' || c == '\u00A0';
        }

        private static bool IsPhoneSeparator(char c)
        {
            return c == ' ' || c == '\u00A0' || c == '-' || c == '\u2013' || c == '.' || c == '(' || c == ')';
        }

        private static bool OverlapsAny(int start, int end, List<(int Start, int End)> ranges)
        {
            foreach (var r in ranges)
            {
                if (start < r.End && end > r.Start)
                    return true;
            }
            return false;
        }

        private static bool IsFollowedByAt(string text, int index)
        {
            return index < text.Length && text[index] == '@';
        }

        private static bool HasUnbalancedParen(string s)
        {
            int depth = 0;
            foreach (char c in s)
            {
                if (c == '(')
                    depth++;
                else if (c == ')')
                {
                    depth--;
                    if (depth < 0)
                        return true;
                }
            }
            return depth != 0;
        }

        private static string TrimTrailingUrlPunctuation(string value)
        {
            int end = value.Length;
            while (end > 0)
            {
                char last = value[end - 1];
                if (Array.IndexOf(TrailingUrlPunctuation, last) < 0)
                    break;

                // Keep ')' if the URL itself has a matching '(' (e.g. Wikipedia links).
                if (last == ')')
                {
                    int open = 0;
                    int close = 0;
                    for (int k = 0; k < end; k++)
                    {
                        if (value[k] == '(') open++;
                        else if (value[k] == ')') close++;
                    }
                    if (close <= open)
                        break;
                }

                end--;
            }
            return end == value.Length ? value : value.Substring(0, end);
        }
    }
}
