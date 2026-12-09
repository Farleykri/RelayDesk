[CmdletBinding()]
param([string]$Executable)
$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'automatic-snapshots'
$source = Join-Path $testRoot 'AutomaticSnapshotsFixture.cs'
$binary = Join-Path $testRoot 'AutomaticSnapshotsFixture.exe'
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

internal static class AutomaticSnapshotsFixture
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static Assembly app;
    private static string root;
    private static int assertions;
    private static int approvals;
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static void SetField(object value, string name, object data) { value.GetType().GetField(name, Flags).SetValue(value, data); }
    private static void Property(object value, string name, object data) { value.GetType().GetProperty(name, Flags).SetValue(value, data, null); }
    private static object Call(object value, string name, params object[] args) { return value.GetType().GetMethod(name, Flags).Invoke(value, args); }
    private static object Static(string type, string name, params object[] args) { return app.GetType(type, true).GetMethod(name, Flags).Invoke(null, args); }
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static Dictionary<string, object> Args(params object[] pairs) { var value = new Dictionary<string, object>(); for (int i = 0; i < pairs.Length; i += 2) value.Add((string)pairs[i], pairs[i + 1]); return value; }
    private static Exception Cause(Exception error) { while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException; return error; }
    private static void Reject(Action action, string message) { bool denied = false; try { action(); } catch (Exception error) { if (!(Cause(error) is InvalidOperationException) && !(Cause(error) is ArgumentException)) throw; denied = true; } Check(denied, message); }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static DependencyObject Find(DependencyObject node, string id)
    {
        if (AutomationProperties.GetAutomationId(node) == id) return node;
        foreach (object child in LogicalTreeHelper.GetChildren(node)) { var dependency = child as DependencyObject; if (dependency != null) { DependencyObject found = Find(dependency, id); if (found != null) return found; } }
        return null;
    }

    private sealed class Session : IDisposable
    {
        internal readonly object Window;
        internal readonly object Profile;
        internal readonly object Identity;
        internal readonly string HostId;
        private readonly object terminal;
        private readonly FileStream input;
        private readonly string inputPath;
        internal Session()
        {
            Profile = Activator.CreateInstance(app.GetType("RelayDesk.HostProfile", true));
            HostId = Guid.NewGuid().ToString("N");
            Property(Profile, "Id", HostId); Property(Profile, "Name", "Snapshot fixture"); Property(Profile, "Address", "192.0.2.42"); Property(Profile, "User", "fixture");
            Property(Profile, "AgentCommandMode", "full"); Property(Profile, "AutoConfigSnapshots", true); Property(Profile, "ConfigSnapshotCommand", "show configuration");
            Window = Activator.CreateInstance(app.GetType("RelayDesk.LiveSshWindow", true), Flags, null, new[] { Profile }, null);
            terminal = Field(Window, "terminal");
            inputPath = Path.Combine(root, HostId + ".input"); input = new FileStream(inputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            SetField(terminal, "input", input); SetField(terminal, "running", true); SetField(Window, "terminalStarted", true);
            var window = (Window)Window; window.ShowActivated = false; window.ShowInTaskbar = false; window.Opacity = 0; window.Left = -20000; window.Top = -20000;
            window.Show(); Feed("fixture.1 # ", true); Call(Window, "ToggleSharing"); Identity = Field(Window, "shareIdentity");
            Check(Identity != null, "Synthetic terminal could not be shared.");
        }
        internal void Feed(string text, bool pump = true) { Call(Window, "QueueOutput", text); Call(Window, "DrainOutput"); if (pump) Pump(); }
        internal Dictionary<string, object> Control(string operation, Dictionary<string, object> fields) { return (Dictionary<string, object>)Call(Window, "ControlForAgent", Identity, operation, fields); }
        internal Dictionary<string, object> Start() { return Control("start", Args("command", "configure vlan fixture tag 2")); }
        internal string Sent { get { input.Flush(); using (var stream = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var reader = new StreamReader(stream, Encoding.UTF8)) return reader.ReadToEnd(); } }
        internal IList Snapshots { get { return (IList)Static("RelayDesk.LocalHistory", "ReadSnapshots", HostId); } }
        public void Dispose() { SetField(terminal, "running", false); Call(Window, "CloseTerminal"); ((Window)Window).Close(); input.Dispose(); Pump(); }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        app = Assembly.LoadFrom(args[0]); root = args[1]; app.GetType("RelayDesk.Platform", true).GetProperty("DataDirectoryOverride").SetValue(null, root, null);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs unused)
        {
            var window = sender as Window; if (window == null) return;
            if (Find(window, "CommandApprovalText") == null) return;
            window.Opacity = 0; window.ShowInTaskbar = false;
            string disclosure = ((TextBox)Find(window, "CommandApprovalText")).Text;
            Check(disclosure.Contains("show configuration") && disclosure.Contains("configure vlan fixture tag 2") && disclosure.Contains("Before") && disclosure.Contains("After"), "Compound approval omitted a snapshot command or stage.");
            approvals++; ((Button)Find(window, "ApproveCommand")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }));
        try
        {
            object profile = Activator.CreateInstance(app.GetType("RelayDesk.HostProfile", true));
            Check(!(bool)profile.GetType().GetProperty("AutoConfigSnapshots").GetValue(profile, null), "Automatic snapshots are not opt-in.");
            Property(profile, "AutoConfigSnapshots", true); Reject(() => Static("RelayDesk.Platform", "NormalizeHostOptions", profile), "Enabled snapshots accepted a missing command.");
            Property(profile, "ConfigSnapshotCommand", "show\nconfiguration"); Reject(() => Static("RelayDesk.Platform", "NormalizeHostOptions", profile), "Snapshot command accepted terminal controls.");
            TestCompleteSequence(); TestPagedAndInteractive(); TestBeforeFailure(); TestAfterFailure(); TestTakeover();
            TestManyPages(); TestDiagnosticPolicy(); TestChangedHostOptions();
            Console.WriteLine("PASS: " + assertions + " automatic snapshot assertions; synthetic terminal input/output, no SSH or real configuration.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(Cause(error)); return 1; }
        finally { application.Shutdown(); }
    }

    private static void TestCompleteSequence()
    {
        using (var session = new Session())
        {
            int count = approvals;
            var started = session.Start(); string id = (string)started["requestId"];
            Check(approvals == count + 1 && session.Sent == "show configuration\r", "One compound approval did not start only the before capture.");
            Reject(() => session.Control("start", Args("command", "show version")), "A second agent command interleaved with the before snapshot.");
            session.Feed("show configuration\r\nconfigure vlan fixture tag 1\r\nfixture.2 # ");
            Check(session.Snapshots.Count == 1 && session.Sent == "show configuration\rconfigure vlan fixture tag 2\r", "The change was not sent after its persisted baseline.");
            session.Feed("configure vlan fixture tag 2\r\nDone\r\nfixture.3 # ");
            Check(session.Sent.EndsWith("show configuration\r", StringComparison.Ordinal), "A completed command did not start its after snapshot.");
            session.Feed("show configuration\r\nconfigure vlan fixture tag 2\r\nfixture.4 # ");
            var result = session.Control("request", Args("requestId", id));
            Check((string)result["state"] == "complete" && (string)result["snapshotStatus"] == "complete" && result["error"] == null, "The completed sequence did not retain the command result.");
            Check(result["beforeSnapshotId"] != null && result["afterSnapshotId"] != null && session.Snapshots.Count == 2, "The result omitted saved snapshot identities.");
            foreach (object snapshot in session.Snapshots)
            {
                string text = (string)snapshot.GetType().GetProperty("Text").GetValue(snapshot, null);
                Check(!text.Contains("fixture."), "Prompt counters polluted saved configuration: " + text);
            }
            bool diff = false;
            foreach (Window window in Application.Current.Windows)
            {
                var text = Find(window, "AutomaticSnapshotDiff") as TextBox;
                if (text != null) diff = text.Text.Contains("- configure vlan fixture tag 1") && text.Text.Contains("+ configure vlan fixture tag 2");
            }
            Check(diff, "The before/after configuration diff was not shown locally.");
        }
    }

    private static void TestPagedAndInteractive()
    {
        using (var session = new Session())
        {
            var started = session.Start();
            session.Feed("show configuration\r\nfirst configuration page\r\n--More--");
            Check(session.Sent == "show configuration\r ", "Snapshot paging did not send exactly one continuation.");
            session.Feed("\r\nlast configuration page\r\nfixture.2 # ");
            Check(session.Snapshots.Count == 1, "A paged baseline was not saved.");
            session.Feed("configure vlan fixture tag 2\r\nContinue [y/n]: ");
            var result = session.Control("request", Args("requestId", started["requestId"]));
            Check((string)result["state"] == "confirmation" && (string)result["snapshotStatus"] == "incomplete", "Interactive completion was mislabeled as a complete snapshot sequence.");
            Check(!session.Sent.EndsWith("show configuration\r", StringComparison.Ordinal), "The after snapshot was sent into an interactive prompt.");
            Reject(() => session.Control("text", Args("text", "yes", "submit", true)), "Interactive text bypassed configured snapshot coverage.");
        }
    }

    private static void TestBeforeFailure()
    {
        using (var session = new Session())
        {
            var started = session.Start(); SetField(Field(session.Window, "activeRequest"), "Truncated", true);
            session.Feed("show configuration\r\nincomplete configuration\r\nfixture.2 # ");
            var result = session.Control("request", Args("requestId", started["requestId"]));
            Check((string)result["state"] == "error" && (string)result["snapshotStatus"] == "incomplete" && ((string)result["error"]).Contains("not sent"), "A failed baseline did not stop its change.");
            Check(session.Sent == "show configuration\r" && session.Snapshots.Count == 0, "Truncated baseline allowed a change or complete snapshot.");
        }
    }

    private static void TestAfterFailure()
    {
        using (var session = new Session())
        {
            var started = session.Start(); session.Feed("show configuration\r\noriginal configuration\r\nfixture.2 # ");
            session.Feed("configure vlan fixture tag 2\r\nDone\r\nfixture.3 # ");
            SetField(Field(session.Window, "activeRequest"), "Truncated", true);
            session.Feed("show configuration\r\npartial after configuration\r\nfixture.4 # ");
            var result = session.Control("request", Args("requestId", started["requestId"]));
            Check((string)result["state"] == "complete" && result["error"] == null && (string)result["snapshotStatus"] == "incomplete", "Failed after capture overwrote the actual command result.");
            Check(((string)result["output"]).Contains("Done") && ((string)result["output"]).Contains("snapshots incomplete") && session.Snapshots.Count == 1, "An incomplete comparison lost command output or saved a partial after snapshot.");
        }
    }

    private static void TestTakeover()
    {
        using (var session = new Session())
        {
            var started = session.Start();
            session.Feed("show configuration\r\noriginal configuration\r\nfixture.2 # ", false);
            Call(session.Window, "TakeOverForTyping"); Pump();
            Check(session.Sent == "show configuration\r" && Field(session.Window, "automaticSnapshotRun") == null, "Taking control allowed a queued agent change to run.");
            var requests = (IDictionary)Field(session.Window, "requests"); object request = requests[started["requestId"]];
            Check((string)Field(request, "Status") == "canceled" && (string)Field(request, "SnapshotStatus") == "canceled", "Taking control did not cancel the retained outer request.");
        }
    }

    private static void TestManyPages()
    {
        using (var session = new Session())
        {
            var started = session.Start(); string id = (string)started["requestId"];
            for (int page = 0; page < 70; page++)
                session.Feed((page == 0 ? "show configuration\r\n" : "\r\n") + "configuration page " + page + "\r\n--More--");
            Check(((IDictionary)Field(session.Window, "requests")).Contains(id), "Paging discarded the outer command request before the baseline finished.");
            var running = session.Control("request", Args("requestId", id));
            Check((string)running["state"] == "snapshot_before", "The outer request could not be polled during a long paged snapshot.");
            session.Feed("\r\nlast configuration page\r\nfixture.2 # ");
            Check(session.Snapshots.Count == 1 && session.Sent.EndsWith("configure vlan fixture tag 2\r", StringComparison.Ordinal), "A complete long baseline did not release its approved change.");
            session.Feed("configure vlan fixture tag 2\r\nDone\r\nfixture.3 # ");
            session.Feed("show configuration\r\nafter configuration\r\nfixture.4 # ");
            var result = session.Control("request", Args("requestId", id));
            Check((string)result["state"] == "complete" && (string)result["snapshotStatus"] == "complete", "Long snapshot paging lost the final outer result.");
        }
    }

    private static void TestDiagnosticPolicy()
    {
        using (var session = new Session())
        {
            Property(session.Profile, "AgentCommandMode", "diagnostics"); Property(session.Profile, "DeviceType", "linux");
            Property(session.Profile, "ConfigSnapshotCommand", "cat /etc/fixture.conf");
            int count = approvals;
            Reject(() => session.Control("start", Args("command", "uptime")), "An automatic snapshot bypassed the diagnostic command allowlist.");
            Check(session.Sent.Length == 0 && approvals == count && session.Snapshots.Count == 0, "A disallowed configuration command was approved or sent.");
        }
    }

    private static void TestChangedHostOptions()
    {
        using (var session = new Session())
        {
            var started = session.Start();
            session.Feed("show configuration\r\noriginal configuration\r\nfixture.2 # ", false);
            object changed = Static("RelayDesk.Platform", "CopyProfile", session.Profile);
            Property(changed, "ConfigSnapshotCommand", "show different-configuration");
            Call(session.Window, "ApplyHostOptions", changed); Pump();
            Check(session.Sent == "show configuration\r" && Field(session.Window, "automaticSnapshotRun") == null, "A changed host policy allowed a queued approved change to run.");
            object request = ((IDictionary)Field(session.Window, "requests"))[started["requestId"]];
            Check((string)Field(request, "Status") == "canceled" && (string)Field(request, "SnapshotStatus") == "canceled", "Changing snapshot settings did not cancel the outer request.");
        }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Xaml.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" $source
if ($LASTEXITCODE -ne 0) { throw 'Automatic snapshot fixture compilation failed.' }
& $binary $Executable $testRoot
if ($LASTEXITCODE -ne 0) { throw "Automatic snapshot checks failed. Isolated fixtures retained at $testRoot" }
Write-Output "Isolated automatic snapshot fixtures retained at $testRoot"
