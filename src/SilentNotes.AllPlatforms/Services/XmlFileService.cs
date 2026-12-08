// Copyright © 2018 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Text;
using System.Xml.Linq;
using SilentNotes.Workers;

namespace SilentNotes.Services
{
    /// <summary>
    /// Implementation of the <see cref="IXmlFileService"/> interface.
    /// </summary>
    public class XmlFileService : IXmlFileService
    {
        /// <inheritdoc/>
        public bool TryLoad(string filePath, out XDocument xml)
        {
            try
            {
                // An interrupted writing operation must be completed before reading, otherwise the
                // newest content stays in the temporary file, and its leftover ready-file would
                // block all following write operations permanently.
                TryCompletePendingWrite(filePath);
                xml = XDocument.Load(filePath);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[aNote] XmlFileService.TryLoad failed: " + ex);
                Console.Error.WriteLine("[aNote] XmlFileService.TryLoad failed: " + ex);
                xml = null;
                return false;
            }
        }

        /// <inheritdoc/>
        public bool TrySerializeAndSave(string filePath, object serializeableObject)
        {
            try
            {
                CreateFileWriter().Write(
                    filePath,
                    (xmlStream) => {
                        XmlUtils.SerializeToXmlStream(serializeableObject, xmlStream, Encoding.UTF8);
                    });
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[aNote] XmlFileService.TrySerializeAndSave failed: " + ex);
                Console.Error.WriteLine("[aNote] XmlFileService.TrySerializeAndSave failed: " + ex);
                return false;
            }
        }

        /// <inheritdoc/>
        public bool Exists(string filePath)
        {
            TryCompletePendingWrite(filePath);
            return File.Exists(filePath);
        }

        /// <summary>
        /// Completes an unfinished atomic writing operation, so a leftover ready-file cannot block
        /// the file any more. A failing recovery must not prevent reading the intact original file.
        /// </summary>
        /// <param name="filePath">The full path of the file to recover.</param>
        private static void TryCompletePendingWrite(string filePath)
        {
            try
            {
                CreateFileWriter().CompletePendingWrite(filePath);
            }
            catch (Exception)
            {
            }
        }

        private static AtomicFileWriter CreateFileWriter()
        {
            return new AtomicFileWriter
            {
                MinValidFileSize = "</silentnotes>".Length,
                // Size alone is not enough: a large file of NUL bytes would still destroy a good repo.
                ContentValidator = IsReadableXmlFile,
            };
        }

        /// <summary>
        /// Returns true when <paramref name="filePath"/> contains parseable XML without NUL bytes.
        /// Used before an atomic replace so a corrupted temp file cannot overwrite a valid original.
        /// </summary>
        private static bool IsReadableXmlFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return false;

            // Fast reject: XML 1.0 forbids NUL, and a zeroed middle of the file is a known failure mode.
            byte[] probe = File.ReadAllBytes(filePath);
            if (probe.Length == 0)
                return false;
            if (Array.IndexOf(probe, (byte)0) >= 0)
                return false;

            try
            {
                using (var stream = new MemoryStream(probe, writable: false))
                {
                    XDocument.Load(stream);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}