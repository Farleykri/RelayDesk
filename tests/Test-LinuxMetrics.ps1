$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'linux-metrics'
$source = Join-Path $testRoot 'MetricsFixture.cs'
$binary = Join-Path $testRoot 'MetricsFixture.exe'
@'
using System;
using System.IO;
using System.Linq;
using System.Threading;
using RelayDesk;
internal static class MetricsFixture
{
    private static int assertions;
    private const string Sample = "relaydesk.uptime: 100\nrelaydesk.cpu_total: 1000\nrelaydesk.cpu_idle: 500\nrelaydesk.memory_total: 8000\nrelaydesk.memory_available: 2000\nrelaydesk.network_rx: 10240\nrelaydesk.network_tx: 20480\n";
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        var first = LinuxMetricsSample.Parse(Sample);
        Check(first.Describe(null).Contains("sampling") && first.Describe(null).Contains("RAM 75.0%"), "First sample fabricated counter rates or misreported memory.");
        var second = LinuxMetricsSample.Parse(Sample.Replace("uptime: 100", "uptime: 110").Replace("total: 1000", "total: 1200").Replace("idle: 500", "idle: 600").Replace("rx: 10240", "rx: 20480").Replace("tx: 20480", "tx: 40960"));
        string status = second.Describe(first);
        Check(status.Contains("CPU 50.0%") && status.Contains("RX 1.0 KiB/s") && status.Contains("TX 2.0 KiB/s"), "CPU/network deltas were incorrect.");
        Check(first.Describe(second).Contains("sampling"), "Reset counters produced misleading rates.");
        foreach (string bad in new[] { Sample.Replace("uptime: 100", "uptime: NaN"), Sample.Replace("uptime: 100", "uptime: -1"), Sample.Replace("cpu_idle: 500", "cpu_idle: 9000"), Sample.Replace("memory_available: 2000", "memory_available: 9000"), Sample.Replace("network_rx: 10240", "network_rx: -1"), Sample + "relaydesk.uptime: 1\n", "banner\n" + Sample, Sample.Replace("relaydesk.cpu_idle: 500\n", ""), new string('x', 8193) })
            Reject(() => LinuxMetricsSample.Parse(bad), "Malformed metrics were accepted.");
        var profile = new HostProfile { Address = "192.0.2.12", User = "fixture", Port = 2222, DeviceType = "linux" };
        var arguments = LinuxMetrics.Arguments(profile);
        foreach (string required in new[] { "-F", "none", "-n", "-T", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oPasswordAuthentication=no", "-oKbdInteractiveAuthentication=no", "-oProxyCommand=none", "-oProxyJump=none", "-oClearAllForwardings=yes", "-oPermitLocalCommand=no", "-oPreferredAuthentications=publickey", "2222", "fixture" }) Check(arguments.Contains(required), "Missing SSH restriction: " + required);
        Check(arguments[arguments.Count - 2] == profile.Address && arguments.Last() == LinuxMetrics.Command, "Metrics used a different endpoint or command.");
        string key = Path.Combine(args[0], "synthetic-key"); File.WriteAllText(key, "synthetic fixture, not a credential");
        profile.IdentityFile = key; arguments = LinuxMetrics.Arguments(profile);
        Check(arguments.Contains(Path.GetFullPath(key)) && arguments.Contains("-oIdentitiesOnly=yes"), "Configured identity was not honored.");
        profile.JumpHost = "fixture@192.0.2.20"; Reject(() => LinuxMetrics.Arguments(profile), "Metrics bypassed the configured jump route."); profile.JumpHost = null;
        profile.PuttySession = "fixture"; Reject(() => LinuxMetrics.Arguments(profile), "Metrics accepted an opaque PuTTY route."); profile.PuttySession = null;
        profile.DeviceType = "switch-engine"; Reject(() => LinuxMetrics.Arguments(profile), "Metrics accepted a known non-Linux host."); profile.DeviceType = "linux";
        profile.IdentityFile = "C:\\fixture$unsafe.key"; Reject(() => LinuxMetrics.Arguments(profile), "SSH identity expansion was accepted."); profile.IdentityFile = null;
        using (var cancellation = new CancellationTokenSource()) { cancellation.Cancel(); bool canceled = false; try { LinuxMetrics.Read(profile, cancellation.Token); } catch (OperationCanceledException) { canceled = true; } Check(canceled, "Canceled sampling could launch SSH."); }
        Console.WriteLine("RelayDesk Linux metrics: " + assertions + " parsing, rate, route, identity and cancellation checks passed without SSH."); return 0;
    }
    private static void Reject(Action action, string message) { bool failed = false; try { action(); } catch (Exception error) { if (!(error is InvalidDataException) && !(error is InvalidOperationException)) throw; failed = true; } Check(failed, message); }
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
try {
    & (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /langversion:5 /target:exe /warnaserror+ /r:System.Security.dll /r:System.Web.Extensions.dll "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LinuxMetrics.cs') $source
    if ($LASTEXITCODE -ne 0) { throw 'Linux metrics fixture compilation failed.' }
    & $binary $testRoot
    if ($LASTEXITCODE -ne 0) { throw 'Linux metrics checks failed.' }
}
finally { Remove-RelayDeskTestDirectory $testRoot }
