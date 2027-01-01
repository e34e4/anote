// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Central paths under the shared <c>anote</c> storage root (Android: <c>/sdcard/anote</c>).
    /// Release builds may place ffmpeg / yt-dlp binaries in <see cref="FfmpegDir"/> and <see cref="YtDlpDir"/>.
    /// Downloads land in <see cref="Down"/>; diagnostic log is <see cref="LogFile"/>.
    /// </summary>
    public static class AnotePaths
    {
        public const string RootFolderName = "anote";

        private static string _rootDirectory;
        private static bool _rootLogged;

        /// <summary>Resolved once; prefers writable external storage, then app-local fallback.</summary>
        public static string GetRootDirectory()
        {
            if (!string.IsNullOrEmpty(_rootDirectory))
                return _rootDirectory;

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                local = Path.GetTempPath();
            string appLocalRoot = Path.Combine(local, RootFolderName);

            foreach (string candidate in new[]
                     {
                         Path.Combine("/sdcard", RootFolderName),
                         Path.Combine("/storage", "emulated", "0", RootFolderName),
                         appLocalRoot,
                     })
            {
                if (IsWritableDirectory(candidate))
                {
                    _rootDirectory = candidate;
                    LogRootOnce(candidate, appLocalRoot);
                    return _rootDirectory;
                }
            }

            try
            {
                Directory.CreateDirectory(appLocalRoot);
            }
            catch (Exception)
            {
            }

            _rootDirectory = appLocalRoot;
            LogRootOnce(appLocalRoot, appLocalRoot);
            return _rootDirectory;
        }

        private static void LogRootOnce(string chosen, string appLocalRoot)
        {
            if (_rootLogged)
                return;
            _rootLogged = true;
            try
            {
                if (string.Equals(chosen, appLocalRoot, StringComparison.Ordinal))
                    AnoteFileLog.Warn("Storage", "Using app-local root (public /sdcard/anote not writable): " + chosen);
                else
                    AnoteFileLog.Info("Storage", "Root directory: " + chosen);
            }
            catch (Exception)
            {
            }
        }

        public static string Down => Path.Combine(GetRootDirectory(), "down");

        /// <summary>
        /// Gets the app-private, no-backup directory used for encrypted secrets and private
        /// conversations. On Android this is inside <c>Context.NoBackupFilesDir</c>.
        /// </summary>
        public static string GetPrivateSecretRootDirectory()
        {
#if ANDROID
            try
            {
                string noBackup = global::Android.App.Application.Context?.NoBackupFilesDir?.AbsolutePath;
                if (!string.IsNullOrWhiteSpace(noBackup))
                    return Path.Combine(noBackup, "anote_secrets");
            }
            catch (Exception)
            {
            }
#endif
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.GetTempPath();
            return Path.Combine(local, "anote-secrets");
        }

        /// <summary>
        /// Enumerates legacy anote storage roots which may still contain plaintext secrets, in
        /// priority order (current root first).
        /// </summary>
        public static IReadOnlyList<string> GetLegacyAnoteRootDirectories()
        {
            var candidates = new List<string>();
            try
            {
                candidates.Add(GetRootDirectory());
            }
            catch (Exception)
            {
            }

            candidates.Add(Path.Combine("/sdcard", RootFolderName));
            candidates.Add(Path.Combine("/storage", "emulated", "0", RootFolderName));

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
                candidates.Add(Path.Combine(local, RootFolderName));

#if ANDROID
            try
            {
                string filesDir = global::Android.App.Application.Context?.FilesDir?.AbsolutePath;
                if (!string.IsNullOrWhiteSpace(filesDir))
                    candidates.Add(Path.Combine(filesDir, RootFolderName));
            }
            catch (Exception)
            {
            }
#endif
            return DistinctPaths(candidates);
        }

        /// <summary>
        /// Enumerates legacy Abro roots which may still contain plaintext AI keys, proxy
        /// credentials or cookie dumps.
        /// </summary>
        public static IReadOnlyList<string> GetLegacyAbroRootDirectories()
        {
            var candidates = new List<string>();
            foreach (string anoteRoot in GetLegacyAnoteRootDirectories())
                candidates.Add(Path.Combine(anoteRoot, "abro"));

            // Older Abro builds used /sdcard/abro directly, before the anote/ root existed.
            candidates.Add(Path.Combine("/sdcard", "abro"));
            candidates.Add(Path.Combine("/storage", "emulated", "0", "abro"));
            return DistinctPaths(candidates);
        }

        private static IReadOnlyList<string> DistinctPaths(IEnumerable<string> paths)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                string trimmed = path.Trim();
                if (seen.Add(trimmed))
                    result.Add(trimmed);
            }
            return result;
        }

        public static string Pic => Path.Combine(GetRootDirectory(), "pic");

        public static string Tg => Path.Combine(GetRootDirectory(), "tg");

        public static string Abro => Path.Combine(GetRootDirectory(), "abro");

        /// <summary>
        /// Legacy File-tab workspace (<c>/sdcard/anote/file</c>). OAuth secrets are now kept in
        /// encrypted app-private storage.
        /// </summary>
        public static string FileDir => Path.Combine(GetRootDirectory(), "file");

        public static string FfmpegDir => Path.Combine(GetRootDirectory(), "ffmpeg");

        public static string YtDlpDir => Path.Combine(GetRootDirectory(), "yt-dlp");

        /// <summary>Legacy log directory (<c>/sdcard/anote/log</c>); prefer <see cref="LogFile"/>.</summary>
        public static string LogDir => Path.Combine(GetRootDirectory(), "log");

        /// <summary>Unified app log file (<c>/sdcard/anote/anote.log</c>).</summary>
        public static string LogFile => Path.Combine(GetRootDirectory(), "anote.log");

        /// <summary>Persistent list of error signatures already reported by email.</summary>
        public static string SentErrorsFile => Path.Combine(GetRootDirectory(), "anote_sent_errors.txt");

        /// <summary>Creates standard anote subfolders if missing; returns <see cref="GetRootDirectory"/>.</summary>
        public static string EnsureDirectories()
        {
            string root = GetRootDirectory();
            foreach (string dir in new[] { Down, Pic, Tg, Abro, FileDir, FfmpegDir, YtDlpDir })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch (Exception)
                {
                }
            }

            return root;
        }

        /// <summary>Finds ffmpeg or libffmpeg under <see cref="FfmpegDir"/>, or null.</summary>
        public static string ResolveFfmpegBinary()
        {
            return ResolveBinaryInDir(FfmpegDir, "ffmpeg", "ffmpeg.exe", "libffmpeg.so", "libffmpeg");
        }

        /// <summary>Finds yt-dlp under <see cref="YtDlpDir"/>, or null.</summary>
        public static string ResolveYtDlpBinary()
        {
            return ResolveBinaryInDir(YtDlpDir, "yt-dlp", "yt-dlp.exe");
        }

        private static string ResolveBinaryInDir(string directory, params string[] names)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return null;

            foreach (string name in names)
            {
                string path = Path.Combine(directory, name);
                if (File.Exists(path))
                    return path;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    string fileName = Path.GetFileName(file);
                    foreach (string name in names)
                    {
                        if (fileName.Equals(name, StringComparison.OrdinalIgnoreCase)
                            || fileName.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase))
                            return file;
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private static bool IsWritableDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            try
            {
                Directory.CreateDirectory(path);
                string probe = Path.Combine(path, ".probe");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
