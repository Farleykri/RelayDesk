using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RelayDesk
{
    internal sealed class LinuxMetricsSample
    {
        internal double Uptime;
        internal ulong CpuTotal, CpuIdle, MemoryTotal, MemoryAvailable, Received, Sent;
        internal static LinuxMetricsSample Parse(string text)
        {
            if (text == null || text.Length > 8192) throw new InvalidDataException("The metrics response exceeded its limit.");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = raw.IndexOf(": ", StringComparison.Ordinal);
                if (separator < 0 || !raw.StartsWith("relaydesk.", StringComparison.Ordinal)) throw new InvalidDataException("The host returned an unexpected metrics response.");
                string key = raw.Substring(10, separator - 10);
                if (values.ContainsKey(key)) throw new InvalidDataException("The host returned duplicate metrics.");
                values.Add(key, raw.Substring(separator + 2));
            }
            var result = new LinuxMetricsSample(); string uptime;
            if (values.Count != 7 || !values.TryGetValue("uptime", out uptime) || !Double.TryParse(uptime, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out result.Uptime) || result.Uptime <= 0 || Double.IsInfinity(result.Uptime) || Double.IsNaN(result.Uptime))
                throw new InvalidDataException("Linux metrics are incomplete or invalid.");
            result.CpuTotal = Number(values, "cpu_total"); result.CpuIdle = Number(values, "cpu_idle");
            result.MemoryTotal = Number(values, "memory_total"); result.MemoryAvailable = Number(values, "memory_available");
            result.Received = Number(values, "network_rx"); result.Sent = Number(values, "network_tx");
            if (result.CpuTotal == 0 || result.CpuIdle > result.CpuTotal || result.MemoryTotal == 0 || result.MemoryAvailable > result.MemoryTotal) throw new InvalidDataException("Linux counters are inconsistent.");
            return result;
        }
        private static ulong Number(Dictionary<string, string> values, string key)
        {
            string text; ulong number;
            if (!values.TryGetValue(key, out text) || !UInt64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number)) throw new InvalidDataException("Linux metrics are incomplete or invalid.");
            return number;
        }
        internal string Describe(LinuxMetricsSample previous)
        {
            string memory = "RAM " + (100.0 * (MemoryTotal - MemoryAvailable) / MemoryTotal).ToString("F1", CultureInfo.InvariantCulture) + "%";
            if (previous == null || Uptime <= previous.Uptime || CpuTotal <= previous.CpuTotal || CpuIdle < previous.CpuIdle || Received < previous.Received || Sent < previous.Sent || CpuIdle - previous.CpuIdle > CpuTotal - previous.CpuTotal)
                return "CPU sampling... · " + memory + " · Network sampling...";
            double elapsed = Uptime - previous.Uptime;
            double cpu = 100.0 * (1.0 - (double)(CpuIdle - previous.CpuIdle) / (CpuTotal - previous.CpuTotal));
            return "CPU " + cpu.ToString("F1", CultureInfo.InvariantCulture) + "% · " + memory + " · RX " + Rate((Received - previous.Received) / elapsed) + " · TX " + Rate((Sent - previous.Sent) / elapsed);
        }
        private static string Rate(double bytes) { return bytes >= 1048576 ? (bytes / 1048576).ToString("F1", CultureInfo.InvariantCulture) + " MiB/s" : (bytes / 1024).ToString("F1", CultureInfo.InvariantCulture) + " KiB/s"; }
    }

    internal static class LinuxMetrics
    {
        internal const string Command = "[ \"$(uname -s)\" = Linux ] || exit 86; LC_ALL=C; export LC_ALL; " +
            "awk 'NR==1 {print \"relaydesk.uptime: \" $1}' /proc/uptime; " +
            "awk '$1==\"cpu\" {t=0; for(i=2;i<=9;i++)t+=$i; printf \"relaydesk.cpu_total: %.0f\\nrelaydesk.cpu_idle: %.0f\\n\",t,$5+$6}' /proc/stat; " +
            "awk '$1==\"MemTotal:\" {print \"relaydesk.memory_total: \" $2} $1==\"MemAvailable:\" {print \"relaydesk.memory_available: \" $2}' /proc/meminfo; " +
            "awk 'NR>2 {gsub(\":\",\" \" ); if($1!=\"lo\"){r+=$2;t+=$10}} END {printf \"relaydesk.network_rx: %.0f\\nrelaydesk.network_tx: %.0f\\n\",r,t}' /proc/net/dev";

        internal static List<string> Arguments(HostProfile profile)
        {
            if (profile == null || !String.IsNullOrWhiteSpace(profile.PuttySession) || !String.IsNullOrWhiteSpace(profile.JumpHost)) throw new InvalidOperationException("Live metrics require a direct OpenSSH profile without a jump host.");
            string address = Platform.GetAddress(profile), user = Platform.NormalizeUser(profile.User);
            if (user.Length == 0 || profile.Port < 1 || profile.Port > 65535) throw new InvalidOperationException("Set a Linux username and valid SSH port first.");
            if (profile.DeviceType != "linux" && profile.DeviceType != "auto") throw new InvalidOperationException("Live metrics are available for Linux hosts only.");
            var arguments = new List<string> { "-F", "none", "-n", "-T", "-a", "-x", "-S", "none", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oUpdateHostKeys=no",
                "-oClearAllForwardings=yes", "-oPermitLocalCommand=no", "-oProxyCommand=none", "-oProxyJump=none", "-oPasswordAuthentication=no", "-oKbdInteractiveAuthentication=no",
                "-oPreferredAuthentications=publickey", "-oConnectionAttempts=1", "-oConnectTimeout=5", "-oLogLevel=ERROR", "-p", profile.Port.ToString(CultureInfo.InvariantCulture), "-l", user };
            if (profile.AllowLegacyRsaHostKey) arguments.Add("-oHostKeyAlgorithms=+ssh-rsa");
            if (!String.IsNullOrWhiteSpace(profile.IdentityFile))
            {
                string key = profile.IdentityFile.Trim(), root = Path.GetPathRoot(key);
                if (root == null || root.Length != 3 || root[1] != ':' || key.IndexOfAny(new[] { '%', '$', '\r', '\n' }) >= 0 || String.Equals(Path.GetExtension(key), ".ppk", StringComparison.OrdinalIgnoreCase) || !File.Exists(key))
                    throw new InvalidOperationException("Choose an existing local OpenSSH key, or leave the key empty to use ssh-agent/default keys.");
                arguments.AddRange(new[] { "-oIdentitiesOnly=yes", "-i", Path.GetFullPath(key) });
            }
            arguments.AddRange(new[] { "--", address, Command });
            return arguments;
        }
        internal static string Read(HostProfile profile, CancellationToken cancellation)
        {
            string access = AppLock.CaptureAccess();
            var start = new ProcessStartInfo(Platform.RequireOpenSsh("ssh.exe"), String.Join(" ", Arguments(profile).Select(Platform.QuoteArgument)))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false) };
            cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
            using (var process = new Process { StartInfo = start })
            {
                process.Start();
                var output = Task.Factory.StartNew(() => ReadBounded(process.StandardOutput));
                var errors = Task.Factory.StartNew(() => ReadBounded(process.StandardError));
                var elapsed = Stopwatch.StartNew();
                try
                {
                    while (!process.WaitForExit(100))
                    {
                        cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
                        if (elapsed.ElapsedMilliseconds >= 9000) throw new TimeoutException("The separate metrics connection timed out.");
                        if (output.IsFaulted || errors.IsFaulted) throw new InvalidDataException("The metrics response exceeded its limit.");
                    }
                    cancellation.ThrowIfCancellationRequested(); AppLock.EnsureAccess(access);
                    if (!Task.WaitAll(new Task[] { output, errors }, 1000)) throw new TimeoutException("The metrics response did not finish.");
                    if (process.ExitCode == 86) throw new InvalidOperationException("This host does not report Linux metrics.");
                    if (process.ExitCode != 0) throw new InvalidOperationException("Metrics SSH was unavailable. It requires a trusted host key and working public-key/ssh-agent authentication; password-only sessions are not supported.");
                    return output.Result;
                }
                finally
                {
                    try { if (!process.HasExited) { process.Kill(); process.WaitForExit(500); } } catch (InvalidOperationException) { }
                    output.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    errors.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
        }
        private static string ReadBounded(StreamReader reader)
        {
            var result = new StringBuilder(); var buffer = new char[1024]; int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (result.Length + read > 8192) throw new InvalidDataException("The metrics response exceeded its limit.");
                result.Append(buffer, 0, read);
            }
            return result.ToString();
        }
    }
}
