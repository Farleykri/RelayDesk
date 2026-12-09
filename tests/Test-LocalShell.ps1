[CmdletBinding()]
param([switch]$Native)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'local-shell'
$source = Join-Path $testRoot 'LocalShellFixture.cs'
$binary = Join-Path $testRoot 'LocalShellFixture.exe'
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal static class Workbench { internal static void UseDarkTitle(Window window) { } }
    internal sealed class LiveSshWindow
    {
        internal bool IsClosed;
        internal bool IsShared;
        internal bool IsAgentActive { get { return false; } }
        internal string AgentAccessStatus { get { return IsClosed ? "closed" : "ready"; } }
        internal event EventHandler StatusChanged;
        internal UIElement TakeSessionContent() { return new Grid(); }
        internal void StartEmbeddedSession() { }
        internal void CloseEmbeddedSession() { IsClosed = true; IsShared = false; if (StatusChanged != null) StatusChanged(this, EventArgs.Empty); }
        internal void ApplyHostOptions(HostProfile profile) { }
        internal void OnAppLocked(bool disconnect) { IsShared = false; }
        internal void OnAppUnlocked() { }
    }
}

internal static class LocalShellFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int assertions;
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static object Call(object value, string name, params object[] arguments) { return value.GetType().GetMethod(name, Flags).Invoke(value, arguments); }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static void Until(Func<bool> condition, string message) { var timer = Stopwatch.StartNew(); while (!condition() && timer.ElapsedMilliseconds < 5000) { Pump(); Thread.Sleep(5); } Check(condition(), message); }
    private static T Find<T>(DependencyObject node, string id) where T : DependencyObject
    {
        if (AutomationProperties.GetAutomationId(node) == id) return (T)node;
        foreach (object child in LogicalTreeHelper.GetChildren(node)) { var dependency = child as DependencyObject; if (dependency != null) { T found = Find<T>(dependency, id); if (found != null) return found; } }
        return null;
    }
    private sealed class FakeShell : ILocalShellTransport
    {
        private readonly object gate = new object();
        internal readonly ManualResetEvent Opening = new ManualResetEvent(false);
        internal readonly ManualResetEvent ReleaseOpen = new ManualResetEvent(true);
        internal readonly ManualResetEvent Disposed = new ManualResetEvent(false);
        internal bool FailStart;
        internal int Starts;
        internal readonly List<string> Input = new List<string>();
        public event Action<string> Output;
        public event Action Exited;
        public bool IsRunning { get; private set; }
        public void Start() { lock (gate) { Starts++; Opening.Set(); ReleaseOpen.WaitOne(); if (FailStart) throw new IOException("Synthetic shell start failure"); IsRunning = true; } }
        public void Send(string text) { lock (gate) { if (!IsRunning) throw new IOException("Synthetic shell is closed"); Input.Add(text); } }
        public void Dispose() { lock (gate) { IsRunning = false; Disposed.Set(); } }
        internal string Written { get { lock (gate) return String.Concat(Input); } }
        internal void Emit(string text) { Action<string> callback = Output; if (callback != null) callback(text); }
        internal void Exit() { IsRunning = false; Action callback = Exited; if (callback != null) callback(); }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0]; AppLock.InitializeDesktop();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            TestFixedShells(); TestController(); TestMixedWorkspace(); TestFailedAndCanceledStart(); TestLock();
            if (args.Length > 1 && args[1] == "native") TestNativeLifecycle();
            Console.WriteLine("PASS: " + assertions + " local-shell/workspace assertions; fake transports" + (args.Length > 1 ? " plus native cmd startup/close with no commands sent." : "; no real shell commands or SSH."));
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { application.Shutdown(); AppLock.DisposeDesktop(); }
    }

    private static void TestFixedShells()
    {
        bool denied = false; try { SshTerminal.CreateLocalShell("C:\\arbitrary.exe"); } catch (ArgumentException) { denied = true; }
        Check(denied, "An arbitrary local executable was accepted as a shell.");
        using (SshTerminal shell = SshTerminal.CreateLocalShell("cmd"))
        {
            Check((string)Field(shell, "executable") == Path.Combine(Environment.SystemDirectory, "cmd.exe"), "Command Prompt did not use the fixed Windows executable.");
            Check(((string)Field(shell, "commandLine")).EndsWith(" /D", StringComparison.Ordinal) && Field(shell, "process") == null, "A shell factory started a process or enabled cmd AutoRun.");
        }
        using (SshTerminal shell = SshTerminal.CreateLocalShell("powershell"))
            Check(((string)Field(shell, "commandLine")).EndsWith(" -NoLogo -NoProfile", StringComparison.Ordinal) && Field(shell, "process") == null, "Windows PowerShell could run startup profiles or started in its constructor.");
    }

    private static void TestController()
    {
        LocalHistory.SaveSettings(new HistorySettings { RecordNewSessions = true });
        var fake = new FakeShell(); int factories = 0;
        var shell = new LocalShellWindow("cmd", kind => { factories++; Check(kind == "cmd", "Shell kind changed at launch."); return fake; });
        UIElement root = shell.TakeSessionContent();
        Check(factories == 0 && !shell.IsRunning && Find<CheckBox>(root, "LocalShellRecord").IsChecked == true, "Constructing a local shell started it or ignored recording preference.");
        shell.StartEmbeddedSession(); Until(() => shell.IsRunning, "Explicit local shell start failed.");
        Check(factories == 1 && fake.Starts == 1, "Local shell started more than once.");
        object process = Field(shell, "current"); string sessionId = (string)Field(process, "SessionId");
        fake.Emit("\u001b[31mfixture-output\u001b[0m\r\n"); Pump();
        Check(Find<TerminalView>(root, "LocalShellTerminal").Text.Contains("fixture-output") && LocalHistory.ReadSession(sessionId).Any(entry => entry.Kind == "output" && entry.Text.Contains("fixture-output")), "Local shell output did not render and record.");
        Check((bool)Call(shell, "SendText", "unlogged-fixture-input"), "Local input was refused.");
        Find<TextBox>(root, "LocalShellInput").Text = "second line"; Find<Button>(root, "LocalShellSend").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Until(() => fake.Written.EndsWith("second line\r", StringComparison.Ordinal), "Local shell writes were not ordered.");
        Check(fake.Written == "unlogged-fixture-inputsecond line\r" && LocalHistory.ReadSession(sessionId).All(entry => !entry.Text.Contains("unlogged-fixture-input")), "Local input was changed or logged.");
        Find<TextBox>(root, "LocalShellInput").Text = "first\nsecond"; Find<Button>(root, "LocalShellSend").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(fake.Written == "unlogged-fixture-inputsecond line\r", "The single-line field executed pasted multiple commands.");
        Find<CheckBox>(root, "LocalShellRecord").IsChecked = false; fake.Emit("not-recorded-fixture"); Pump();
        Check(!LocalHistory.ReadSession(sessionId).Any(entry => entry.Kind == "output" && entry.Text.Contains("not-recorded-fixture")), "Recording toggle did not stop local output recording.");
        fake.Emit(new string('x', 262145)); Check(((System.Text.StringBuilder)Field(process, "Incoming")).Length <= 262144, "Local shell receive queue was unbounded."); Pump();
        Check(LocalHistory.ReadSession(sessionId).Any(entry => entry.Kind == "recording-gap"), "Local shell output loss was not marked.");
        fake.Exit(); Until(() => fake.Disposed.WaitOne(0), "An exited local shell was not disposed.");
        Check(!shell.IsRunning && !LocalHistory.IsRecording(sessionId), "Shell exit left recording or running state active.");
        shell.CloseEmbeddedSession(); LocalHistory.SaveSettings(new HistorySettings());
    }

    private static void TestMixedWorkspace()
    {
        var first = new FakeShell(); var second = new FakeShell();
        var shell = new LocalShellWindow("cmd", kind => first); var other = new LocalShellWindow("powershell", kind => second);
        var workspace = new WorkspaceWindow { ShowInTaskbar = false, ShowActivated = false, Opacity = 0, Left = -20000, Top = -20000 };
        workspace.Show();
        var ssh = new LiveSshWindow { IsShared = true }; var profile = new HostProfile { Id = "synthetic-ssh", Name = "Synthetic SSH", Address = "192.0.2.9" };
        workspace.AddSession(ssh, profile); workspace.AddLocalShellSession(shell); workspace.AddLocalShellSession(other);
        Until(() => shell.IsRunning && other.IsRunning, "Mixed workspace did not start its explicit local tabs.");
        Check(workspace.OpenHostIds.SequenceEqual(new[] { profile.Id }) && workspace.OpenLocalShellKinds.SequenceEqual(new[] { "cmd", "powershell" }), "Mixed workspace identifiers leaked local shells into SSH hosts.");
        Check(Object.ReferenceEquals(workspace.FindSession(profile.Id), ssh) && workspace.FindSession(shell.Profile.Id) == null, "SSH lookup returned or lost a local-only shell.");
        workspace.ApplyHostProfile(Platform.CopyProfile(profile)); Check(workspace.FocusSession(ssh), "Mixed workspace could not focus its SSH tab.");
        Call(workspace, "SetMode", "Split"); Check(((Grid)Field(workspace, "display")).Children.Count == 3, "Mixed split layout did not render two panes and a splitter.");
        Call(workspace, "SetMode", "Grid"); Check(((IList)Field(workspace, "sessions")).Count == 3, "Mixed grid layout lost a tab.");
        Check(WorkspaceWindow.SavedHostIds.SequenceEqual(new[] { profile.Id }) && WorkspaceWindow.SavedLocalShellKinds.SequenceEqual(new[] { "cmd", "powershell" }), "Saved workspace omitted shell kinds or mixed them into host IDs.");
        var savedOnly = new WorkspaceWindow(); Check(savedOnly.OpenHostIds.Length == 0 && savedOnly.OpenLocalShellKinds.Length == 0 && first.Starts == 1 && second.Starts == 1, "Workspace construction restored shells without explicit action.");
        savedOnly.Close();
        IList sessions = (IList)Field(workspace, "sessions"); object localSession = sessions.Cast<object>().Single(item => Object.ReferenceEquals(Field(item, "LocalShell"), shell));
        Call(workspace, "CloseSession", localSession); Until(() => first.Disposed.WaitOne(0), "Closing one local tab did not stop its shell.");
        Check(!ssh.IsClosed && other.IsRunning && workspace.OpenLocalShellKinds.SequenceEqual(new[] { "powershell" }), "Closing one local tab affected other sessions.");
        workspace.Close(); Until(() => second.Disposed.WaitOne(0), "Closing the mixed workspace left a local shell running.");
        Check(ssh.IsClosed, "Closing the mixed workspace did not close its SSH tab.");
        string statePath = Path.Combine(Platform.DataDirectory, "workspace.json");
        File.WriteAllText(statePath, "{\"LocalShellKinds\":[\"cmd\",\"C:\\\\arbitrary.exe\",\"powershell -Command x\",\"pwsh\"]}");
        Check(WorkspaceWindow.SavedLocalShellKinds.SequenceEqual(new[] { "cmd", "pwsh" }), "Saved workspace accepted arbitrary shell executable/arguments.");
    }

    private static void TestFailedAndCanceledStart()
    {
        var failing = new FakeShell { FailStart = true }; var failed = new LocalShellWindow("cmd", kind => failing);
        failed.StartEmbeddedSession(); Until(() => failing.Disposed.WaitOne(0), "Failed shell start did not dispose its transport.");
        Check(!failed.IsRunning && ((TextBlock)Field(failed, "status")).Text.Contains("Synthetic shell start failure"), "Failed shell start reported a running shell."); failed.CloseEmbeddedSession();
        var held = new FakeShell(); held.ReleaseOpen.Reset(); var shell = new LocalShellWindow("cmd", kind => held);
        shell.StartEmbeddedSession(); Until(() => held.Opening.WaitOne(0), "Held shell start did not begin."); shell.CloseEmbeddedSession();
        Check(shell.IsClosed && !shell.IsRunning && !held.Disposed.WaitOne(0), "Closing a starting shell blocked or left it active.");
        held.ReleaseOpen.Set(); Until(() => held.Disposed.WaitOne(0), "Late shell start was not cleaned up after closing."); Check(!held.IsRunning && shell.IsClosed, "Late shell start reopened a closed tab.");
    }

    private static void TestLock()
    {
        const string password = "fixture local shell master only";
        AppLock.Configure(null, password, false, 0, false);
        var fake = new FakeShell(); var shell = new LocalShellWindow("cmd", kind => fake); shell.StartEmbeddedSession(); Until(() => shell.IsRunning, "Lock fixture shell did not start.");
        AppLock.Lock(); Until(() => fake.Disposed.WaitOne(0), "App lock did not stop the local shell.");
        Check(!(bool)Call(shell, "SendText", "locked input") && fake.Written.Length == 0, "Locked local shell accepted input.");
        bool denied = false; try { new LocalShellWindow("cmd", kind => new FakeShell()); } catch (InvalidOperationException) { denied = true; } Check(denied, "A local shell controller opened while locked.");
        string error; Check(AppLock.TryUnlockWithPassword(password, AppLock.BeginUnlock(), out error), "Synthetic shell unlock failed."); shell.OnAppUnlocked();
        Check(fake.Starts == 1 && !shell.IsRunning, "Unlock restarted the shell automatically."); shell.CloseEmbeddedSession(); AppLock.Disable(password);
    }

    private static void TestNativeLifecycle()
    {
        var exited = new ManualResetEvent(false); var output = new ManualResetEvent(false);
        using (SshTerminal shell = SshTerminal.CreateLocalShell("cmd"))
        {
            shell.Output += text => output.Set(); shell.Exited += () => exited.Set();
            shell.Start(); Check(output.WaitOne(5000) && shell.IsRunning, "Native command prompt did not start in ConPTY.");
            Check(Field(shell, "localJob") != null && Field(shell, "localStartupThread") == null, "Local process was not assigned to its job before resuming.");
            shell.Dispose(); Check(exited.WaitOne(5000) && !shell.IsRunning, "Native local process did not exit when disposed.");
        }
        output.Dispose(); exited.Dispose();
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$sources = @('LocalShellWindow.cs', 'SshTerminal.cs', 'WorkspaceWindow.cs', 'TerminalScreen.cs', 'TerminalView.cs', 'TerminalSearchWindow.cs', 'LocalHistory.cs', 'SessionReport.cs', 'HistoryWindow.cs', 'Platform.cs', 'AppLock.cs', 'WindowsHello.cs') | ForEach-Object { Join-Path $project ('src\' + $_) }
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /langversion:5 /warnaserror+ /r:System.Xaml.dll /r:System.Security.dll /r:System.Web.Extensions.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" @sources $source
if ($LASTEXITCODE -ne 0) { throw 'Local shell fixture compilation failed.' }
$arguments = @($testRoot)
if ($Native) { $arguments += 'native' }
& $binary @arguments
if ($LASTEXITCODE -ne 0) { throw "Local shell checks failed. Isolated fixtures retained at $testRoot" }
Write-Output "Isolated local-shell fixtures retained at $testRoot"
