// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.Hardware;
using Android.Hardware.Camera2;
using Android.OS;
using Android.OS.Storage;
using Android.Provider;
using Android.Telephony;
using Java.Util;
using SilentNotes.Models;
using SilentNotes.Services;
using SilentNotes.Workers;
using InetAddress = Java.Net.InetAddress;
using NetNetworkInterface = System.Net.NetworkInformation.NetworkInterface;
using AConnectivityManager = global::Android.Net.ConnectivityManager;
using ALinkAddress = global::Android.Net.LinkAddress;
using ALinkProperties = global::Android.Net.LinkProperties;
using ANetwork = global::Android.Net.Network;
using ANetworkCapabilities = global::Android.Net.NetworkCapabilities;
using ANetworkStats = global::Android.App.Usage.NetworkStats;
using ANetworkStatsManager = global::Android.App.Usage.NetworkStatsManager;
using AProxyInfo = global::Android.Net.ProxyInfo;
using ATransportType = global::Android.Net.TransportType;
using AUri = global::Android.Net.Uri;
using AWifiInfo = global::Android.Net.Wifi.WifiInfo;
using AWifiManager = global::Android.Net.Wifi.WifiManager;
using BatteryStatus = global::Android.OS.BatteryStatus;
using ConnectivityType = global::Android.Net.ConnectivityType;
using Debug = global::Android.OS.Debug;
using Process = global::Android.OS.Process;
using SysEnvironment = System.Environment;
using ThermalStatus = global::Android.OS.ThermalStatus;

namespace SilentNotes.Platforms.Services
{
    internal partial class SystemInfoService
    {

        /// <inheritdoc/>
        public Task<SystemLiveCounters> GetLiveCountersAsync()
        {
            return Task.Run(() =>
            {
                var counters = new SystemLiveCounters();
                try
                {
                    counters.CpuLoadPercent = ReadCpuLoadPercent();
                    counters.CpuTemperatureCelsius = ReadCpuTemperatureCelsius();
                    counters.FreeMemoryBytes = ReadFreeMemoryBytes();
                    counters.CpuFrequencyMhz = ReadCpuFrequencyMhz();
                }
                catch (Exception ex)
                {
                    counters.Notes = ex.Message;
                }
                return counters;
            });
        }

        /// <inheritdoc/>
        public Task<SystemActionResult> SetNetworkOutboundLoggingAsync(bool enabled)
        {
            return Task.Run(() =>
            {
                if (!TryEnsureRoot(out string rootError))
                    return SystemActionResult.Fail(rootError);

                if (enabled)
                {
                    bool iptablesLogOk = TryAddIptablesLogRule(out string iptablesDetail);
                    bool nflogOk = TryAddIptablesRule(IptablesNflogRule);
                    bool monitorOk = StartConnectionMonitor(out string monitorError);

                    if (!iptablesLogOk && !monitorOk)
                    {
                        return SystemActionResult.Fail(
                            "Could not enable logging. " +
                            (iptablesDetail ?? string.Empty) + " " +
                            (monitorError ?? string.Empty));
                    }

                    SetNetLogPref(true);
                    if (iptablesLogOk)
                        return SystemActionResult.Ok("Outbound logging enabled (iptables LOG → dmesg).");
                    if (monitorOk)
                        return SystemActionResult.Ok(
                            "Kernel has no iptables LOG target" +
                            (nflogOk ? " (NFLOG ok)" : string.Empty) +
                            ". Using ss connection monitor instead. Grant stayed; Refresh reads the log file.");
                    return SystemActionResult.Ok("Outbound logging flag set.");
                }

                StopConnectionMonitor();
                TryDeleteIptablesRule(IptablesLogRuleState);
                TryDeleteIptablesRule(IptablesLogRuleConntrack);
                TryDeleteIptablesRule(IptablesNflogRule);
                SetNetLogPref(false);
                return SystemActionResult.Ok("Outbound logging disabled.");
            });
        }

        /// <inheritdoc/>
        public Task<bool> IsNetworkOutboundLoggingEnabledAsync()
        {
            return Task.Run(() =>
            {
                try
                {
                    ISharedPreferences prefs = _appContext.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                    return prefs.GetBoolean(PrefNetLogEnabled, false);
                }
                catch
                {
                    return false;
                }
            });
        }

