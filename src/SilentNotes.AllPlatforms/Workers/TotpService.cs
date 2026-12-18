// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;

namespace SilentNotes.Workers
{
    /// <summary>
    /// RFC 6238 TOTP generator (HMAC-SHA1, default 30s / 6 digits).
    /// </summary>
    public static class TotpService
    {
        /// <summary>
        /// Parses a raw Base32 secret or an otpauth:// URI into secret + parameters.
        /// </summary>
        public static bool TryParseSecret(
            string secretOrUri,
            out byte[] secret,
            out int period,
            out int digits)
        {
            secret = null;
            period = 30;
            digits = 6;
            if (!TryParseOtpAuth(secretOrUri, out OtpAuthParseResult parsed))
                return false;
            secret = parsed.Key;
            period = parsed.Period;
            digits = parsed.Digits;
            return true;
        }

        /// <summary>
        /// Parses a raw Base32 secret or an otpauth://totp URI, including issuer, account and algorithm.
        /// </summary>
        public static bool TryParseOtpAuth(string secretOrUri, out OtpAuthParseResult result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(secretOrUri))
                return false;

            string trimmed = secretOrUri.Trim();
            var parsed = new OtpAuthParseResult
            {
                Period = 30,
                Digits = 6,
                Algorithm = "SHA1",
            };

            string secretText = trimmed;
            if (trimmed.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri))
                    return false;
                if (!string.Equals(uri.Host, "totp", StringComparison.OrdinalIgnoreCase))
                    return false;

                parsed.IsOtpAuthUri = true;
                Dictionary<string, string> query = ParseQuery(uri.Query);
                query.TryGetValue("secret", out secretText);
                if (query.TryGetValue("period", out string periodText) &&
                    int.TryParse(periodText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p > 0)
                    parsed.Period = p;
                if (query.TryGetValue("digits", out string digitsText) &&
                    int.TryParse(digitsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) && d > 0)
                    parsed.Digits = d;
                if (query.TryGetValue("algorithm", out string algorithmText))
                    parsed.Algorithm = NormalizeAlgorithm(algorithmText);

                ReadLabel(uri, query, parsed);
            }

            secretText = NormalizeSecretText(secretText);
            if (string.IsNullOrEmpty(secretText))
                return false;

            try
            {
                byte[] key = Base32Decode(secretText);
                if (key == null || key.Length == 0)
                    return false;
                parsed.SecretText = secretText;
                parsed.Key = key;
                result = parsed;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Secret text to store: raw Base32 when the parameters are the defaults, otherwise an otpauth URI
        /// so period, digits and algorithm survive.
        /// </summary>
        public static string ToStoredSecret(OtpAuthParseResult parsed)
        {
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.SecretText))
                return null;

            string secret = NormalizeSecretText(parsed.SecretText);
            if (string.IsNullOrEmpty(secret))
                return null;

            int period = parsed.Period > 0 ? parsed.Period : 30;
            int digits = parsed.Digits > 0 ? parsed.Digits : 6;
            string algorithm = string.IsNullOrWhiteSpace(parsed.Algorithm) ? "SHA1" : parsed.Algorithm.Trim();
            bool sha1 = string.Equals(algorithm, "SHA1", StringComparison.OrdinalIgnoreCase);
            if (sha1 && period == 30 && digits == 6)
                return secret;

            string issuer = parsed.Issuer?.Trim();
            string account = parsed.Account?.Trim();
            string label;
            if (!string.IsNullOrEmpty(issuer) && !string.IsNullOrEmpty(account))
                label = issuer + ":" + account;
            else if (!string.IsNullOrEmpty(issuer))
                label = issuer;
            else if (!string.IsNullOrEmpty(account))
                label = account;
            else
                label = "totp";

