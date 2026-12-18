// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Finds a 4–8 digit verification code in an SMS body.
    /// </summary>
    public static class SmsOtpExtractor
    {
        private static readonly string[] Keywords =
        {
            "one-time password",
            "one time password",
            "one-time",
            "one time",
            "passcode",
            "verification",
            "security code",
            "authentication",
            "verify",
            "otp",
            "2fa",
            "code",
            "pin",
            "token",
            "password",
            "auth",
            "подтвержд",
            "пароль",
            "код",
            "пин",
        };

        /// <summary>
        /// Returns the verification code, or null when the body does not look like one.
        /// A code next to an OTP keyword wins. Otherwise a message that is only the code,
        /// or a very short message with a single code, is accepted.
        /// </summary>
        public static string TryExtract(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return null;

            List<Token> tokens = CollectTokens(body);
            if (tokens.Count == 0)
                return null;

            List<int> keywords = FindKeywordIndexes(body);
            if (keywords.Count > 0)
            {
                Token best = default;
                bool haveBest = false;
                int bestDistance = int.MaxValue;
                foreach (Token token in tokens)
                {
                    int distance = DistanceToNearest(body, token, keywords);
                    bool closer = !haveBest || distance < bestDistance - 1;
                    bool longerTie = haveBest
                        && Math.Abs(distance - bestDistance) <= 1
                        && token.Code.Length > best.Code.Length;
                    if (closer || longerTie)
                    {
                        best = token;
                        bestDistance = distance;
                        haveBest = true;
                    }
                }

                int limit = tokens.Count == 1 ? 80 : 48;
                if (haveBest && bestDistance <= limit)
                    return best.Code;
            }

            int letters = CountLetters(body);
            string allDigits = DigitsOnly(body);
            foreach (Token token in tokens)
            {
                // "123 456" or "482913", not a sentence that happens to contain one number.
                if (token.Code == allDigits && !IsLikelyYear(token.Code) && letters == 0)
                    return token.Code;
            }

            if (tokens.Count == 1 && !IsLikelyYear(tokens[0].Code) && letters <= 4 && body.Trim().Length <= 28)
                return tokens[0].Code;

            return null;
        }

        private static int CountLetters(string body)
        {
            int letters = 0;
            foreach (char c in body)
            {
                if (char.IsLetter(c))
                    letters++;
            }
            return letters;
        }

        private static List<Token> CollectTokens(string body)
        {
            var groups = new List<Token>();
            int i = 0;
            while (i < body.Length)
            {
                if (!char.IsDigit(body[i]))
                {
                    i++;
                    continue;
                }
                int start = i;
                while (i < body.Length && char.IsDigit(body[i]))
                    i++;
                groups.Add(new Token(start, i - start, body.Substring(start, i - start)));
            }

            var tokens = new List<Token>();
            foreach (Token group in groups)
            {
                if (group.Length >= 4 && group.Length <= 8 && !IsPhoneFragment(body, group.Start, group.Length))
                    tokens.Add(group);
            }

            for (int g = 0; g < groups.Count - 1; g++)
            {
                Token left = groups[g];
                Token right = groups[g + 1];
                int gapStart = left.Start + left.Length;
                int gapLength = right.Start - gapStart;
                if (gapLength != 1 || !IsSplitSeparator(body[gapStart]))
                    continue;
                int combinedLength = left.Length + right.Length;
                if (combinedLength < 4 || combinedLength > 8)
                    continue;
                if (HasDigitGroupBefore(body, left.Start) || HasDigitGroupAfter(body, right.Start + right.Length))
                    continue;
                tokens.Add(new Token(left.Start, right.Start + right.Length - left.Start, left.Code + right.Code));
            }

            return tokens;
        }

        private static List<int> FindKeywordIndexes(string body)
        {
            var hits = new List<int>();
            foreach (string keyword in Keywords)
            {
                int index = 0;
                while (index < body.Length)
                {
                    int found = body.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase);
                    if (found < 0)
                        break;
                    if (IsKeywordHit(body, found, keyword))
                        hits.Add(found);
                    index = found + Math.Max(1, keyword.Length);
                }
            }
            return hits;
        }

        private static bool IsKeywordHit(string body, int index, string keyword)
        {
            if (index > 0 && char.IsLetter(body[index - 1]))
                return false;
            bool stem = keyword == "подтвержд";
            int end = index + keyword.Length;
            if (!stem && end < body.Length && char.IsLetter(body[end]))
                return false;
            return true;
        }

        private static int DistanceToNearest(string body, Token token, List<int> keywords)
        {
            int best = int.MaxValue;
            int tokenEnd = token.Start + token.Length;
            foreach (int keyword in keywords)
            {
                int keywordEnd = keyword;
                while (keywordEnd < body.Length && char.IsLetter(body[keywordEnd]))
                    keywordEnd++;
                int distance;
                if (keywordEnd <= token.Start)
                    distance = token.Start - keywordEnd;
                else if (keyword >= tokenEnd)
                    distance = keyword - tokenEnd;
                else
                    distance = 0;
                if (distance < best)
                    best = distance;
            }
            return best;
        }

        private static bool IsPhoneFragment(string body, int start, int length)
        {
            return HasDigitGroupBefore(body, start) || HasDigitGroupAfter(body, start + length);
        }

        private static bool HasDigitGroupBefore(string body, int index)
        {
            int i = index - 1;
            if (i < 0 || !IsPhoneSeparator(body[i]))
                return false;
            while (i >= 0 && IsPhoneSeparator(body[i]))
                i--;
            return i >= 0 && char.IsDigit(body[i]);
        }

        private static bool HasDigitGroupAfter(string body, int index)
        {
            int i = index;
            if (i >= body.Length || !IsPhoneSeparator(body[i]))
                return false;
            while (i < body.Length && IsPhoneSeparator(body[i]))
                i++;
            return i < body.Length && char.IsDigit(body[i]);
        }

        private static bool IsPhoneSeparator(char c)
        {
            return c == ' ' || c == '\u00A0' || c == '-' || c == '.' || c == '(' || c == ')';
        }

        private static bool IsSplitSeparator(char c)
        {
            return c == ' ' || c == '\u00A0' || c == '-';
        }

        private static bool IsLikelyYear(string code)
        {
            if (code == null || code.Length != 4)
                return false;
            if (!int.TryParse(code, out int year))
                return false;
            return year >= 1900 && year <= 2099;
        }

        private static string DigitsOnly(string body)
        {
            var digits = new char[body.Length];
            int count = 0;
            foreach (char c in body)
            {
                if (char.IsDigit(c))
                    digits[count++] = c;
            }
            return new string(digits, 0, count);
        }

        private readonly struct Token
        {
            public Token(int start, int length, string code)
            {
                Start = start;
                Length = length;
                Code = code;
            }

            public int Start { get; }

            public int Length { get; }

            public string Code { get; }
        }
    }
}
