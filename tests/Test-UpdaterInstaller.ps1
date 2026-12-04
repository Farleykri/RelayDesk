[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'updater-installer'
$source = Join-Path $testRoot 'UpdaterInstallerFixture.cs'
$binary = Join-Path $testRoot 'UpdaterInstallerFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using RelayDesk;

internal static class UpdaterInstallerFixture
{
    private static int assertions;
    private static int fixtures;
    private static string root;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private sealed class Fixture
    {
        internal string Store, Stage, Install, Request, Helper;
        internal Dictionary<string, object> Value;
        internal string DesktopHash, McpHash;
        internal Fixture()
        {
            string folder = Path.Combine(root, (++fixtures).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Store = Path.Combine(folder, "data"); Install = Path.Combine(folder, "app");
            Stage = Path.Combine(Store, "updates", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Install); Directory.CreateDirectory(Path.Combine(Stage, "payload"));
            string source = typeof(UpdaterInstallerFixture).Assembly.Location;
            foreach (string name in new[] { "RelayDesk.exe", "RelayDesk-mcp.exe" })
            {
                File.Copy(source, Path.Combine(Install, name));
                File.WriteAllBytes(Path.Combine(Stage, "payload", name), File.ReadAllBytes(source).Concat(Encoding.ASCII.GetBytes("fixture-new-" + name)).ToArray());
            }
            Helper = Path.Combine(Stage, "RelayDesk-update-helper.exe"); File.Copy(source, Helper);
            File.WriteAllText(Path.Combine(Store, "profiles.json"), "fixture local data must stay unchanged");
            File.WriteAllText(Path.Combine(Install, "README.md"), "fixture unrelated app file must stay unchanged");
            DesktopHash = Hash(Path.Combine(Install, "RelayDesk.exe")); McpHash = Hash(Path.Combine(Install, "RelayDesk-mcp.exe"));
            Value = new Dictionary<string, object>
            {
                { "schema", 1 }, { "version", "2.3.0" }, { "installDirectory", Install }, { "stageDirectory", Stage },
                { "desktopPid", Int32.MaxValue }, { "desktopStartedUtcTicks", DateTime.UtcNow.Ticks }, { "mcpProcesses", new object[0] },
                { "files", new object[]
                    {
                        new Dictionary<string, object> { { "name", "RelayDesk.exe" }, { "sha256", Hash(Path.Combine(Stage, "payload", "RelayDesk.exe")) } },
                        new Dictionary<string, object> { { "name", "RelayDesk-mcp.exe" }, { "sha256", Hash(Path.Combine(Stage, "payload", "RelayDesk-mcp.exe")) } }
                    }
                }
            };
            Request = Path.Combine(Stage, "request.json"); Write();
        }
        internal void Write() { File.WriteAllText(Request, Json.Serialize(Value), new UTF8Encoding(false)); }
        internal UpdateInstaller.InstallPlan Read() { Write(); return UpdateInstaller.ReadPlan(Request, Helper, Store); }
        internal void Desktop(Process process) { Value["desktopPid"] = process.Id; Value["desktopStartedUtcTicks"] = process.StartTime.ToUniversalTime().Ticks; }
        internal void Unchanged()
        {
            Assert(Hash(Path.Combine(Install, "RelayDesk.exe")) == DesktopHash && Hash(Path.Combine(Install, "RelayDesk-mcp.exe")) == McpHash, "Unapproved or failed update changed installed binaries.");
            UntouchedData();
        }
        internal void UntouchedData()
        {
            Assert(File.ReadAllText(Path.Combine(Store, "profiles.json")) == "fixture local data must stay unchanged" && File.ReadAllText(Path.Combine(Install, "README.md")) == "fixture unrelated app file must stay unchanged", "The installer changed local data or a nonallowlisted application file.");
        }
    }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (InvalidDataException) { rejected = true; } catch (IOException) { rejected = true; } catch (ArgumentException) { rejected = true; }
        Assert(rejected, message);
    }
    private static string Hash(string path)
    {
        using (var input = File.OpenRead(path)) using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }
    private static Process Start(string executable, params string[] args)
    {
        return Process.Start(new ProcessStartInfo(executable, String.Join(" ", args.Select(Platform.QuoteArgument))) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable) });
    }
    private static void Stop(Process process)
    {
        if (process == null) return;
        if (!process.HasExited) { process.Kill(); process.WaitForExit(3000); }
        process.Dispose();
    }
    private static void Wait(Func<bool> condition, string message)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(12);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(20);
        Assert(condition(), message);
    }
    private static Dictionary<string, object> ReadState(string path) { return Json.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>; }
    internal static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--worker") { Platform.DataDirectoryOverride = args[1]; return UpdateInstaller.Run(args[2]); }
        if (args.Length == 2 && (args[0] == "--gui" || args[0] == "--mcp"))
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(45);
            while (!File.Exists(args[1]) && DateTime.UtcNow < deadline) Thread.Sleep(10);
            return 0;
        }
        if (args.Length == 0 || args.Length == 2 && args[0] == "--data-dir")
        {
            string executable = Process.GetCurrentProcess().MainModule.FileName;
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(executable), "restart.probe"), Hash(executable));
            return 0;
        }
        root = args[0];
        try
        {
            Plans(); InstallAndRollback(); FullHandoff(); FullRollback(); RejectedWorkers(); Junctions();
            Console.WriteLine("RelayDesk update installer checks passed (" + assertions + " assertions; isolated files and fixture child processes only).");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void Plans()
    {
        var valid = new Fixture();
        Assert(valid.Read().Hashes.Count == 2, "A valid local update plan was rejected.");
        foreach (Action<Fixture> mutate in new Action<Fixture>[]
        {
            value => value.Value["schema"] = "1",
            value => value.Value["version"] = "latest",
            value => value.Value["stageDirectory"] = value.Stage + "-other",
            value => value.Value["installDirectory"] = @"\\example.invalid\share",
            value => value.Value["files"] = new object[0],
            value => ((Dictionary<string, object>)((object[])value.Value["files"])[0])["name"] = "../RelayDesk.exe",
            value => ((Dictionary<string, object>)((object[])value.Value["files"])[0])["sha256"] = "bad",
            value => ((Dictionary<string, object>)((object[])value.Value["files"])[1])["name"] = "RelayDesk.exe",
            value => value.Value["mcpProcesses"] = new object[] { new Dictionary<string, object> { { "pid", Int32.MaxValue }, { "startedUtcTicks", DateTime.UtcNow.Ticks } } },
            value => value.Value["extra"] = "not allowed"
        })
        {
            var invalid = new Fixture(); mutate(invalid); Reject(() => invalid.Read(), "An invalid update plan was accepted."); invalid.Unchanged();
        }
        Reject(() => UpdateInstaller.ReadPlan(valid.Request, Path.Combine(valid.Stage, "other.exe"), valid.Store), "The installer accepted an unexpected helper executable name.");
        Reject(() => UpdateInstaller.ReadPlan(Path.Combine(valid.Stage, "other.json"), valid.Helper, valid.Store), "The installer accepted a request outside its exact staged request path.");
        Reject(() => UpdateInstaller.ReadPlan(valid.Request, valid.Helper, valid.Store + "-other"), "The installer accepted staging outside the selected local store.");
        var oversized = new Fixture(); File.WriteAllText(oversized.Request, new String(' ', 65537));
        Reject(() => UpdateInstaller.ReadPlan(oversized.Request, oversized.Helper, oversized.Store), "An oversized update request was accepted.");
        Assert(UpdatePathSafety.IsCloudPlaceholder(0x9000001A) && UpdatePathSafety.IsCloudPlaceholder(0x9000101A) && !UpdatePathSafety.IsCloudPlaceholder(0xA0000003) && !UpdatePathSafety.IsCloudPlaceholder(0xA000000C), "Cloud placeholder compatibility allowed a junction or symbolic link.");
    }
    private static void InstallAndRollback()
    {
        var success = new Fixture(); var plan = success.Read(); bool replacing = false;
        UpdateInstaller.InstallFiles(plan, () => replacing = true, () => { throw new InvalidOperationException("Successful install must not call rollback."); });
        Assert(replacing && Hash(Path.Combine(success.Install, "RelayDesk.exe")) == plan.Hashes["RelayDesk.exe"] && Hash(Path.Combine(success.Install, "RelayDesk-mcp.exe")) == plan.Hashes["RelayDesk-mcp.exe"], "The installer did not replace and verify both allowlisted binaries.");
        Assert(Hash(Path.Combine(success.Stage, "rollback", "RelayDesk.exe")) == success.DesktopHash && Hash(Path.Combine(success.Stage, "rollback", "RelayDesk-mcp.exe")) == success.McpHash, "Original rollback copies were missing or changed.");
        success.UntouchedData();
        var rollback = new Fixture(); bool restored = false;
        using (var held = new FileStream(Path.Combine(rollback.Install, "RelayDesk-mcp.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Reject(() => UpdateInstaller.InstallFiles(rollback.Read(), () => { }, () => restored = true), "A locked second application binary did not fail installation.");
        Assert(restored, "A failure after the first replacement did not report successful rollback."); rollback.Unchanged();
        var tampered = new Fixture(); var original = tampered.Read();
        File.AppendAllText(Path.Combine(tampered.Stage, "payload", "RelayDesk-mcp.exe"), "unexpected change");
        Reject(() => UpdateInstaller.InstallFiles(original, () => { throw new InvalidOperationException("Tampered payload reached replacement."); }, () => { }), "A changed staged payload reached installation.");
        tampered.Unchanged();
    }
    private static void FullHandoff()
    {
        var value = new Fixture();
        Process gui = null, mcp = null, helper = null;
        string close = Path.Combine(value.Stage, "close.fixture");
        try
        {
            gui = Start(Path.Combine(value.Install, "RelayDesk.exe"), "--gui", close);
            mcp = Start(Path.Combine(value.Install, "RelayDesk-mcp.exe"), "--mcp", Path.Combine(value.Stage, "mcp-stop.fixture"));
            value.Desktop(gui);
            value.Value["mcpProcesses"] = new object[] { new Dictionary<string, object> { { "pid", mcp.Id }, { "startedUtcTicks", mcp.StartTime.ToUniversalTime().Ticks } } };
            value.Write();
            helper = Start(value.Helper, "--worker", value.Store, value.Request);
            string readyPath = Path.Combine(value.Stage, "ready.json");
            Wait(() => File.Exists(readyPath) || helper.HasExited, "The approved helper did not report readiness.");
            Assert(File.Exists(readyPath), "The approved update helper exited before handoff.");
            var ready = ReadState(readyPath);
            Assert((bool)ready["ready"] && (int)ready["helperPid"] == helper.Id && !mcp.HasExited, "Ready handoff was invalid or stopped MCP before the desktop exited.");
            var competing = new Fixture(); competing.Value["installDirectory"] = value.Install; competing.Desktop(gui); competing.Write();
            using (Process other = Start(competing.Helper, "--worker", competing.Store, competing.Request))
            {
                Assert(other.WaitForExit(8000) && other.ExitCode != 0 && !File.Exists(Path.Combine(competing.Stage, "ready.json")) && !helper.HasExited, "A concurrent helper acquired the same installation folder.");
            }
            value.Unchanged();
            File.WriteAllText(close, "close the fixture desktop");
            Assert(helper.WaitForExit(12000) && helper.ExitCode == 0, "The approved update helper did not finish successfully.");
            Assert(mcp.WaitForExit(1000), "The approved original MCP helper was not stopped after desktop exit.");
            var result = ReadState(Path.Combine(value.Stage, "result.json"));
            Assert((bool)result["success"] && (string)result["version"] == "2.3.0", "The successful installer outcome was not recorded.");
            var plan = value.Read();
            Assert(Hash(Path.Combine(value.Install, "RelayDesk.exe")) == plan.Hashes["RelayDesk.exe"] && Hash(Path.Combine(value.Install, "RelayDesk-mcp.exe")) == plan.Hashes["RelayDesk-mcp.exe"], "The live handoff did not install both approved payloads.");
            string restart = Path.Combine(value.Install, "restart.probe");
            Wait(() => File.Exists(restart) && File.ReadAllText(restart) == plan.Hashes["RelayDesk.exe"], "The installed desktop was not restarted.");
            Assert(File.ReadAllText(restart) == plan.Hashes["RelayDesk.exe"], "The installer restarted an executable other than the updated desktop.");
            value.UntouchedData();
        }
        finally { Stop(helper); Stop(gui); Stop(mcp); }
    }
    private static void RejectedWorkers()
    {
        foreach (string reason in new[] { "payload", "pid", "helper", "path", "oversized" })
        {
            var value = new Fixture(); Process gui = null, helper = null;
            try
            {
                gui = Start(reason == "path" ? typeof(UpdaterInstallerFixture).Assembly.Location : Path.Combine(value.Install, "RelayDesk.exe"), "--gui", Path.Combine(value.Stage, "never-close.fixture"));
                value.Desktop(gui);
                if (reason == "pid") value.Value["desktopStartedUtcTicks"] = gui.StartTime.ToUniversalTime().Ticks + 1;
                if (reason == "payload") File.AppendAllText(Path.Combine(value.Stage, "payload", "RelayDesk.exe"), "tampered");
                if (reason == "helper") File.AppendAllText(value.Helper, "not the installed trusted helper");
                if (reason == "oversized") using (var oversized = new FileStream(Path.Combine(value.Stage, "payload", "RelayDesk.exe"), FileMode.Open, FileAccess.Write)) oversized.SetLength(33554433);
                value.Write();
                helper = Start(value.Helper, "--worker", value.Store, value.Request);
                Assert(helper.WaitForExit(8000) && helper.ExitCode != 0 && !File.Exists(Path.Combine(value.Stage, "ready.json")) && !gui.HasExited, "An invalid helper, PID identity or payload reached readiness or closed the desktop.");
                value.Unchanged();
            }
            finally { Stop(helper); Stop(gui); }
        }
    }
    private static void Junctions()
    {
        var value = new Fixture(); string link = Path.Combine(Path.GetDirectoryName(value.Install), "linked-app");
        using (Process junction = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J " + Platform.QuoteArgument(link) + " " + Platform.QuoteArgument(value.Install)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
        {
            junction.StandardOutput.ReadToEnd(); junction.StandardError.ReadToEnd(); junction.WaitForExit();
            Assert(junction.ExitCode == 0, "The isolated junction fixture could not be created.");
        }
        value.Value["installDirectory"] = link;
        Reject(() => value.Read(), "An installation directory junction escaped update path checks."); value.Unchanged();
    }
    private static void FullRollback()
    {
        var value = new Fixture(); Process gui = null, helper = null;
        string close = Path.Combine(value.Stage, "close.fixture");
        try
        {
            gui = Start(Path.Combine(value.Install, "RelayDesk.exe"), "--gui", close);
            value.Desktop(gui); value.Write();
            using (var locked = new FileStream(Path.Combine(value.Install, "RelayDesk-mcp.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                helper = Start(value.Helper, "--worker", value.Store, value.Request);
                string ready = Path.Combine(value.Stage, "ready.json");
                Wait(() => File.Exists(ready) || helper.HasExited, "The rollback fixture did not reach handoff.");
                Assert(File.Exists(ready), "The rollback fixture exited before approved desktop shutdown.");
                File.WriteAllText(close, "close the fixture desktop");
                Assert(helper.WaitForExit(12000) && helper.ExitCode != 0, "A locked second target was incorrectly reported as an installed update.");
            }
            value.Unchanged();
            var result = ReadState(Path.Combine(value.Stage, "result.json"));
            Assert(!(bool)result["success"] && ((string)result["message"]).Contains("restored"), "Rollback did not record a clear failed-install outcome.");
            string restart = Path.Combine(value.Install, "restart.probe");
            Wait(() => File.Exists(restart) && File.ReadAllText(restart) == value.DesktopHash, "The restored original desktop was not restarted.");
            Assert(File.ReadAllText(restart) == value.DesktopHash, "Rollback restarted a partial update instead of the original desktop.");
        }
        finally { Stop(helper); Stop(gui); }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:UpdaterInstallerFixture `
    /reference:System.Web.Extensions.dll /reference:System.Security.dll "/out:$binary" `
    (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\UpdatePathSafety.cs') (Join-Path $project 'src\UpdateInstaller.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Update installer fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Update installer checks failed.' }
Write-Output "Isolated update installer data: $testRoot"