            var builder = new System.Text.StringBuilder();
            builder.Append("otpauth://totp/");
            builder.Append(Uri.EscapeDataString(label));
            builder.Append("?secret=");
            builder.Append(Uri.EscapeDataString(secret));
            if (!string.IsNullOrEmpty(issuer))
            {
                builder.Append("&issuer=");
                builder.Append(Uri.EscapeDataString(issuer));
            }
            if (!sha1)
            {
                builder.Append("&algorithm=");
                builder.Append(Uri.EscapeDataString(algorithm));
            }
            if (digits != 6)
            {
                builder.Append("&digits=");
                builder.Append(digits.ToString(CultureInfo.InvariantCulture));
            }
            if (period != 30)
            {
                builder.Append("&period=");
                builder.Append(period.ToString(CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        /// <summary>
        /// Generates the current TOTP code for the given secret parameters.
        /// </summary>
        public static string GenerateCode(byte[] secret, int period, int digits, DateTime utcNow, string algorithm = null)
        {
            if (secret == null || secret.Length == 0)
                return null;
            if (period <= 0)
                period = 30;
            if (digits <= 0)
                digits = 6;

            long timestep = (long)Math.Floor((utcNow - DateTime.UnixEpoch).TotalSeconds / period);
            byte[] counter = BitConverter.GetBytes(timestep);
            if (BitConverter.IsLittleEndian)
                Array.Reverse(counter);

            using (HMAC hmac = CreateHmac(algorithm, secret))
            {
                byte[] hash = hmac.ComputeHash(counter);
                int offset = hash[hash.Length - 1] & 0x0F;
                int binary =
                    ((hash[offset] & 0x7F) << 24) |
                    ((hash[offset + 1] & 0xFF) << 16) |
                    ((hash[offset + 2] & 0xFF) << 8) |
                    (hash[offset + 3] & 0xFF);
                int otp = binary % (int)Math.Pow(10, digits);
                return otp.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
            }
        }

        /// <summary>
        /// Generates a code from a stored secret string (Base32 or otpauth URI).
        /// </summary>
        public static string GenerateCode(string secretOrUri, int period, int digits, DateTime utcNow)
        {
            if (!TryParseOtpAuth(secretOrUri, out OtpAuthParseResult parsed))
                return null;
            if (period <= 0)
                period = parsed.Period;
            if (digits <= 0)
                digits = parsed.Digits;
            return GenerateCode(parsed.Key, period, digits, utcNow, parsed.Algorithm);
        }

        /// <summary>
        /// Seconds remaining in the current TOTP period.
        /// </summary>
        public static int SecondsRemaining(int period, DateTime utcNow)
        {
            if (period <= 0)
                period = 30;
            int elapsed = (int)((utcNow - DateTime.UnixEpoch).TotalSeconds % period);
            return period - elapsed;
        }

        private static void ReadLabel(Uri uri, Dictionary<string, string> query, OtpAuthParseResult parsed)
        {
            string path = Uri.UnescapeDataString(uri.AbsolutePath ?? string.Empty).Trim().Trim('/');
            string issuer = null;
            string account = path;
            int colon = path.IndexOf(':');
            if (colon > 0)
            {
                issuer = path.Substring(0, colon);
                account = path.Substring(colon + 1);
            }
            if (query.TryGetValue("issuer", out string queryIssuer) && !string.IsNullOrWhiteSpace(queryIssuer))
                issuer = queryIssuer.Trim();
            parsed.Issuer = string.IsNullOrWhiteSpace(issuer) ? null : issuer.Trim();
            parsed.Account = string.IsNullOrWhiteSpace(account) ? null : account.Trim();
        }

        private static string NormalizeAlgorithm(string algorithm)
        {
            if (string.IsNullOrWhiteSpace(algorithm))
                return "SHA1";
            string compact = algorithm.Replace("-", string.Empty).Trim().ToUpperInvariant();
            if (compact == "SHA256")
                return "SHA256";
            if (compact == "SHA512")
                return "SHA512";
            if (compact == "SHA1")
                return "SHA1";
            return algorithm.Trim();
        }

        private static string NormalizeSecretText(string secret)
        {
            if (string.IsNullOrWhiteSpace(secret))
                return null;
            string cleaned = secret.Trim().Replace(" ", string.Empty).Replace("-", string.Empty).TrimEnd('=').ToUpperInvariant();
            return cleaned.Length == 0 ? null : cleaned;
        }

        private static HMAC CreateHmac(string algorithm, byte[] key)
        {
            if (string.Equals(algorithm, "SHA256", StringComparison.OrdinalIgnoreCase))
                return new HMACSHA256(key);
            if (string.Equals(algorithm, "SHA512", StringComparison.OrdinalIgnoreCase))
                return new HMACSHA512(key);
            return new HMACSHA1(key);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query))
                return result;
            string trimmed = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
            foreach (string pair in trimmed.Split('&'))
            {
                if (string.IsNullOrEmpty(pair))
                    continue;
                int eq = pair.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = Uri.UnescapeDataString(pair.Substring(0, eq));
                string value = Uri.UnescapeDataString(pair.Substring(eq + 1));
                result[key] = value;
            }
            return result;
        }

        private static byte[] Base32Decode(string input)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            string cleaned = input.Trim().Replace(" ", string.Empty).Replace("-", string.Empty).ToUpperInvariant();
            if (cleaned.EndsWith("=", StringComparison.Ordinal))
                cleaned = cleaned.TrimEnd('=');

            var output = new byte[cleaned.Length * 5 / 8];
            int bitBuffer = 0;
            int bitsInBuffer = 0;
            int index = 0;

            foreach (char c in cleaned)
            {
                int value = alphabet.IndexOf(c);
                if (value < 0)
                    throw new FormatException("Invalid Base32 character.");
                bitBuffer = (bitBuffer << 5) | value;
                bitsInBuffer += 5;
                if (bitsInBuffer >= 8)
                {
                    bitsInBuffer -= 8;
                    output[index++] = (byte)((bitBuffer >> bitsInBuffer) & 0xFF);
                }
            }

            if (index != output.Length)
                Array.Resize(ref output, index);
            return output;
        }
    }

    /// <summary>
    /// Issuer, account and TOTP parameters parsed from a Base32 secret or an otpauth:// URI.
    /// </summary>
    public sealed class OtpAuthParseResult
    {
        /// <summary>Gets or sets the normalized Base32 secret.</summary>
        public string SecretText { get; set; }

        /// <summary>Gets or sets the decoded secret key.</summary>
        public byte[] Key { get; set; }

        /// <summary>Gets or sets the period in seconds.</summary>
        public int Period { get; set; }

        /// <summary>Gets or sets the number of digits.</summary>
        public int Digits { get; set; }

        /// <summary>Gets or sets the HMAC algorithm name (SHA1, SHA256, SHA512, or the original text).</summary>
        public string Algorithm { get; set; }

        /// <summary>Gets or sets the issuer from the label or the issuer query parameter.</summary>
        public string Issuer { get; set; }

        /// <summary>Gets or sets the account name from the label.</summary>
        public string Account { get; set; }

        /// <summary>Gets or sets a value indicating whether the input was an otpauth URI.</summary>
        public bool IsOtpAuthUri { get; set; }
    }
}
