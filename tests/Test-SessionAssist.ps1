[CmdletBinding()]
param([string]$Executable)
$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'session-assist'
$source = Join-Path $testRoot 'SessionAssistFixture.cs'
$binary = Join-Path $testRoot 'SessionAssistFixture.exe'
Copy-Item -LiteralPath $Executable -Destination (Join-Path $testRoot 'RelayDesk.exe')
@'
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RelayDesk;

internal static class SessionAssistFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Sample = "relaydesk.uptime: 100\nrelaydesk.cpu_total: 1000\nrelaydesk.cpu_idle: 500\nrelaydesk.memory_total: 8000\nrelaydesk.memory_available: 2000\nrelaydesk.network_rx: 10240\nrelaydesk.network_tx: 20480\n";
    private static Assembly app = typeof(HostProfile).Assembly;
    private static string root;
    private static int assertions;
    private sealed class Session : IDisposable
    {
        internal Window Window; internal object Terminal; internal HostProfile Profile; private FileStream input;
        internal Session()
        {
            Profile = new HostProfile { Id = Guid.NewGuid().ToString("N"), Name = "Synthetic assist host", Address = "192.0.2.30", User = "fixture", DeviceType = "linux", AgentCommandMode = "full" };
            Window = (Window)Activator.CreateInstance(app.GetType("RelayDesk.LiveSshWindow"), Flags, null, new object[] { Profile }, null);
            Terminal = Field(Window, "terminal"); input = new FileStream(Path.Combine(root, Profile.Id + ".input"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            Set(Terminal, "input", input); Set(Terminal, "running", true); Set(Window, "terminalStarted", true);
            Window.ShowActivated = false; Window.ShowInTaskbar = false; Window.Opacity = 0; Window.Left = -20000; Window.Top = -20000; Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Show(); Feed("fixture # "); Window.Activate(); Input.Focus(); Keyboard.Focus(Input); Pump();
        }
        internal TextBox Input { get { return (TextBox)Field(Window, "lineInput"); } }
        internal CheckBox Metrics { get { return (CheckBox)Field(Window, "metricsToggle"); } }
        internal string Status { get { return ((TextBlock)Field(Window, "metricsStatus")).Text; } }
        internal bool Busy { get { return (bool)Field(Window, "metricsBusy"); } }
        internal void Feed(string text) { Call(Window, "QueueOutput", text); Call(Window, "DrainOutput"); }
        internal string Sent { get { input.Flush(); input.Position = 0; using (var reader = new StreamReader(input, Encoding.UTF8, true, 1024, true)) return reader.ReadToEnd(); } }
        public void Dispose() { Set(Terminal, "running", false); Call(Window, "CloseTerminal"); Window.Close(); input.Dispose(); }
    }
    [STAThread]
    public static int Main(string[] args)
    {
        root = args[0]; app.GetType("RelayDesk.Platform").GetProperty("DataDirectoryOverride", Flags).SetValue(null, root, null);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Suggestions(); Metrics();
            Console.WriteLine("RelayDesk session assist: " + assertions + " suggestion and synthetic metrics lifecycle checks passed without SSH."); return 0;
        }
        catch (Exception error) { while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException; Console.Error.WriteLine(error); return 1; }
        finally { Invoke("RelayDesk.AppLock", "DisposeDesktop"); foreach (Window window in application.Windows.Cast<Window>().ToArray()) window.Close(); application.Shutdown(); }
    }
    private static void Suggestions()
    {
        using (var session = new Session())
        {
            Invoke("RelayDesk.LocalHistory", "Record", session.Profile.Id, session.Profile.Name, "fixture-session", "user", "command", "show ports", "sent");
            Invoke("RelayDesk.LocalHistory", "SaveSnippet", session.Profile.Id, "Version", "show version");
            Invoke("RelayDesk.LocalHistory", "Record", "different-host", "Other synthetic host", "other-session", "user", "command", "show private-other-host", "sent");
            Wait(() => !(bool)Field(session.Window, "suggestionsLoading")); Set(session.Window, "suggestionsLoaded", DateTime.MinValue); Call(session.Window, "LoadSuggestions");
            Wait(() => !(bool)Field(session.Window, "suggestionsLoading")); session.Input.Text = "sh";
            var list = (ListBox)Field(session.Window, "suggestions");
            Check(list.Visibility == Visibility.Visible && list.Items.Count == 2 && !list.Items.Cast<string>().Any(value => value.Contains("other-host")), "Suggestions omitted local sources or crossed host history.");
            string draft = session.Input.Text; SendKey(session.Input, Key.Down);
            Check(session.Input.Text == draft && list.SelectedIndex == 1 && session.Sent.Length == 0, "Suggestion navigation changed or executed the draft.");
            SendKey(session.Input, Key.Tab);
            Check(session.Input.Text == "show version" && session.Sent.Length == 0 && list.Visibility == Visibility.Collapsed, "Tab did not fill a suggestion without execution.");
            session.Input.Text = "sh"; SendKey(session.Input, Key.Escape); Call(session.Window, "UpdateControls");
            Check(list.Visibility == Visibility.Collapsed && session.Input.Text == "sh", "Dismissed suggestions immediately reopened or changed the draft.");
            session.Input.Text = "sho"; Check(list.Visibility == Visibility.Visible, "Editing did not restore suggestions.");
            Set(session.Window, "inputPending", true); Call(session.Window, "UpdateControls"); Check(list.Visibility == Visibility.Collapsed, "Suggestions remained visible with pending terminal input.");
            Set(session.Window, "inputPending", false); Set(session.Window, "approvalPending", true); Call(session.Window, "UpdateControls"); Check(list.Visibility == Visibility.Collapsed, "Suggestions remained visible during agent approval.");
            Set(session.Window, "approvalPending", false); session.Feed("\r\nPassword: "); Check(list.Visibility == Visibility.Collapsed, "Suggestions remained visible at a password prompt.");
            session.Feed("\r\nfixture # "); session.Input.Text = ""; SendKey(session.Input, Key.Up);
            Check(session.Input.Text == "show ports" && session.Sent.Length == 0, "Arrow recall no longer worked when suggestions were hidden.");
            var matches = (string[])app.GetType("RelayDesk.LiveSshWindow").GetMethod("SuggestionMatches", Flags).Invoke(null, new object[] { new[] { "show ports", "show ports", "show\nunsafe", "show token=[redacted]", "show" }, "show" });
            Check(matches.SequenceEqual(new[] { "show ports" }), "Suggestion filtering offered duplicates, control characters, redacted placeholders or the unchanged draft.");
        }
    }
    private static void Metrics()
    {
        using (var session = new Session())
        {
            int calls = 0; Set(session.Window, "metricsReader", new Func<HostProfile, CancellationToken, string>((profile, token) => { Interlocked.Increment(ref calls); return Sample; }));
            Pump(); Check(session.Metrics.IsChecked == false && calls == 0, "Metrics ran without explicit opt-in.");
            session.Metrics.IsChecked = true; Wait(() => !session.Busy);
            Check(calls == 1 && session.Status.Contains("RAM 75.0%") && session.Status.Contains("sampling"), "Enabled metrics did not show a validated first sample.");
            var started = new ManualResetEventSlim(); var release = new ManualResetEventSlim(); CancellationToken captured = default(CancellationToken);
            Set(session.Window, "metricsReader", new Func<HostProfile, CancellationToken, string>((profile, token) => { Interlocked.Increment(ref calls); captured = token; started.Set(); release.Wait(); return Sample.Replace("uptime: 100", "uptime: 110"); }));
            Call(session.Window, "SampleMetrics"); Wait(() => started.IsSet); Call(session.Window, "SampleMetrics");
            Check(calls == 2, "Metrics samples overlapped.");
            session.Metrics.IsChecked = false; Check(captured.IsCancellationRequested, "Disabling metrics did not cancel its in-flight sample."); release.Set(); Wait(() => !session.Busy);
            Check(session.Status == "Metrics off", "A canceled sample repainted stale metrics.");
            started.Reset(); release.Reset(); session.Metrics.IsChecked = true; Wait(() => started.IsSet);
            var changed = (HostProfile)Invoke("RelayDesk.Platform", "CopyProfile", session.Profile); changed.Address = "192.0.2.31"; Call(session.Window, "ApplyHostOptions", changed);
            Check(captured.IsCancellationRequested && session.Metrics.IsChecked == false, "Changed host settings did not cancel metrics."); release.Set(); Wait(() => !session.Busy);
            Check(session.Status.Contains("host settings changed"), "An old host's metrics replaced the changed-host status.");
            started.Dispose(); release.Dispose();
        }
        using (var session = new Session())
        {
            Set(session.Window, "metricsReader", new Func<HostProfile, CancellationToken, string>((profile, token) => { throw new InvalidOperationException("Synthetic password-only connection unavailable"); }));
            session.Metrics.IsChecked = true; Wait(() => !session.Busy);
            Check(session.Status.Contains("unavailable") && !((DispatcherTimer)Field(session.Window, "metricsTimer")).IsEnabled, "Unavailable metrics concealed the error or repeatedly retried authentication.");
            session.Metrics.IsChecked = false;
        }
        Invoke("RelayDesk.AppLock", "InitializeDesktop"); Invoke("RelayDesk.AppLock", "Configure", "", "synthetic-assist-master-password", false, 0, false);
        using (var session = new Session())
        {
            var started = new ManualResetEventSlim(); var release = new ManualResetEventSlim(); CancellationToken captured = default(CancellationToken);
            Set(session.Window, "metricsReader", new Func<HostProfile, CancellationToken, string>((profile, token) => { captured = token; started.Set(); release.Wait(); return Sample; }));
            session.Metrics.IsChecked = true; Wait(() => started.IsSet); Invoke("RelayDesk.AppLock", "Lock");
            Check(captured.IsCancellationRequested && session.Metrics.IsChecked == false, "App lock did not cancel metrics."); release.Set(); Wait(() => !session.Busy);
            Check(session.Status.Contains("locked") && session.Sent.Length == 0, "Locked metrics leaked an old result or sent interactive terminal bytes.");
            started.Dispose(); release.Dispose();
        }
    }
    private static void SendKey(TextBox input, Key key) { input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent }); }
    private static object Field(object value, string field) { return value.GetType().GetField(field, Flags).GetValue(value); }
    private static void Set(object value, string field, object data) { value.GetType().GetField(field, Flags).SetValue(value, data); }
    private static object Call(object value, string method, params object[] args) { return value.GetType().GetMethod(method, Flags).Invoke(value, args); }
    private static object Invoke(string type, string method, params object[] args) { return app.GetType(type).GetMethod(method, Flags).Invoke(null, args); }
    private static void Wait(Func<bool> done) { var timer = Stopwatch.StartNew(); while (!done() && timer.ElapsedMilliseconds < 5000) { Pump(); Thread.Sleep(10); } Pump(); Check(done(), "An asynchronous fixture operation did not settle."); }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /langversion:5 /target:exe /platform:x64 /warnaserror+ "/r:$Executable" "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" /r:System.Xaml.dll "/out:$binary" $source
if ($LASTEXITCODE -ne 0) { throw 'Session assist fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Session assist checks failed.' }
Write-Output "Synthetic session assist fixtures retained at $testRoot"
