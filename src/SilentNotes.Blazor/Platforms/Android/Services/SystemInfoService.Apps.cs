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

        private List<SystemBatteryAppUsage> QueryBatteryApps(Context context, SystemBatterySortMode sortMode)
        {
            var result = new List<SystemBatteryAppUsage>();
            try
            {
                var usm = context.GetSystemService(Context.UsageStatsService) as UsageStatsManager;
                if (usm == null)
                    return result;

                long end = Java.Lang.JavaSystem.CurrentTimeMillis();
                long start = end - 24L * 60L * 60L * 1000L;
                IDictionary<string, UsageStats> stats = usm.QueryAndAggregateUsageStats(start, end);
                PackageManager pm = context.PackageManager;

                // Usage events for wakelock-ish / foreground service counts.
                Dictionary<string, long> wakeApprox = new Dictionary<string, long>(StringComparer.Ordinal);
                Dictionary<string, long> cpuApproxMs = new Dictionary<string, long>(StringComparer.Ordinal);
                try
                {
                    UsageEvents events = usm.QueryEvents(start, end);
                    var evt = new UsageEvents.Event();
                    while (events != null && events.HasNextEvent)
                    {
                        events.GetNextEvent(evt);
                        string pkg = evt.PackageName;
                        if (string.IsNullOrEmpty(pkg))
                            continue;
                        if (evt.EventType == UsageEventType.ForegroundServiceStart
                            || evt.EventType == UsageEventType.UserInteraction
                            || evt.EventType == UsageEventType.ShortcutInvocation)
                        {
                            wakeApprox.TryGetValue(pkg, out long c);
                            wakeApprox[pkg] = c + 1;
                        }
                        if (evt.EventType == UsageEventType.ActivityResumed
                            || evt.EventType == UsageEventType.ActivityPaused
                            || evt.EventType == UsageEventType.ForegroundServiceStart
                            || evt.EventType == UsageEventType.ForegroundServiceStop)
                        {
                            cpuApproxMs.TryGetValue(pkg, out long c);
                            cpuApproxMs[pkg] = c + 1;
                        }
                    }
                }
                catch
                {
                    // ignored
                }

                if (stats != null)
                {
                    foreach (KeyValuePair<string, UsageStats> pair in stats)
                    {
                        UsageStats st = pair.Value;
                        if (st == null)
                            continue;
                        long screenMs = st.TotalTimeInForeground;
                        wakeApprox.TryGetValue(pair.Key, out long wakes);
                        cpuApproxMs.TryGetValue(pair.Key, out long cpuEvents);
                        // Prefer TotalTimeVisible when available (API 29+).
                        long cpuMs = screenMs;
                        try
                        {
                            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                            {
                                long visible = st.TotalTimeVisible;
                                cpuMs = Math.Max(screenMs, visible);
                            }
                        }
                        catch
                        {
                            // ignored
                        }

                        if (screenMs <= 0 && wakes <= 0 && cpuMs <= 0)
                            continue;

                        result.Add(new SystemBatteryAppUsage
                        {
                            PackageName = pair.Key,
                            Label = SafeLabelByPackage(pm, pair.Key) ?? pair.Key,
                            ScreenTime = TimeSpan.FromMilliseconds(Math.Max(0, screenMs)),
                            CpuTime = TimeSpan.FromMilliseconds(Math.Max(0, cpuMs)),
                            WakelockCount = wakes,
                            Detail = cpuEvents > 0 ? $"{cpuEvents} usage events" : null,
                        });
                    }
                }

                IOrderedEnumerable<SystemBatteryAppUsage> ordered = sortMode switch
                {
                    SystemBatterySortMode.CpuTime => result.OrderByDescending(a => a.CpuTime),
                    SystemBatterySortMode.Wakelocks => result.OrderByDescending(a => a.WakelockCount).ThenByDescending(a => a.ScreenTime),
                    _ => result.OrderByDescending(a => a.ScreenTime),
                };
                return ordered.Take(200).ToList();
            }
            catch
            {
                return result;
            }
        }

        private List<SystemNetworkAppUsage> QueryNetworkApps(Context context)
        {
            var result = new List<SystemNetworkAppUsage>();
            try
            {
                if (Build.VERSION.SdkInt < BuildVersionCodes.M)
                    return result;

                var nsm = context.GetSystemService(Context.NetworkStatsService) as ANetworkStatsManager;
                if (nsm == null)
                    return result;

                PackageManager pm = context.PackageManager;
                long end = Java.Lang.JavaSystem.CurrentTimeMillis();
                long start = end - 30L * 24L * 60L * 60L * 1000L;
                var byUid = new Dictionary<int, SystemNetworkAppUsage>();

                void Accumulate(ANetworkStats stats, bool mobile)
                {
                    if (stats == null)
                        return;
                    try
                    {
                        var bucket = new ANetworkStats.Bucket();
                        while (stats.HasNextBucket)
                        {
                            stats.GetNextBucket(bucket);
                            int uid = bucket.Uid;
                            if (!byUid.TryGetValue(uid, out SystemNetworkAppUsage entry))
                            {
                                string[] packages = pm.GetPackagesForUid(uid);
                                string package = packages != null && packages.Length > 0 ? packages[0] : ("uid:" + uid);
                                entry = new SystemNetworkAppUsage
                                {
                                    PackageName = package,
                                    Label = SafeLabelByPackage(pm, package) ?? package,
                                };
                                byUid[uid] = entry;
                            }
                            if (mobile)
                            {
                                entry.MobileRxBytes += bucket.RxBytes;
                                entry.MobileTxBytes += bucket.TxBytes;
                            }
                            else
                            {
                                entry.WifiRxBytes += bucket.RxBytes;
                                entry.WifiTxBytes += bucket.TxBytes;
                            }
                        }
                    }
                    finally
                    {
                        try { stats.Close(); } catch { /* ignored */ }
                    }
                }

                try
                {
                    Accumulate(nsm.QuerySummary(ConnectivityType.Mobile, null, start, end), true);
                }
                catch
                {
                    // ignored
                }
                try
                {
                    Accumulate(nsm.QuerySummary(ConnectivityType.Wifi, null, start, end), false);
                }
                catch
                {
                    // ignored
                }

                return byUid.Values
                    .Where(a => a.TotalBytes > 0)
                    .OrderByDescending(a => a.TotalBytes)
                    .Take(200)
                    .ToList();
            }
            catch
            {
                return result;
            }
        }

        private static List<SystemSpecialAppInfo> QueryAutostartApps(Context context, PackageManager pm)
        {
            var byPackage = new Dictionary<string, SystemSpecialAppInfo>(StringComparer.Ordinal);
            string[] actions =
            {
                Intent.ActionBootCompleted,
                Intent.ActionLockedBootCompleted,
                "android.intent.action.QUICKBOOT_POWERON",
                "com.htc.intent.action.QUICKBOOT_POWERON",
            };

            foreach (string action in actions)
            {
                try
                {
                    var intent = new Intent(action);
                    IList<ResolveInfo> receivers = pm.QueryBroadcastReceivers(intent, PackageInfoFlags.MatchAll);
                    if (receivers == null)
                        continue;
                    foreach (ResolveInfo ri in receivers)
                    {
                        string package = ri.ActivityInfo?.PackageName ?? ri.ResolvePackageName;
                        if (string.IsNullOrEmpty(package))
                            continue;
                        string component = ri.ActivityInfo?.Name;
                        if (!byPackage.TryGetValue(package, out SystemSpecialAppInfo entry))
                        {
                            entry = new SystemSpecialAppInfo
                            {
                                PackageName = package,
                                Label = SafeLabelByPackage(pm, package) ?? package,
                                Detail = ShortClassName(component),
                                IsEnabled = ri.ActivityInfo == null || ri.ActivityInfo.Enabled,
                            };
                            byPackage[package] = entry;
                        }
                        else if (!string.IsNullOrEmpty(component))
                        {
                            string shortName = ShortClassName(component);
                            if (!string.IsNullOrEmpty(shortName) && (entry.Detail == null || !entry.Detail.Contains(shortName, StringComparison.Ordinal)))
                                entry.Detail = string.IsNullOrEmpty(entry.Detail) ? shortName : entry.Detail + ", " + shortName;
                        }
                    }
                }
                catch
                {
                    // ignored
                }
            }

            return byPackage.Values
                .OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<SystemSpecialAppInfo> QueryAccessibilityApps(Context context, PackageManager pm)
        {
            var result = new List<SystemSpecialAppInfo>();
            var enabledIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string enabled = Settings.Secure.GetString(context.ContentResolver, Settings.Secure.EnabledAccessibilityServices);
                if (!string.IsNullOrEmpty(enabled))
                {
                    foreach (string part in enabled.Split(':', StringSplitOptions.RemoveEmptyEntries))
                        enabledIds.Add(part.Trim());
                }
            }
            catch
            {
                // ignored
            }

            try
            {
                // Use global:: — namespace SilentNotes.Platforms.Android would otherwise shadow Android.*.
                var accessibility = context.GetSystemService(Context.AccessibilityService) as global::Android.Views.Accessibility.AccessibilityManager;
                IList<global::Android.AccessibilityServices.AccessibilityServiceInfo> installed = accessibility?.InstalledAccessibilityServiceList;
                if (installed != null)
                {
                    foreach (global::Android.AccessibilityServices.AccessibilityServiceInfo info in installed)
                    {
                        string package = info?.ResolveInfo?.ServiceInfo?.PackageName;
                        string className = info?.ResolveInfo?.ServiceInfo?.Name;
                        if (string.IsNullOrEmpty(package))
                            continue;
                        string flatId = package + "/" + className;
                        string flatIdShort = package + "/" + ShortClassName(className);
                        bool isEnabled = enabledIds.Contains(flatId)
                            || enabledIds.Contains(flatIdShort)
                            || enabledIds.Any(id => id.StartsWith(package + "/", StringComparison.OrdinalIgnoreCase));
                        string title = null;
                        try { title = info.ResolveInfo?.LoadLabel(pm)?.ToString(); } catch { /* ignored */ }
                        result.Add(new SystemSpecialAppInfo
                        {
                            PackageName = package,
                            Label = title ?? SafeLabelByPackage(pm, package) ?? package,
                            Detail = ShortClassName(className),
                            IsEnabled = isEnabled,
                        });
                    }
                }
            }
            catch
            {
                // Fallback: enabled list only.
                foreach (string id in enabledIds)
                {
                    string package = id.Split('/')[0];
                    result.Add(new SystemSpecialAppInfo
                    {
                        PackageName = package,
                        Label = SafeLabelByPackage(pm, package) ?? package,
                        Detail = id.Contains('/') ? ShortClassName(id.Split('/')[1]) : null,
                        IsEnabled = true,
                    });
                }
            }

            return result
                .OrderByDescending(a => a.IsEnabled)
                .ThenBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static long TryGetPssKb(ActivityManager am, int pid)
        {
            if (am == null || pid <= 0)
                return 0;
            try
            {
                Debug.MemoryInfo[] mem = am.GetProcessMemoryInfo(new[] { pid });
                if (mem != null && mem.Length > 0)
                    return mem[0].TotalPss;
            }
            catch
            {
                // ignored
            }
            return 0;
        }

        private static int ImportanceToRank(Importance importance)
        {
            int value = (int)importance;
            if (value <= (int)Importance.Foreground)
                return 0;
            if (value <= (int)Importance.Visible)
                return 1;
            if (value <= (int)Importance.Service)
                return 2;
            if (value <= (int)Importance.Background)
                return 3;
            return 4;
        }

        private static string FormatImportance(Importance importance)
        {
            int value = (int)importance;
            if (value <= (int)Importance.Foreground)
                return "Foreground";
            if (value <= (int)Importance.Visible)
                return "Visible";
            if (value <= (int)Importance.Service)
                return "Service";
            if (value <= (int)Importance.Background)
                return "Background";
            return "Cached/Empty";
        }

        private static string ShortClassName(string className)
        {
            if (string.IsNullOrEmpty(className))
                return null;
            int idx = className.LastIndexOf('.');
            return idx >= 0 && idx + 1 < className.Length ? className.Substring(idx + 1) : className;
        }

        private static string TryReadProcCmdline(string procDir)
        {
            try
            {
                string path = Path.Combine(procDir, "cmdline");
                if (!File.Exists(path))
                    return null;
                string raw = File.ReadAllText(path);
                if (string.IsNullOrEmpty(raw))
                    return null;
                return raw.Replace('\0', ' ').Trim();
            }
            catch
            {
                return null;
            }
        }

        private static string TryReadProcComm(string procDir)
        {
            try
            {
                string path = Path.Combine(procDir, "comm");
                if (!File.Exists(path))
                    return null;
                return File.ReadAllText(path).Trim();
            }
            catch
            {
                return null;
            }
        }

        private static int TryReadProcUid(string procDir)
        {
            try
            {
                string path = Path.Combine(procDir, "status");
                if (!File.Exists(path))
                    return 0;
                foreach (string line in File.ReadLines(path))
                {
                    if (!line.StartsWith("Uid:", StringComparison.Ordinal))
                        continue;
                    string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid))
                        return uid;
                }
            }
            catch
            {
                // ignored
            }
            return 0;
        }

        private static void RememberNearFullCharge(Context context, int levelPercent)
        {
            if (levelPercent < 99)
                return;
            try
            {
                ISharedPreferences prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                prefs.Edit().PutLong(PrefLastNearFull, DateTime.UtcNow.Ticks).Apply();
            }
            catch
            {
                // ignored
            }
        }

        private static DateTime? ReadLastNearFullCharge(Context context)
        {
            try
            {
                ISharedPreferences prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                long ticks = prefs.GetLong(PrefLastNearFull, -1);
                if (ticks <= 0)
                    return null;
                return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
            }
            catch
            {
                return null;
            }
        }

        private static string SafeLabel(PackageManager pm, ApplicationInfo app)
        {
            try
            {
                return pm.GetApplicationLabel(app)?.ToString() ?? app.PackageName;
            }
            catch
            {
                return app.PackageName;
            }
        }

        private static string SafeLabelByPackage(PackageManager pm, string packageName)
        {
            if (string.IsNullOrEmpty(packageName) || packageName.StartsWith("uid:", StringComparison.Ordinal))
                return packageName;
            try
            {
                ApplicationInfo app = pm.GetApplicationInfo(packageName, 0);
                return SafeLabel(pm, app);
            }
            catch
            {
                return packageName;
            }
        }

        private static string BatteryHealthToString(int health)
        {
            return ((BatteryHealth)health) switch
            {
                BatteryHealth.Good => "Good",
                BatteryHealth.Overheat => "Overheat",
                BatteryHealth.Dead => "Dead",
                BatteryHealth.OverVoltage => "Over voltage",
                BatteryHealth.UnspecifiedFailure => "Unspecified failure",
                BatteryHealth.Cold => "Cold",
                _ => "Unknown",
            };
        }

        private static string BatteryStatusToString(int status)
        {
            return ((BatteryStatus)status) switch
            {
                BatteryStatus.Charging => "Charging",
                BatteryStatus.Discharging => "Discharging",
                BatteryStatus.Full => "Full",
                BatteryStatus.NotCharging => "Not charging",
                _ => "Unknown",
            };
        }

        private static string BatteryPluggedToString(int plugged)
        {
            if (plugged == 0)
                return "Unplugged";
            var parts = new List<string>();
            if ((plugged & (int)BatteryPlugged.Ac) != 0)
                parts.Add("AC");
            if ((plugged & (int)BatteryPlugged.Usb) != 0)
                parts.Add("USB");
            if ((plugged & (int)BatteryPlugged.Wireless) != 0)
                parts.Add("Wireless");
            return parts.Count > 0 ? string.Join(", ", parts) : plugged.ToString(CultureInfo.InvariantCulture);
        }

        private static string ThermalStatusToString(ThermalStatus status)
        {
            return status switch
            {
                ThermalStatus.None => "None",
                ThermalStatus.Light => "Light",
                ThermalStatus.Moderate => "Moderate",
                ThermalStatus.Severe => "Severe",
                ThermalStatus.Critical => "Critical",
                ThermalStatus.Emergency => "Emergency",
                ThermalStatus.Shutdown => "Shutdown",
                _ => status.ToString(),
            };
        }

        private static string TryReadFirstMatchingLine(string path, params string[] keys)
        {
            if (!File.Exists(path))
                return null;
            foreach (string line in File.ReadLines(path))
            {
                foreach (string key in keys)
                {
                    if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0 && idx + 1 < line.Length)
                            return line.Substring(idx + 1).Trim();
                    }
                }
            }
            return null;
        }

        private static Dictionary<string, long> ParseMemInfo()
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists("/proc/meminfo"))
                return result;
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                string key = line.Substring(0, colon).Trim();
                string rest = line.Substring(colon + 1).Trim();
                string[] parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                    result[key] = value;
            }
            return result;
        }

        private static long TryReadZramTotal()
        {
            string[] paths =
            {
                "/sys/block/zram0/disksize",
                "/sys/class/zram-control/zram0/disksize",
            };
            foreach (string path in paths)
            {
                try
                {
                    if (!File.Exists(path))
                        continue;
                    string text = File.ReadAllText(path).Trim();
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes))
                        return bytes;
                }
                catch
                {
                    // ignored
                }
            }
            return 0;
        }
    }
}
