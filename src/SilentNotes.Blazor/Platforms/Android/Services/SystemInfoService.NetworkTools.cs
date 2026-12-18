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

        private static SystemNetworkLogEntry ParseNetworkLogLine(string line)
        {
            var entry = new SystemNetworkLogEntry { Raw = line };
            entry.SourceIp = MatchToken(line, "SRC=");
            entry.DestinationIp = MatchToken(line, "DST=");
            entry.Interface = MatchToken(line, "OUT=");
            if (string.IsNullOrEmpty(entry.Interface))
                entry.Interface = MatchToken(line, "IN=");
            entry.ProcessName = MatchToken(line, "PROC=");
            string uidText = MatchToken(line, "UID=");
            if (int.TryParse(uidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid))
                entry.Uid = uid;

            // ss-monitor lines may look like: NET_OUT: 10.0.0.1:443 users:(("chrome",pid=1,fd=2))
            if (string.IsNullOrEmpty(entry.DestinationIp))
            {
                foreach (string token in line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = token.LastIndexOf(':');
                    if (colon <= 0 || colon + 1 >= token.Length)
                        continue;
                    string host = token.Substring(0, colon).Trim('[', ']');
                    if (host == "0.0.0.0" || host == "*" || host == "::" || host.StartsWith("127.", StringComparison.Ordinal))
                        continue;
                    if (System.Net.IPAddress.TryParse(host, out _))
                    {
                        entry.DestinationIp = host;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(entry.ProcessName))
            {
                int users = line.IndexOf("users:((\"", StringComparison.Ordinal);
                if (users >= 0)
                {
                    int start = users + "users:((\"".Length;
                    int end = line.IndexOf('"', start);
                    if (end > start)
                        entry.ProcessName = line.Substring(start, end - start);
                }
            }
            return entry;
        }

        private static string MatchToken(string line, string key)
        {
            if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(key))
                return null;
            int idx = line.IndexOf(key, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            int start = idx + key.Length;
            int end = start;
            while (end < line.Length && !char.IsWhiteSpace(line[end]))
                end++;
            if (end <= start)
                return null;
            return line.Substring(start, end - start);
        }

        private List<SystemSavedIpEntry> LoadSavedIps()
        {
            try
            {
                ISharedPreferences prefs = _appContext.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                string json = prefs.GetString(PrefSavedIpsJson, null);
                if (string.IsNullOrWhiteSpace(json))
                    return new List<SystemSavedIpEntry>();
                var list = System.Text.Json.JsonSerializer.Deserialize<List<SystemSavedIpEntry>>(json);
                return list ?? new List<SystemSavedIpEntry>();
            }
            catch
            {
                return new List<SystemSavedIpEntry>();
            }
        }

        private void PersistSavedIps(List<SystemSavedIpEntry> entries)
        {
            try
            {
                string json = System.Text.Json.JsonSerializer.Serialize(entries ?? new List<SystemSavedIpEntry>());
                ISharedPreferences prefs = _appContext.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                prefs.Edit().PutString(PrefSavedIpsJson, json).Apply();
            }
            catch
            {
                // ignored
            }
        }

        private void SetNetLogPref(bool enabled)
        {
            try
            {
                ISharedPreferences prefs = _appContext.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                prefs.Edit().PutBoolean(PrefNetLogEnabled, enabled).Apply();
            }
            catch
            {
                // ignored
            }
        }

        private static bool TryEnsureRoot(out string error)
        {
            error = null;
            var result = RunSuDetailed("id");
            if (result.ExitCode == 0 && result.Stdout != null &&
                result.Stdout.IndexOf("uid=0", StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            string detail = string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout : result.Stderr;
            if (string.IsNullOrWhiteSpace(detail))
                detail = "exit " + result.ExitCode;
            global::Android.Util.Log.Warn(LogTag, "su failed: " + detail);
            error = "Root denied for aNote. Open KernelSU/Magisk, grant root to app.anote, then tap Enable again. (" + detail.Trim() + ")";
            return false;
        }

        private static bool TryAddIptablesLogRule(out string detail)
        {
            detail = null;
            if (TryAddIptablesRule(IptablesLogRuleConntrack))
                return true;
            if (TryAddIptablesRule(IptablesLogRuleState))
                return true;

            var probe = RunSuDetailed("iptables -A " + IptablesLogRuleConntrack + " 2>&1");
            detail = string.IsNullOrWhiteSpace(probe.Stdout) ? probe.Stderr : probe.Stdout;
            if (string.IsNullOrWhiteSpace(detail))
                detail = "iptables LOG target unavailable";
            global::Android.Util.Log.Warn(LogTag, "iptables LOG failed: " + detail);
            TryDeleteIptablesRule(IptablesLogRuleConntrack);
            TryDeleteIptablesRule(IptablesLogRuleState);
            return false;
        }

        private static bool TryAddIptablesRule(string rule)
        {
            // -C succeeds if present; otherwise -A. Both must be attempted without aborting the shell early wrongly.
            var result = RunSuDetailed(
                "iptables -C " + rule + " >/dev/null 2>&1 || iptables -A " + rule + " 2>&1");
            return result.ExitCode == 0;
        }

        private static void TryDeleteIptablesRule(string rule)
        {
            RunSuDetailed("iptables -D " + rule + " >/dev/null 2>&1 || true");
        }

        private static bool StartConnectionMonitor(out string error)
        {
            error = null;
            StopConnectionMonitor();

            // Ash script: append unique peer addresses from ss every 2s as NET_OUT lines.
            string script =
                "#!/system/bin/sh\n" +
                "LOG=" + NetOutLogFile + "\n" +
                "SEEN=/data/local/tmp/anote_net_out.seen\n" +
                ": > \"$LOG\"\n" +
                ": > \"$SEEN\"\n" +
                "chmod 666 \"$LOG\" 2>/dev/null\n" +
                "while true; do\n" +
                "  ss -H -tunap 2>/dev/null | while IFS= read -r line; do\n" +
                "    case \"$line\" in\n" +
                "      *ESTAB*|*SYN-SENT*|*SYN-RECV*) ;;\n" +
                "      *) continue ;;\n" +
                "    esac\n" +
                "    case \"$line\" in\n" +
                "      *127.0.0.1*|*\\[::1\\]*) continue ;;\n" +
                "    esac\n" +
                "    key=$(printf '%s' \"$line\" | tr -s ' ')\n" +
                "    grep -Fqx \"$key\" \"$SEEN\" 2>/dev/null && continue\n" +
                "    printf '%s\\n' \"$key\" >> \"$SEEN\"\n" +
                "    printf 'NET_OUT: %s\\n' \"$key\" >> \"$LOG\"\n" +
                "  done\n" +
                "  tail -n 2000 \"$SEEN\" > \"$SEEN.tmp\" 2>/dev/null && mv \"$SEEN.tmp\" \"$SEEN\"\n" +
                "  tail -n 2000 \"$LOG\" > \"$LOG.tmp\" 2>/dev/null && mv \"$LOG.tmp\" \"$LOG\"\n" +
                "  sleep 2\n" +
                "done\n";

            string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(script));
            var write = RunSuDetailed(
                "echo " + b64 + " | base64 -d > " + NetOutScriptFile +
                " && chmod 755 " + NetOutScriptFile +
                " && (nohup " + NetOutScriptFile + " >/dev/null 2>&1 & echo $! > " + NetOutPidFile + ")");
            if (write.ExitCode != 0)
            {
                error = "Failed to start ss monitor: " + (write.Stderr ?? write.Stdout ?? ("exit " + write.ExitCode));
                global::Android.Util.Log.Warn(LogTag, error);
                return false;
            }

            // Confirm pid file exists / process started.
            var pidCheck = RunSuDetailed("test -s " + NetOutPidFile + " && kill -0 $(cat " + NetOutPidFile + ") 2>/dev/null");
            if (pidCheck.ExitCode != 0)
            {
                // nohup timing — still treat as ok if script was written; Refresh can live-snapshot.
                global::Android.Util.Log.Warn(LogTag, "monitor pid not confirmed yet");
            }
            return true;
        }

        private static void StopConnectionMonitor()
        {
            RunSuDetailed(
                "if [ -f " + NetOutPidFile + " ]; then kill $(cat " + NetOutPidFile + ") 2>/dev/null; fi; " +
                "pkill -f " + NetOutScriptFile + " 2>/dev/null; " +
                "rm -f " + NetOutPidFile + " 2>/dev/null; true");
        }

        private static string CaptureSsSnapshotAsNetOut()
        {
            string output = RunSuCommand("ss -H -tunap 2>/dev/null | grep -E 'ESTAB|SYN-SENT|SYN-RECV'");
            if (string.IsNullOrWhiteSpace(output))
                return null;
            var sb = new System.Text.StringBuilder();
            foreach (string line in output.Split('\n'))
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;
                if (trimmed.Contains("127.0.0.1", StringComparison.Ordinal) || trimmed.Contains("[::1]", StringComparison.Ordinal))
                    continue;
                sb.Append("NET_OUT: ").Append(trimmed).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Runs a shell command via <c>su -c</c>. Returns stdout on success (exit 0), otherwise null.
        /// </summary>
        private static string RunSuCommand(string command)
        {
            var result = RunSuDetailed(command);
            return result.ExitCode == 0 ? (result.Stdout ?? string.Empty) : null;
        }

        private static (int ExitCode, string Stdout, string Stderr) RunSuDetailed(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return (-1, null, "empty command");
            try
            {
                using Java.Lang.Process process = Java.Lang.Runtime.GetRuntime().Exec(new[] { "su", "-c", command });
                string stdout;
                string stderr;
                using (var reader = new StreamReader(process.InputStream))
                    stdout = reader.ReadToEnd();
                using (var reader = new StreamReader(process.ErrorStream))
                    stderr = reader.ReadToEnd();
                process.WaitFor();
                return (process.ExitValue(), stdout, stderr);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(LogTag, "su exec failed: " + ex);
                return (-1, null, ex.Message);
            }
        }

        private static string RunShellCommand(string command)
        {
            var result = RunShellDetailed(command);
            return result.Stdout;
        }

        private static (int ExitCode, string Stdout, string Stderr) RunShellDetailed(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return (-1, null, "empty command");
            try
            {
                using Java.Lang.Process process = Java.Lang.Runtime.GetRuntime().Exec(new[] { "sh", "-c", command });
                string stdout;
                string stderr;
                using (var reader = new StreamReader(process.InputStream))
                    stdout = reader.ReadToEnd();
                using (var reader = new StreamReader(process.ErrorStream))
                    stderr = reader.ReadToEnd();
                process.WaitFor();
                return (process.ExitValue(), stdout ?? string.Empty, stderr ?? string.Empty);
            }
            catch (Exception ex)
            {
                return (-1, null, ex.Message);
            }
        }

        /// <inheritdoc/>
        public Task<SystemNetworkToolResult> RunNetworkToolAsync(
            SystemNetworkToolKind tool,
            string host,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                var result = new SystemNetworkToolResult
                {
                    Tool = tool,
                    Host = host,
                };

                string safeHost = SanitizeNetworkHost(host);
                if (string.IsNullOrEmpty(safeHost))
                {
                    result.ExitCode = -1;
                    result.Output = "Enter a host name or IP address.";
                    result.Notes = "invalid host";
                    return result;
                }

                try
                {
                    switch (tool)
                    {
                        case SystemNetworkToolKind.Ping:
                            return RunPingTool(safeHost);
                        case SystemNetworkToolKind.Traceroute:
                            return RunTracerouteTool(safeHost);
                        case SystemNetworkToolKind.DnsLookup:
                            return RunDnsLookupTool(safeHost);
                        case SystemNetworkToolKind.HttpHead:
                            return await RunHttpHeadToolAsync(safeHost, cancellationToken).ConfigureAwait(false);
                        default:
                            result.ExitCode = -1;
                            result.Output = "Unknown tool.";
                            return result;
                    }
                }
                catch (Exception ex)
                {
                    result.ExitCode = -1;
                    result.Output = ex.Message;
                    result.Notes = "exception";
                    return result;
                }
            }, cancellationToken);
        }

        private static SystemNetworkToolResult RunPingTool(string host)
        {
            string cmd = "ping -c 4 " + host + " 2>&1";
            var (exit, stdout, stderr) = RunShellDetailed(cmd);
            return new SystemNetworkToolResult
            {
                Tool = SystemNetworkToolKind.Ping,
                Host = host,
                ExitCode = exit,
                Output = CombineStreams(stdout, stderr),
                Notes = "ping -c 4",
            };
        }

        private static SystemNetworkToolResult RunTracerouteTool(string host)
        {
            // Prefer traceroute; many Android builds only ship tracepath.
            string[] commands =
            {
                "traceroute -n -w 2 -q 1 -m 20 " + host + " 2>&1",
                "tracepath -n " + host + " 2>&1",
                "busybox traceroute -n -w 2 -q 1 -m 20 " + host + " 2>&1",
            };

            foreach (string cmd in commands)
            {
                var (exit, stdout, stderr) = RunShellDetailed(cmd);
                string output = CombineStreams(stdout, stderr);
                if (!string.IsNullOrWhiteSpace(output)
                    && !output.Contains("not found", StringComparison.OrdinalIgnoreCase)
                    && !output.Contains("No such file", StringComparison.OrdinalIgnoreCase))
                {
                    return new SystemNetworkToolResult
                    {
                        Tool = SystemNetworkToolKind.Traceroute,
                        Host = host,
                        ExitCode = exit,
                        Output = output,
                        Notes = cmd.Split(' ')[0],
                    };
                }
            }

            return new SystemNetworkToolResult
            {
                Tool = SystemNetworkToolKind.Traceroute,
                Host = host,
                ExitCode = -1,
                Output = "traceroute/tracepath not available on this device.",
                Notes = "missing binary",
            };
        }

        private static SystemNetworkToolResult RunDnsLookupTool(string host)
        {
            string[] commands =
            {
                "nslookup " + host + " 2>&1",
                "getent hosts " + host + " 2>&1",
                "busybox nslookup " + host + " 2>&1",
            };

            foreach (string cmd in commands)
            {
                var (exit, stdout, stderr) = RunShellDetailed(cmd);
                string output = CombineStreams(stdout, stderr);
                if (!string.IsNullOrWhiteSpace(output)
                    && !output.Contains("not found", StringComparison.OrdinalIgnoreCase)
                    && !output.Contains("No such file", StringComparison.OrdinalIgnoreCase))
                {
                    return new SystemNetworkToolResult
                    {
                        Tool = SystemNetworkToolKind.DnsLookup,
                        Host = host,
                        ExitCode = exit,
                        Output = output,
                        Notes = cmd.Split(' ')[0],
                    };
                }
            }

            // Fallback: managed DNS resolve.
            try
            {
                IPAddress[] addresses = Dns.GetHostAddresses(host);
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("Dns.GetHostAddresses(" + host + ")");
                foreach (IPAddress addr in addresses)
                    sb.AppendLine(addr.ToString());
                return new SystemNetworkToolResult
                {
                    Tool = SystemNetworkToolKind.DnsLookup,
                    Host = host,
                    ExitCode = addresses.Length > 0 ? 0 : 1,
                    Output = sb.ToString(),
                    Notes = "managed DNS",
                };
            }
            catch (Exception ex)
            {
                return new SystemNetworkToolResult
                {
                    Tool = SystemNetworkToolKind.DnsLookup,
                    Host = host,
                    ExitCode = -1,
                    Output = ex.Message,
                    Notes = "dns failed",
                };
            }
        }

        private static async Task<SystemNetworkToolResult> RunHttpHeadToolAsync(string host, CancellationToken cancellationToken)
        {
            string url = host;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + host;
            }

            // Prefer curl when present; otherwise use HttpClient.
            string curlCmd = "curl -sI -m 15 " + QuoteShellArg(url) + " 2>&1";
            var (curlExit, curlOut, curlErr) = RunShellDetailed(curlCmd);
            string curlCombined = CombineStreams(curlOut, curlErr);
            if (!string.IsNullOrWhiteSpace(curlCombined)
                && !curlCombined.Contains("not found", StringComparison.OrdinalIgnoreCase)
                && !curlCombined.Contains("No such file", StringComparison.OrdinalIgnoreCase))
            {
                return new SystemNetworkToolResult
                {
                    Tool = SystemNetworkToolKind.HttpHead,
                    Host = host,
                    ExitCode = curlExit,
                    Output = curlCombined,
                    Notes = "curl -sI",
                };
            }

            try
            {
                using var handler = new HttpClientHandler
                {
                    AllowAutoRedirect = true,
                    ServerCertificateCustomValidationCallback = static (_, _, _, _) => true,
                };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("HTTP/" + response.Version + " " + ((int)response.StatusCode) + " " + response.ReasonPhrase);
                foreach (var header in response.Headers)
                    sb.AppendLine(header.Key + ": " + string.Join(", ", header.Value));
                foreach (var header in response.Content.Headers)
                    sb.AppendLine(header.Key + ": " + string.Join(", ", header.Value));
                return new SystemNetworkToolResult
                {
                    Tool = SystemNetworkToolKind.HttpHead,
                    Host = host,
                    ExitCode = response.IsSuccessStatusCode ? 0 : (int)response.StatusCode,
                    Output = sb.ToString(),
                    Notes = "HttpClient HEAD → " + url,
                };
            }
            catch (Exception ex)
            {
                return new SystemNetworkToolResult
                {
                    Tool = SystemNetworkToolKind.HttpHead,
                    Host = host,
                    ExitCode = -1,
                    Output = ex.Message,
                    Notes = "HttpClient HEAD failed",
                };
            }
        }

        private static string SanitizeNetworkHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return null;
            string trimmed = host.Trim();
            // Allow hostnames, IPv4/IPv6, optional scheme/path for HTTP HEAD — strip shell metacharacters.
            var sb = new System.Text.StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
            {
                if (char.IsLetterOrDigit(c)
                    || c == '.' || c == '-' || c == '_' || c == ':' || c == '/'
                    || c == '?' || c == '=' || c == '&' || c == '%' || c == '+' || c == '#'
                    || c == '[' || c == ']')
                {
                    sb.Append(c);
                }
            }
            string safe = sb.ToString();
            return string.IsNullOrWhiteSpace(safe) ? null : safe;
        }

        private static string QuoteShellArg(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "''";
            return "'" + value.Replace("'", "'\\''") + "'";
        }

        private static string CombineStreams(string stdout, string stderr)
        {
            stdout ??= string.Empty;
            stderr ??= string.Empty;
            if (string.IsNullOrWhiteSpace(stderr))
                return stdout;
            if (string.IsNullOrWhiteSpace(stdout))
                return stderr;
            return stdout.TrimEnd() + "\n" + stderr;
        }
    }
}
