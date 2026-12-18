// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Text;

namespace SilentNotes.Services
{
    /// <summary>
    /// On-disk catalog of biometric wraps. The ciphertext is already protected by a hardware
    /// key; this format only records which key and which IV belong to each slot.
    /// </summary>
    public sealed class BiometricSlotCatalog
    {
        /// <summary>File header. Bump it when the layout changes.</summary>
        public const string FileFormatVersion = "v1";

        /// <summary>Key mode: every use is bound to a <c>BiometricPrompt</c> crypto object.</summary>
        public const string ModePerUse = "peruse";

        /// <summary>Key mode: a successful biometric prompt unlocks the key for a few seconds.</summary>
        public const string ModeTimed = "timed";

        private readonly Dictionary<string, BiometricSlotRecord> _slots;

        /// <summary>
        /// Initializes a new instance of the <see cref="BiometricSlotCatalog"/> class.
        /// </summary>
        public BiometricSlotCatalog(string mode, string alias)
        {
            if (!IsSafeToken(mode))
                throw new ArgumentException("Invalid biometric key mode.", nameof(mode));
            if (!IsSafeToken(alias))
                throw new ArgumentException("Invalid biometric key alias.", nameof(alias));
            Mode = mode;
            Alias = alias;
            _slots = new Dictionary<string, BiometricSlotRecord>(StringComparer.Ordinal);
        }

        /// <summary>Gets the keystore key mode (<see cref="ModePerUse"/> or <see cref="ModeTimed"/>).</summary>
        public string Mode { get; private set; }

        /// <summary>Gets the Android keystore alias that encrypts every slot.</summary>
        public string Alias { get; private set; }

        /// <summary>Gets the number of stored slots.</summary>
        public int Count
        {
            get { return _slots.Count; }
        }

        /// <summary>Gets a value indicating whether <paramref name="slotId"/> has a wrap.</summary>
        public bool Has(string slotId)
        {
            return IsSafeToken(slotId) && _slots.ContainsKey(slotId);
        }

        /// <summary>Replaces the key identity and drops every slot encrypted by the previous key.</summary>
        public void SwitchKey(string mode, string alias)
        {
            if (!IsSafeToken(mode))
                throw new ArgumentException("Invalid biometric key mode.", nameof(mode));
            if (!IsSafeToken(alias))
                throw new ArgumentException("Invalid biometric key alias.", nameof(alias));
            Mode = mode;
            Alias = alias;
            _slots.Clear();
        }

        /// <summary>Stores a copy of the IV and ciphertext for <paramref name="slotId"/>.</summary>
        public void Set(string slotId, byte[] iv, byte[] ciphertext)
        {
            if (!IsSafeToken(slotId))
                throw new ArgumentException("Invalid biometric slot id.", nameof(slotId));
            if (iv == null || iv.Length == 0)
                throw new ArgumentException("IV is required.", nameof(iv));
            if (ciphertext == null || ciphertext.Length == 0)
                throw new ArgumentException("Ciphertext is required.", nameof(ciphertext));
            _slots[slotId] = new BiometricSlotRecord(Copy(iv), Copy(ciphertext));
        }

        /// <summary>Reads the wrap for <paramref name="slotId"/>.</summary>
        public bool TryGet(string slotId, out BiometricSlotRecord record)
        {
            record = null;
            if (!IsSafeToken(slotId))
                return false;
            return _slots.TryGetValue(slotId, out record);
        }

        /// <summary>Removes one slot.</summary>
        public void Remove(string slotId)
        {
            if (IsSafeToken(slotId))
                _slots.Remove(slotId);
        }

        /// <summary>Writes the catalog as UTF-8 text.</summary>
        public string Serialize()
        {
            var builder = new StringBuilder();
            builder.Append(FileFormatVersion).Append('\n');
            builder.Append(Mode).Append('\n');
            builder.Append(Alias).Append('\n');
            var ids = new List<string>(_slots.Keys);
            ids.Sort(StringComparer.Ordinal);
            foreach (string slotId in ids)
            {
                BiometricSlotRecord record = _slots[slotId];
                builder.Append("slot ").Append(slotId).Append('\n');
                builder.Append(Convert.ToBase64String(record.Iv)).Append('\n');
                builder.Append(Convert.ToBase64String(record.Ciphertext)).Append('\n');
            }
            return builder.ToString();
        }

        /// <summary>Parses text produced by <see cref="Serialize"/>.</summary>
        public static bool TryParse(string text, out BiometricSlotCatalog catalog)
        {
            catalog = null;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            int count = lines.Length;
            if (count > 0 && lines[count - 1].Length == 0)
                count--;
            if (count < 3 || lines[0] != FileFormatVersion)
                return false;
            if (!IsSafeToken(lines[1]) || !IsSafeToken(lines[2]))
                return false;

            BiometricSlotCatalog parsed;
            try
            {
                parsed = new BiometricSlotCatalog(lines[1], lines[2]);
            }
            catch (ArgumentException)
            {
                return false;
            }

            int index = 3;
            while (index < count)
            {
                if (index + 2 >= count)
                    return false;
                const string prefix = "slot ";
                if (!lines[index].StartsWith(prefix, StringComparison.Ordinal))
                    return false;
                string slotId = lines[index].Substring(prefix.Length);
                if (!IsSafeToken(slotId))
                    return false;
                byte[] iv;
                byte[] ciphertext;
                try
                {
                    iv = Convert.FromBase64String(lines[index + 1]);
                    ciphertext = Convert.FromBase64String(lines[index + 2]);
                }
                catch (FormatException)
                {
                    return false;
                }
                if (iv.Length == 0 || ciphertext.Length == 0)
                    return false;
                parsed.Set(slotId, iv, ciphertext);
                index += 3;
            }

            catalog = parsed;
            return true;
        }

        private static bool IsSafeToken(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 64)
                return false;
            foreach (char character in value)
            {
                bool ok = (character >= 'a' && character <= 'z') ||
                    (character >= 'A' && character <= 'Z') ||
                    (character >= '0' && character <= '9') ||
                    character == '.' || character == '_' || character == ':' || character == '-';
                if (!ok)
                    return false;
            }
            return true;
        }

        private static byte[] Copy(byte[] value)
        {
            var copy = new byte[value.Length];
            Buffer.BlockCopy(value, 0, copy, 0, value.Length);
            return copy;
        }
    }

    /// <summary>IV and ciphertext of one biometric wrap.</summary>
    public sealed class BiometricSlotRecord
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="BiometricSlotRecord"/> class.
        /// </summary>
        public BiometricSlotRecord(byte[] iv, byte[] ciphertext)
        {
            Iv = iv;
            Ciphertext = ciphertext;
        }

        /// <summary>Gets the AES-GCM IV.</summary>
        public byte[] Iv { get; }

        /// <summary>Gets the AES-GCM ciphertext.</summary>
        public byte[] Ciphertext { get; }
    }
}