        /// <inheritdoc/>
        public Task<SystemNetworkLogEntry[]> GetNetworkOutboundLogsAsync(int maxCount = 200)
        {
            return Task.Run(() =>
            {
                if (maxCount <= 0)
                    maxCount = 200;

                var list = new List<SystemNetworkLogEntry>();
                var seen = new HashSet<string>(StringComparer.Ordinal);

                void AddLines(string output)
                {
                    if (string.IsNullOrWhiteSpace(output))
                        return;
                    foreach (string line in output.Split('\n'))
                    {
                        string trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed))
                            continue;
                        if (!trimmed.Contains("NET_OUT", StringComparison.Ordinal))
                            trimmed = "NET_OUT: " + trimmed;
                        if (!seen.Add(trimmed))
                            continue;
                        list.Add(ParseNetworkLogLine(trimmed));
                    }
                }

                // Prefer file written by the ss monitor (works when iptables LOG is missing).
                AddLines(RunSuCommand("tail -n " + maxCount.ToString(CultureInfo.InvariantCulture) + " " + NetOutLogFile + " 2>/dev/null"));

                // Live snapshot so Refresh always shows something while logging is enabled.
                AddLines(CaptureSsSnapshotAsNetOut());

                // Classic dmesg path when kernel LOG target works.
                string dmesg = RunSuCommand("dmesg 2>/dev/null | grep \"NET_OUT\" | tail -n " + maxCount.ToString(CultureInfo.InvariantCulture));
                if (dmesg == null)
                    dmesg = RunShellCommand("dmesg 2>/dev/null | grep \"NET_OUT\" | tail -n " + maxCount.ToString(CultureInfo.InvariantCulture));
                AddLines(dmesg);

                if (list.Count > maxCount)
                    return list.Skip(list.Count - maxCount).ToArray();
                return list.ToArray();
            });
        }

        /// <inheritdoc/>
        public Task<SystemSavedIpEntry[]> GetSavedIpsAsync()
        {
            return Task.Run(() => LoadSavedIps().ToArray());
        }

        /// <inheritdoc/>
        public Task<SystemSavedIpEntry> SaveIpFromLogAsync(SystemNetworkLogEntry entry)
        {
            return Task.Run(() =>
            {
                if (entry == null)
                    return null;
                string ip = entry.DestinationIp;
                if (string.IsNullOrWhiteSpace(ip))
                    ip = entry.SourceIp;
                if (string.IsNullOrWhiteSpace(ip))
                    return null;

                List<SystemSavedIpEntry> saved = LoadSavedIps();
                SystemSavedIpEntry existing = saved.FirstOrDefault(s =>
                    string.Equals(s.IpAddress, ip, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.RawLog ?? string.Empty, entry.Raw ?? string.Empty, StringComparison.Ordinal));
                if (existing != null)
                    return existing;

                string package = entry.ProcessName;
                if (entry.Uid.HasValue)
                {
                    try
                    {
                        string[] pkgs = _appContext.Context.PackageManager.GetPackagesForUid(entry.Uid.Value);
                        if (pkgs != null && pkgs.Length > 0)
                            package = pkgs[0];
                    }
                    catch
                    {
                        // ignored
                    }
                }

                var item = new SystemSavedIpEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    IpAddress = ip,
                    Uid = entry.Uid,
                    PackageName = package,
                    RawLog = entry.Raw,
                    SavedUtc = DateTime.UtcNow,
                    IsResolved = false,
                };
                saved.Insert(0, item);
                PersistSavedIps(saved);
                return item;
            });
        }

        /// <inheritdoc/>
        public Task RemoveSavedIpAsync(string id)
        {
            return Task.Run(() =>
            {
                if (string.IsNullOrEmpty(id))
                    return;
                List<SystemSavedIpEntry> saved = LoadSavedIps();
                int removed = saved.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal));
                if (removed > 0)
                    PersistSavedIps(saved);
            });
        }

        /// <inheritdoc/>
        public async Task<int> ResolveSavedIpsAsync()
        {
            List<SystemSavedIpEntry> saved = await Task.Run(LoadSavedIps).ConfigureAwait(false);
            int resolved = 0;
            foreach (SystemSavedIpEntry entry in saved)
            {
                if (entry == null || entry.IsResolved || string.IsNullOrWhiteSpace(entry.IpAddress))
                    continue;
                try
                {
                    IPHostEntry host = await Dns.GetHostEntryAsync(entry.IpAddress).ConfigureAwait(false);
                    if (host != null && !string.IsNullOrWhiteSpace(host.HostName))
                    {
                        entry.Hostname = host.HostName;
                        entry.IsResolved = true;
                        resolved++;
                    }
                }
                catch
                {
                    // leave unresolved
                }
            }
            if (resolved > 0)
                await Task.Run(() => PersistSavedIps(saved)).ConfigureAwait(false);
            return resolved;
        }

        /// <inheritdoc/>
        public Task<SystemLogcatSnapshot> CaptureLogcatAsync()
        {
            return Task.Run(() =>
            {
                var snapshot = new SystemLogcatSnapshot();
                try
                {
                    Context context = _appContext.Context;
                    string filePath = ResolveLogcatDumpPath(context);
                    snapshot.FilePath = filePath;

                    // Dump buffer: prefer plain logcat (works for app-visible lines), then su for fuller buffer.
                    string dump = RunShellCommand("logcat -d -v threadtime 2>/dev/null");
                    if (string.IsNullOrWhiteSpace(dump))
                        dump = RunSuCommand("logcat -d -v threadtime 2>/dev/null");

                    if (string.IsNullOrWhiteSpace(dump))
                    {
                        snapshot.Notes = "logcat returned no lines (permission denied or empty buffer).";
                        File.WriteAllText(filePath, string.Empty);
                        return snapshot;
                    }

                    File.WriteAllText(filePath, dump);
                    foreach (string rawLine in dump.Split('\n'))
                    {
                        string line = rawLine?.TrimEnd('\r');
                        if (string.IsNullOrWhiteSpace(line))
                            continue;
                        snapshot.Lines.Add(ParseLogcatLine(line));
                    }

                    snapshot.Notes = snapshot.Lines.Count.ToString(CultureInfo.InvariantCulture) + " lines → " + filePath;
                }
                catch (Exception ex)
                {
                    snapshot.Notes = ex.Message;
                    global::Android.Util.Log.Warn(LogTag, "logcat capture failed: " + ex);
                }

                return snapshot;
            });
        }

        /// <summary>
        /// Prefers <see cref="AnotePaths.Abro"/>/logcat when writable; falls back to app storage.
        /// </summary>
        private static string ResolveLogcatDumpPath(Context context)
        {
            string preferredDir = Path.Combine(AnotePaths.Abro, "logcat");

            if (TryEnsureWritableDirectory(preferredDir))
                return Path.Combine(preferredDir, "logcat_buffer.txt");

            string fallbackDir = Path.Combine(context.FilesDir.AbsolutePath, "system");
            Directory.CreateDirectory(fallbackDir);
            return Path.Combine(fallbackDir, "logcat_buffer.txt");
        }

        private static bool TryEnsureWritableDirectory(string path)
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
            catch
            {
                return false;
            }
        }

        private static SystemLogcatLine ParseLogcatLine(string line)
        {
            var entry = new SystemLogcatLine
            {
                Raw = line,
                Level = SystemLogcatLevels.Unknown,
                Message = line,
            };

            // threadtime: 01-02 03:04:05.678  1234  5678 W Tag: message
            // Or brief: W/Tag( 1234): message
            try
            {
                if (line.Length >= 31 && char.IsDigit(line[0]) && line[2] == '-')
                {
                    // MM-dd HH:mm:ss.mmm
                    int pidStart = 18;
                    while (pidStart < line.Length && line[pidStart] == ' ')
                        pidStart++;
                    int levelIndex = -1;
                    for (int i = pidStart; i < line.Length - 1; i++)
                    {
                        if (line[i] == ' '
                            && "VDIWEFS".IndexOf(line[i + 1]) >= 0
                            && (i + 2 >= line.Length || line[i + 2] == ' '))
                        {
                            levelIndex = i + 1;
                            break;
                        }
                    }

                    if (levelIndex > 0)
                    {
                        entry.Timestamp = line.Substring(0, Math.Min(18, line.Length)).Trim();
                        entry.Level = line[levelIndex].ToString();
                        string rest = line.Substring(levelIndex + 1).TrimStart();
                        int colon = rest.IndexOf(':');
                        if (colon > 0)
                        {
                            entry.Tag = rest.Substring(0, colon).Trim();
                            entry.Message = rest.Substring(colon + 1).TrimStart();
                        }
                        else
                        {
                            entry.Message = rest;
                        }
                        return entry;
                    }
                }

                int slash = line.IndexOf('/');
                if (slash == 1 && "VDIWEFS".IndexOf(line[0]) >= 0)
                {
                    entry.Level = line[0].ToString();
                    int colon = line.IndexOf(':', slash);
                    if (colon > slash)
                    {
                        string tagPart = line.Substring(slash + 1, colon - slash - 1);
                        int paren = tagPart.IndexOf('(');
                        entry.Tag = (paren > 0 ? tagPart.Substring(0, paren) : tagPart).Trim();
                        entry.Message = line.Substring(colon + 1).TrimStart();
                    }
                }
            }
            catch
            {
            }

            return entry;
        }

        private double? ReadCpuLoadPercent()
        {
            lock (_cpuSampleLock)
            {
                // Prefer /proc/loadavg — always available as a single sample (no empty first poll).
                double? loadAvg = ReadLoadAveragePercent();
                if (loadAvg.HasValue)
                    return loadAvg;

                // Fallback: dual-sample /proc/stat (needs ~200ms).
                if (!TryReadCpuTimes(out long idle1, out long total1))
                    return null;

                try { System.Threading.Thread.Sleep(220); }
                catch { /* ignored */ }

                if (!TryReadCpuTimes(out long idle2, out long total2))
                    return null;

                long totalDelta = total2 - total1;
                long idleDelta = idle2 - idle1;
                if (totalDelta <= 0)
                    return null;

                return Math.Max(0, Math.Min(100, (1.0 - ((double)idleDelta / totalDelta)) * 100.0));
            }
        }

        private static bool TryReadCpuTimes(out long idleAll, out long total)
        {
            idleAll = 0;
            total = 0;
            string line = ReadProcFirstLine("/proc/stat");
            if (string.IsNullOrEmpty(line) || !line.StartsWith("cpu", StringComparison.Ordinal))
                return false;
            string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
                return false;
            try
            {
                long user = long.Parse(parts[1], CultureInfo.InvariantCulture);
                long nice = long.Parse(parts[2], CultureInfo.InvariantCulture);
                long system = long.Parse(parts[3], CultureInfo.InvariantCulture);
                long idle = long.Parse(parts[4], CultureInfo.InvariantCulture);
                long iowait = parts.Length > 5 ? long.Parse(parts[5], CultureInfo.InvariantCulture) : 0;
                long irq = parts.Length > 6 ? long.Parse(parts[6], CultureInfo.InvariantCulture) : 0;
                long softirq = parts.Length > 7 ? long.Parse(parts[7], CultureInfo.InvariantCulture) : 0;
                long steal = parts.Length > 8 ? long.Parse(parts[8], CultureInfo.InvariantCulture) : 0;
                idleAll = idle + iowait;
                total = user + nice + system + idle + iowait + irq + softirq + steal;
                return total > 0;
            }
            catch
            {
                return false;
            }
        }

        private static double? ReadLoadAveragePercent()
        {
            try
            {
                string text = ReadProcFirstLine("/proc/loadavg");
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                string[] parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    return null;
                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double load1))
                    return null;
                int cores = Math.Max(1, Java.Lang.Runtime.GetRuntime().AvailableProcessors());
                // 1-minute load average as % of one full core-set (can exceed 100 on saturation).
                return Math.Max(0, Math.Min(100, (load1 / cores) * 100.0));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Reads the first line of a proc file via .NET or a short shell fallback (some OEMs
        /// restrict FileStream on /proc from managed code).
        /// </summary>
        private static string ReadProcFirstLine(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    using var reader = new StreamReader(path);
                    string line = reader.ReadLine();
                    if (!string.IsNullOrWhiteSpace(line))
                        return line.Trim();
                }
            }
            catch
            {
                // fall through to shell
            }

            try
            {
                using Java.Lang.Process process = Java.Lang.Runtime.GetRuntime().Exec(new[] { "sh", "-c", "head -n 1 " + path });
                using var reader = new StreamReader(process.InputStream);
                string line = reader.ReadLine();
                process.WaitFor();
                return string.IsNullOrWhiteSpace(line) ? null : line.Trim();
            }
            catch
            {
                return null;
            }
        }

        private static double? ReadCpuTemperatureCelsius()
        {
            string[] candidates =
            {
                "/sys/class/thermal/thermal_zone0/temp",
                "/sys/devices/virtual/thermal/thermal_zone0/temp",
                "/sys/class/thermal/thermal_zone1/temp",
            };
            foreach (string path in candidates)
            {
                try
                {
                    if (!File.Exists(path))
                        continue;
                    string text = File.ReadAllText(path).Trim();
                    if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long raw))
                        continue;
                    // Most Android thermal zones report millidegrees.
                    double celsius = raw > 1000 ? raw / 1000.0 : raw;
                    if (celsius > -40 && celsius < 150)
                        return celsius;
                }
                catch
                {
                    // ignored
                }
            }

            // Prefer zones whose type looks like CPU.
            try
            {
                if (Directory.Exists("/sys/class/thermal"))
                {
                    foreach (string zoneDir in Directory.GetDirectories("/sys/class/thermal", "thermal_zone*"))
                    {
                        string typePath = Path.Combine(zoneDir, "type");
                        string tempPath = Path.Combine(zoneDir, "temp");
                        if (!File.Exists(typePath) || !File.Exists(tempPath))
                            continue;
                        string type = File.ReadAllText(typePath).Trim();
                        if (type.IndexOf("cpu", StringComparison.OrdinalIgnoreCase) < 0
                            && type.IndexOf("soc", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        string text = File.ReadAllText(tempPath).Trim();
                        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long raw))
                            continue;
                        double celsius = raw > 1000 ? raw / 1000.0 : raw;
                        if (celsius > -40 && celsius < 150)
                            return celsius;
                    }
                }
            }
            catch
            {
                // ignored
            }
            return null;
        }

        private long? ReadFreeMemoryBytes()
        {
            try
            {
                Context context = _appContext.Context;
                var am = context.GetSystemService(Context.ActivityService) as ActivityManager;
                if (am != null)
                {
                    var mem = new ActivityManager.MemoryInfo();
                    am.GetMemoryInfo(mem);
                    return mem.AvailMem;
                }
            }
            catch
            {
                // ignored
            }
            try
            {
                var meminfo = ParseMemInfo();
                if (meminfo.TryGetValue("MemAvailable", out long availableKb))
                    return availableKb * 1024;
                if (meminfo.TryGetValue("MemFree", out long freeKb))
                    return freeKb * 1024;
            }
            catch
            {
                // ignored
            }
            return null;
        }

        private static double? ReadCpuFrequencyMhz()
        {
            try
            {
                string[] cpuDirs = Directory.Exists("/sys/devices/system/cpu")
                    ? Directory.GetDirectories("/sys/devices/system/cpu", "cpu*")
                    : Array.Empty<string>();
                long sumKhz = 0;
                int count = 0;
                foreach (string cpuDir in cpuDirs)
                {
                    string name = Path.GetFileName(cpuDir);
                    if (name == null || name.Length < 4 || !char.IsDigit(name[3]))
                        continue;
                    string freqPath = Path.Combine(cpuDir, "cpufreq", "scaling_cur_freq");
                    if (!File.Exists(freqPath))
                        continue;
                    string text = File.ReadAllText(freqPath).Trim();
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long khz) && khz > 0)
                    {
                        sumKhz += khz;
                        count++;
                    }
                }
                if (count == 0)
                    return null;
                return (sumKhz / (double)count) / 1000.0;
            }
            catch
            {
                return null;
            }
        }

        private static void EnrichProcessDetails(IEnumerable<SystemProcessInfo> processes, PackageManager pm)
        {
            foreach (SystemProcessInfo proc in processes)
            {
                if (proc == null || proc.Pid <= 0)
                    continue;
                string dir = "/proc/" + proc.Pid.ToString(CultureInfo.InvariantCulture);
                if (string.IsNullOrEmpty(proc.Cmdline))
                    proc.Cmdline = TryReadProcCmdline(dir);
                if (string.IsNullOrEmpty(proc.State) || proc.Ppid == 0 || proc.RssBytes == 0)
                {
                    TryReadProcStatusExtras(dir, out string state, out int ppid, out long rssKb);
                    if (string.IsNullOrEmpty(proc.State))
                        proc.State = state;
                    if (proc.Ppid <= 0)
                        proc.Ppid = ppid;
                    if (proc.RssBytes <= 0 && rssKb > 0)
                        proc.RssBytes = rssKb * 1024;
                }
                if (string.IsNullOrEmpty(proc.User))
                    proc.User = FormatUidUser(proc.Uid);
                if (!proc.IsApp)
                {
                    string package = proc.PackageName;
                    proc.IsApp = !string.IsNullOrEmpty(package) && package.Contains('.', StringComparison.Ordinal)
                        && SafeIsInstalledPackage(pm, package);
                }
                if (!proc.IsUserApp)
                    proc.IsUserApp = proc.Uid >= 10000 && proc.IsApp;
            }
        }

        private static void SampleProcessCpuPercents(IEnumerable<SystemProcessInfo> processes)
        {
            var list = processes?.Where(p => p != null && p.Pid > 0).ToList();
            if (list == null || list.Count == 0)
                return;

            var first = new Dictionary<int, long>();
            long firstTotal = ReadCpuTotalJiffies();
            foreach (SystemProcessInfo proc in list)
            {
                long jiffies = TryReadProcCpuJiffies("/proc/" + proc.Pid.ToString(CultureInfo.InvariantCulture));
                if (jiffies >= 0)
                    first[proc.Pid] = jiffies;
            }

            try { System.Threading.Thread.Sleep(120); } catch { /* ignored */ }

            long secondTotal = ReadCpuTotalJiffies();
            long totalDelta = secondTotal - firstTotal;
            if (totalDelta <= 0)
                return;

            foreach (SystemProcessInfo proc in list)
            {
                if (!first.TryGetValue(proc.Pid, out long firstJiffies))
                    continue;
                long secondJiffies = TryReadProcCpuJiffies("/proc/" + proc.Pid.ToString(CultureInfo.InvariantCulture));
                if (secondJiffies < 0)
                    continue;
                long delta = secondJiffies - firstJiffies;
                if (delta < 0)
                    continue;
                proc.CpuPercent = Math.Max(0, Math.Min(100, (delta * 100.0) / totalDelta));
            }
        }

        private static long ReadCpuTotalJiffies()
        {
            try
            {
                if (!File.Exists("/proc/stat"))
                    return 0;
                string line = File.ReadLines("/proc/stat").FirstOrDefault();
                if (string.IsNullOrEmpty(line))
                    return 0;
                string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                long total = 0;
                for (int i = 1; i < parts.Length && i <= 8; i++)
                {
                    if (long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                        total += v;
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        private static long TryReadProcCpuJiffies(string procDir)
        {
            try
            {
                string path = Path.Combine(procDir, "stat");
                if (!File.Exists(path))
                    return -1;
                string text = File.ReadAllText(path);
                int close = text.LastIndexOf(')');
                if (close < 0 || close + 2 >= text.Length)
                    return -1;
                string[] parts = text.Substring(close + 2).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                // fields 12,13 after comm are utime,stime (0-based index 11,12 in full; after ') ' they are index 11-2? )
                // After ") " the fields start at state(0), ppid(1), ... utime is field 14 overall = index 11 after state.
                if (parts.Length < 15)
                    return -1;
                long utime = long.Parse(parts[11], CultureInfo.InvariantCulture);
                long stime = long.Parse(parts[12], CultureInfo.InvariantCulture);
                return utime + stime;
            }
            catch
            {
                return -1;
            }
        }

        private static void TryReadProcStatusExtras(string procDir, out string state, out int ppid, out long rssKb)
        {
            state = null;
            ppid = 0;
            rssKb = 0;
            try
            {
                string path = Path.Combine(procDir, "status");
                if (!File.Exists(path))
                    return;
                foreach (string line in File.ReadLines(path))
                {
                    if (line.StartsWith("State:", StringComparison.Ordinal))
                        state = line.Substring(6).Trim();
                    else if (line.StartsWith("PPid:", StringComparison.Ordinal))
                    {
                        string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2)
                            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ppid);
                    }
                    else if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    {
                        string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2)
                            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out rssKb);
                    }
                }
            }
            catch
            {
                // ignored
            }
        }

        private static string FormatUidUser(int uid)
        {
            if (uid <= 0)
                return null;
            if (uid == 0)
                return "root";
            if (uid == 1000)
                return "system";
            if (uid >= 10000)
                return "u0_a" + (uid - 10000).ToString(CultureInfo.InvariantCulture);
            return "uid:" + uid.ToString(CultureInfo.InvariantCulture);
        }

        private static bool SafeIsInstalledPackage(PackageManager pm, string packageName)
        {
            if (pm == null || string.IsNullOrEmpty(packageName))
                return false;
            try
            {
                pm.GetApplicationInfo(packageName, 0);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
