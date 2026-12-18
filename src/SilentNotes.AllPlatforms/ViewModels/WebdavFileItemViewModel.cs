// Copyright © 2025 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using SilentNotes.Crypto;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace SilentNotes.ViewModels
{

    /// <summary>
    /// Item view model for a remote WebDAV file or folder.
    /// </summary>
    public class WebdavFileItemViewModel
    {
        public WebdavFileItemViewModel(WebdavFileItemModel model)
        {
            Model = model;
        }

        public WebdavFileItemModel Model { get; }

        public string Name => Model.Name;

        public bool IsDirectory => Model.IsDirectory;

        public string MetaText
        {
            get
            {
                string datePart = Model.LastModifiedUtc.HasValue
                    ? Model.LastModifiedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : string.Empty;

                if (Model.IsDirectory)
                    return string.IsNullOrEmpty(datePart) ? "Folder" : "Folder · " + datePart;

                string sizePart = FormatSize(Model.SizeBytes);
                return string.IsNullOrEmpty(datePart) ? sizePart : sizePart + " · " + datePart;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024)
                return bytes + " B";
            if (bytes < 1024 * 1024)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", bytes / 1024.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:0.00} MB", bytes / (1024.0 * 1024.0));
        }
    }
}
