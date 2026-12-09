[CmdletBinding()]
param([string]$Executable)
$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'session-controls'
$source = Join-Path $testRoot 'SessionControlsFixture.cs'
$binary = Join-Path $testRoot 'SessionControlsFixture.exe'
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

internal static class SessionControlsFixture
{
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static Assembly app;
    private static string root;
    private static string sessionId = Guid.NewGuid().ToString("N");
    private static Action<Window> inspectDialog;
    private static object Field(object value, string name) { return value.GetType().GetField(name, InstanceFlags).GetValue(value); }
    private static void Set(object value, string name, object data) { value.GetType().GetField(name, InstanceFlags).SetValue(value, data); }
    private static object Call(object value, string name, params object[] args) { return value.GetType().GetMethod(name, InstanceFlags).Invoke(value, args); }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static Exception Cause(Exception error) { while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException; return error; }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (Exception error) { if (!(Cause(error) is InvalidOperationException)) throw; rejected = true; }
        Assert(rejected, message);
    }
    private static Dictionary<string, object> Args(params object[] pairs)
    {
        var result = new Dictionary<string, object>();
        for (int index = 0; index < pairs.Length; index += 2) result.Add((string)pairs[index], pairs[index + 1]);
        return result;
    }
    private static void Validate(string operation, string id, Dictionary<string, object> fields)
    {
        app.GetType("RelayDesk.SessionProtocol").GetMethod("Validate", StaticFlags).Invoke(null, new object[] { operation, id, fields });
    }
    private sealed class Session : IDisposable
    {
        internal object Window;
        internal object Terminal;
        internal object Identity;
        private FileStream input;
        private string inputPath;
        internal Session(string mode, string device, string initialOutput = "5420.1 # ", bool share = true)
        {
            object profile = Activator.CreateInstance(app.GetType("RelayDesk.HostProfile"));
            Action<string, object> property = (name, value) => profile.GetType().GetProperty(name).SetValue(profile, value, null);
            property("Name", "controls fixture"); property("Address", "192.0.2.42"); property("User", "fixture"); property("AgentCommandMode", mode); property("DeviceType", device);
            Window = Activator.CreateInstance(app.GetType("RelayDesk.LiveSshWindow"), InstanceFlags, null, new[] { profile }, null);
            Terminal = Field(Window, "terminal");
            inputPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".input");
            input = new FileStream(inputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            Set(Terminal, "input", input); Set(Terminal, "running", true);
            Feed(initialOutput);
            if (share)
            {
                Call(Window, "ToggleSharing"); Identity = Field(Window, "shareIdentity");
                Assert(Identity != null, "Fixture could not share the authenticated terminal.");
            }
        }
        internal void Feed(string value) { Call(Window, "QueueOutput", value); Call(Window, "DrainOutput"); }
        internal object Profile { get { return Field(Window, "profile"); } }
        internal void ShowHidden()
        {
            Set(Window, "terminalStarted", true);
            var window = (Window)Window;
            window.ShowInTaskbar = false; window.ShowActivated = false; window.Opacity = 0;
            window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000;
            window.Show();
        }
        internal string Sent
        {
            get
            {
                input.Flush();
                using (var reading = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(reading, Encoding.UTF8)) return reader.ReadToEnd();
            }
        }
        internal Dictionary<string, object> Control(string operation, Dictionary<string, object> arguments)
        {
            Validate(operation, sessionId, arguments);
            return (Dictionary<string, object>)Call(Window, "ControlForAgent", Identity, operation, arguments);
        }
        public void Dispose()
        {
            Set(Terminal, "running", false);
            Call(Window, "CloseTerminal"); ((Window)Window).Close(); input.Dispose();
        }
    }
    [STAThread]
    public static int Main(string[] args)
    {
        app = Assembly.LoadFrom(args[0]); root = args[1];
        app.GetType("RelayDesk.Platform").GetProperty("DataDirectoryOverride").SetValue(null, root, null);
        if (Application.Current == null) new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs unused)
        {
            var dialog = sender as Window;
            if (dialog != null && inspectDialog != null) inspectDialog(dialog);
        }));
        try
        {
            TestProtocol(); TestApostrophePrompt(); TestAsyncAndCancel(); TestKeysAndOutput(); TestPoliciesAndTakeover(); TestCursorAddressedCompletion();
            TestSavedHostChanges(); TestInputFreshness(); TestQueuedOutputAndDeadline(); TestTruncationAndSnapshot(); TestApprovalDisclosure(); TestApprovalContext();
            TestRequiredRecording();
            Console.WriteLine("RelayDesk session controls, input freshness, policy revocation, approval disclosure, truncation and snapshot completeness checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(Cause(error)); return 1; }
    }
    private static void TestProtocol()
    {
        Validate("inspect", sessionId, Args()); Validate("read", sessionId, Args("cursor", 0L, "maxCharacters", 256));
        Validate("start", sessionId, Args("command", "show version")); Validate("text", sessionId, Args("text", " ", "submit", false));
        foreach (string bad in new[] { "", "invalid", "../session" }) Reject(() => Validate("inspect", bad, Args()), "Invalid session ID was accepted.");
        Reject(() => Validate("inspect", sessionId, Args("target", "other")), "Caller-directed host argument was accepted.");
        Reject(() => Validate("start", sessionId, Args("command", "show\nconfigure")), "Multiline command was accepted.");
        Reject(() => Validate("start", sessionId, Args("command", " show version")), "Leading command whitespace was accepted.");
        Reject(() => Validate("read", sessionId, Args("cursor", -1)), "Negative output cursor was accepted.");
        Reject(() => Validate("read", sessionId, Args("cursor", true)), "Boolean output cursor was accepted.");
        Reject(() => Validate("read", sessionId, Args("maxCharacters", 65537)), "Excess output length was accepted.");
        Reject(() => Validate("request", sessionId, Args("requestId", "not-a-request")), "Invalid command request ID was accepted.");
        Reject(() => Validate("key", sessionId, Args("key", "ctrl-c")), "Unknown key name was accepted.");
        Reject(() => Validate("text", sessionId, Args("text", "test", "submit", "true")), "String submit flag was coerced.");
        Reject(() => Validate("text", sessionId, Args("text", "test\u001b[2J")), "Terminal control sequence was accepted as printable text.");
    }
    private static void TestAsyncAndCancel()
    {
        using (var session = new Session("full", "auto"))
        {
            var clock = Stopwatch.StartNew();
            var started = session.Control("start", Args("command", "show version"));
            Assert(clock.ElapsedMilliseconds < 1500 && (string)started["state"] == "running", "Command start blocked instead of returning a running request.");
            string request = (string)started["requestId"];
            Assert(session.Sent == "show version\r", "Async command did not send the exact command with Enter.");
            Assert(((Button)Field(session.Window, "interruptButton")).IsEnabled, "Local interrupt was disabled during an agent command.");
            session.Feed("show version\r\nfirst progress\r\n");
            var pending = session.Control("request", Args("requestId", request));
            Assert((string)pending["state"] == "running" && ((string)pending["output"]).Contains("first progress"), "Running output could not be polled without repeating the command.");
            session.Feed("second progress\r\n5420.2 # ");
            var complete = session.Control("request", Args("requestId", request));
            Assert((string)complete["state"] == "complete" && ((string)complete["output"]).Contains("second progress"), "Command did not complete with its captured output.");
            var next = session.Control("start", Args("command", "show ports"));
            session.Feed("show ports\r\nstill working\r\n");
            session.Control("cancel", Args());
            var canceled = session.Control("request", Args("requestId", next["requestId"]));
            Assert((string)canceled["state"] == "canceled" && session.Sent.EndsWith("\u0003", StringComparison.Ordinal), "Cancel did not send Ctrl+C and retain canceled request state.");
        }
    }
    private static void TestApostrophePrompt()
    {
        using (var session = new Session("full", "auto", "", false))
        {
            var line = (TextBox)Field(session.Window, "lineInput");
            foreach (string text in new[] { "Welcome to Tester's Lab AP", "Tester's Lab AP# still loading", "Tester's Lab AP: waiting for login" })
            {
                session.Feed(text);
                Assert(!(bool)Field(session.Window, "authenticated") && !line.IsEnabled && !(bool)Call(session.Window, "CanTypeLocally"), "Apostrophe-containing banner text enabled terminal input: " + text);
                session.Feed("\r\n");
            }
            session.Feed("Tester's Lab AP# ");
            Assert((bool)Field(session.Window, "authenticated") && line.IsEnabled && (bool)Call(session.Window, "CanTypeLocally"), "An apostrophe in the SSH prompt left login or local input disabled.");
            line.Text = "show version"; Call(session.Window, "SendLine");
            Assert(session.Sent == "show version\r" && line.Text.Length == 0 && (bool)Field(session.Window, "inputPending"), "The apostrophe prompt could not send a manual command.");
            session.Feed("show version\r\nsynthetic AP version\r\nTester's Lab AP# ");
            Assert(!(bool)Field(session.Window, "inputPending") && line.IsEnabled, "The apostrophe prompt did not acknowledge the manual command response.");
            Call(session.Window, "ToggleSharing"); session.Identity = Field(session.Window, "shareIdentity");
            Assert(session.Identity != null && (string)session.Control("inspect", Args())["state"] == "prompt", "The apostrophe prompt did not become ready after a manual command.");
            var started = session.Control("start", Args("command", "show system"));
            session.Feed("show system\r\nsynthetic system result\r\nTester's Lab AP(config-user's)# ");
            var complete = session.Control("request", Args("requestId", started["requestId"]));
            Assert((string)complete["state"] == "complete" && ((string)complete["output"]).Contains("synthetic system result"), "An apostrophe in the prompt mode label prevented command completion.");
        }
    }
    private static void TestKeysAndOutput()
    {
        using (var session = new Session("full", "auto"))
        {
            var before = session.Control("inspect", Args()); long cursor = Convert.ToInt64(before["cursor"]);
            session.Feed("\r\nnext-output\r\n5420.2 # ");
            var output = session.Control("read", Args("cursor", cursor, "maxCharacters", 256));
            Assert(((string)output["ansiOutput"]).Contains("next-output") && !(bool)output["truncated"], "Incremental output did not follow its cursor.");
            Reject(() => session.Control("read", Args("cursor", Int64.MaxValue)), "A cursor ahead of the session was accepted.");
            session.Control("key", Args("key", "Tab")); session.Control("key", Args("key", "Up"));
            session.Control("text", Args("text", "hello", "submit", false));
            session.Control("text", Args("text", "yes", "submit", true));
            Assert(session.Sent == "\t\u001b[Ahelloyes\r", "Key/text input changed bytes or added an unexpected Enter.");
            Reject(() => session.Control("key", Args("key", "QuitPager")), "Pager quit was accepted at a command prompt.");
            session.Feed("\r\n--More--"); session.Control("key", Args("key", "QuitPager"));
            Assert(session.Sent.EndsWith("q", StringComparison.Ordinal), "Pager quit did not send q without Enter.");
            for (int index = 0; index < 18; index++) session.Feed(new String('x', 16000));
            var bounded = session.Control("read", Args("cursor", 0L, "maxCharacters", 256));
            Assert((bool)bounded["truncated"] && ((string)bounded["ansiOutput"]).Length == 256, "Bounded output did not report an expired cursor or enforce its page size.");
        }
    }
    private static void TestPoliciesAndTakeover()
    {
        using (var session = new Session("diagnostics", "switch-engine"))
        {
            Reject(() => session.Control("start", Args("command", "configure vlan default delete ports all")), "Diagnostics mode accepted a configuration command.");
            Reject(() => session.Control("key", Args("key", "Enter")), "Diagnostics mode accepted generic Enter input.");
            Reject(() => session.Control("text", Args("text", "configure")), "Diagnostics mode accepted arbitrary interactive text.");
            Assert(session.Sent.Length == 0, "Rejected diagnostics input reached the terminal.");
            session.Control("start", Args("command", "show version")); session.Feed("show version\r\n--More--");
            session.Control("key", Args("key", "Space")); Assert(session.Sent.EndsWith(" ", StringComparison.Ordinal), "Diagnostics mode did not allow paging through diagnostic output.");
            Set(session.Window, "shareExpires", DateTime.UtcNow.AddSeconds(-1));
            Reject(() => session.Control("inspect", Args()), "Expired sharing still granted terminal access.");
            Assert(Field(session.Window, "sharing") == null, "Expired sharing was not revoked.");
        }
        using (var session = new Session("full", "auto"))
        {
            var started = session.Control("start", Args("command", "show ports"));
            Call(session.Window, "TakeOverForTyping");
            Assert(Field(session.Window, "sharing") == null && Field(session.Window, "activeRequest") == null, "Keyboard takeover did not revoke sharing and release agent capture.");
            Reject(() => session.Control("inspect", Args()), "A revoked identity still inspected the terminal.");
        }
    }
    private static void TestCursorAddressedCompletion()
    {
        using (var session = new Session("full", "auto"))
        {
            var started = session.Control("start", Args("command", "show version"));
            session.Feed("\r\u001b[2K\u001b[2;1Hrow-addressed output\u001b[3;1H5420.2 # ");
            var complete = session.Control("request", Args("requestId", started["requestId"]));
            Assert((string)complete["state"] == "complete" && ((string)complete["output"]).Contains("row-addressed output"), "Cursor-addressed output ending at the prompt without LF did not complete with its captured rows.");
        }
    }
    private static object CopyProfile(object profile)
    {
        return app.GetType("RelayDesk.Platform").GetMethod("CopyProfile", StaticFlags).Invoke(null, new[] { profile });
    }
    private static void Change(object profile, string property, object value) { profile.GetType().GetProperty(property).SetValue(profile, value, null); }
    private static void TestSavedHostChanges()
    {
        using (var session = new Session("full", "auto"))
        {
            object changed = CopyProfile(session.Profile); Change(changed, "Address", "192.0.2.99");
            Call(session.Window, "ApplyHostOptions", changed);
            Assert(Field(session.Window, "sharing") == null && (bool)Field(session.Window, "savedConnectionInvalid"), "Changing a saved endpoint did not invalidate its old shared connection.");
            Call(session.Window, "ToggleSharing");
            Assert(Field(session.Window, "sharing") == null && !((Button)Field(session.Window, "shareButton")).IsEnabled, "The old endpoint was re-shared after its saved target changed.");
            Reject(() => Call(session.Window, "ReconnectSession"), "Reconnect reused a connection whose saved endpoint had changed.");
        }
        using (var session = new Session("full", "auto"))
        {
            object changed = CopyProfile(session.Profile); Change(changed, "AgentCommandMode", "blocked");
            Call(session.Window, "ApplyHostOptions", changed);
            Call(session.Window, "ToggleSharing");
            Assert(Field(session.Window, "sharing") == null && !((Button)Field(session.Window, "shareButton")).IsEnabled, "A blocked host could be shared again from an old terminal.");
            Reject(() => session.Control("start", Args("command", "show version")), "A stale shared identity bypassed a newly blocked host policy.");
        }
    }
    private static void TestInputFreshness()
    {
        using (var session = new Session("full", "auto"))
        {
            session.Control("text", Args("text", "show switch", "submit", true));
            Assert((bool)Field(session.Window, "inputPending"), "Submitted interactive text did not mark its response pending.");
            session.Feed("\u001b[?25h\u001b[0m");
            Assert((bool)Field(session.Window, "inputPending"), "Cursor visibility or style traffic acknowledged submitted input without fresh terminal text.");
            long sent = session.Sent.Length;
            Reject(() => session.Control("start", Args("command", "show version")), "A new command ran before submitted text received a fresh terminal response.");
            Assert(session.Sent.Length == sent, "A rejected pending-input command wrote terminal bytes.");
            session.Feed("show switch\r\nreply\r\n5420.2 # ");
            var started = session.Control("start", Args("command", "show version"));
            Assert((string)started["state"] == "running", "A fresh prompt did not release pending input.");
            session.Control("cancel", Args());
            Reject(() => session.Control("start", Args("command", "show ports")), "Cancellation reused the pre-interrupt prompt before its response arrived.");
        }
        using (var session = new Session("full", "auto"))
        {
            Call(session.Window, "SendLocalInteractive", "x");
            Assert(Field(session.Window, "sharing") == null && (bool)Field(session.Window, "inputPending"), "Direct local typing failed to revoke sharing or mark unacknowledged input.");
            Call(session.Window, "ToggleSharing");
            Assert(Field(session.Window, "sharing") == null, "An unchanged stale prompt permitted sharing after direct local typing.");
        }
    }
    private static void TestQueuedOutputAndDeadline()
    {
        using (var session = new Session("full", "auto"))
        {
            Call(session.Window, "QueueOutput", "\r\nPassword:");
            Reject(() => session.Control("key", Args("key", "Enter")), "Queued password output was ignored before agent key input.");
            Assert(session.Sent.Length == 0 && Field(session.Window, "sharing") == null, "Pending authentication output did not block and revoke agent input.");
        }
        using (var session = new Session("full", "auto"))
        {
            Exception result = null;
            var ready = new ManualResetEvent(false);
            var done = new ManualResetEvent(false);
            var worker = new Thread(delegate()
            {
                ready.Set();
                try { session.Control("key", Args("key", "Tab")); }
                catch (Exception error) { result = Cause(error); }
                finally { done.Set(); }
            });
            worker.IsBackground = true; worker.Start();
            Assert(ready.WaitOne(1000), "The deadline fixture worker did not start.");
            Thread.Sleep(3300);
            PumpUntil(() => done.WaitOne(0), 5000, "Expired dispatcher request did not return.");
            worker.Join(1000);
            Assert(result is InvalidOperationException && result.Message.Contains("in time") && session.Sent.Length == 0, "A stale queued request sent terminal input after its dispatch deadline.");
            ready.Dispose(); done.Dispose();
        }
    }
    private static void PumpUntil(Func<bool> complete, int milliseconds, string error)
    {
        var frame = new DispatcherFrame(); var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += delegate { if (complete() || clock.ElapsedMilliseconds > milliseconds) frame.Continue = false; };
        timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
        Assert(complete(), error);
    }
    private static DependencyObject Find(DependencyObject element, string id)
    {
        if (AutomationProperties.GetAutomationId(element) == id) return element;
        foreach (object child in LogicalTreeHelper.GetChildren(element))
        {
            var dependency = child as DependencyObject;
            if (dependency == null) continue;
            DependencyObject found = Find(dependency, id); if (found != null) return found;
        }
        return null;
    }
    private static void TestTruncationAndSnapshot()
    {
        using (var session = new Session("full", "auto"))
        {
            var started = session.Control("start", Args("command", "show configuration"));
            session.Feed(new String('x', 100000) + "\r\n5420.2 # ");
            var completed = session.Control("request", Args("requestId", started["requestId"]));
            Assert(((string)completed["output"]).Contains("[Output truncated by RelayDesk.]"), "Dropped incoming output was presented as a complete command capture.");
        }
        using (var session = new Session("full", "auto"))
        {
            session.ShowHidden();
            int prompts = 0, pages = 0;
            inspectDialog = dialog =>
            {
                if (dialog.Title != "Local configuration snapshot") return;
                dialog.Opacity = 0; dialog.ShowInTaskbar = false;
                var input = (TextBox)Find(dialog, "SessionDialogInput");
                input.Text = ++prompts == 1 ? "show configuration" : "incomplete fixture must not save";
                var button = (Button)Find(dialog, "SessionDialogContinue");
                dialog.Dispatcher.BeginInvoke(new Action(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))), DispatcherPriority.Background);
            };
            var seen = new HashSet<object>();
            var responder = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            responder.Tick += delegate
            {
                object request = Field(session.Window, "activeRequest");
                if (request == null || !seen.Add(request)) return;
                pages++;
                session.Feed(pages == 1 ? new String('x', 100000) + "\r\n--More--" : "\r\u001b[2Klast page\r\n5420.3 # ");
            };
            try
            {
                responder.Start(); Call(session.Window, "CaptureConfiguration");
                PumpUntil(() =>
                {
                    string text = ((TextBlock)Field(session.Window, "status")).Text;
                    string normalized = text.ToLowerInvariant();
                    return normalized.Contains("no complete snapshot") || normalized.Contains("saved local configuration snapshot") || normalized.Contains("not saved as complete");
                }, 6000, "Snapshot capture did not finish its bounded fixture.");
                var snapshots = app.GetType("RelayDesk.LocalHistory").GetMethod("ReadSnapshots", StaticFlags).Invoke(null, new[] { session.Profile.GetType().GetProperty("Id").GetValue(session.Profile, null) });
                Assert(prompts == 2 && pages >= 1 && (int)snapshots.GetType().GetProperty("Count").GetValue(snapshots, null) == 0, "A snapshot with an earlier truncated page was saved as complete.");
            }
            finally { responder.Stop(); inspectDialog = null; }
        }
    }
    private static void TestApprovalContext()
    {
        foreach (string operation in new[] { "key", "text" })
        {
            using (var session = new Session("approve", "auto"))
            {
                session.ShowHidden();
                inspectDialog = dialog =>
                {
                    if (dialog.Title != "RelayDesk command approval") return;
                    dialog.Opacity = 0; dialog.ShowInTaskbar = false;
                    session.Feed("\r\nA different confirmation [y/n]");
                    dialog.Dispatcher.BeginInvoke(new Action(() => dialog.DialogResult = true), DispatcherPriority.Background);
                };
                try
                {
                    Reject(() => session.Control(operation, operation == "key" ? Args("key", "Enter") : Args("text", "proceed", "submit", true)),
                        "Approved interactive input reached a different terminal context: " + operation);
                    Assert(session.Sent.Length == 0, "Changed approval context still wrote terminal input.");
                }
                finally { inspectDialog = null; }
            }
        }
        foreach (string key in new[] { "Space", "QuitPager" })
        {
            using (var session = new Session("approve", "auto"))
            {
                session.Feed("\r\n--More--");
                bool queued = false;
                EventHandler transition = delegate
                {
                    if (queued) return;
                    queued = true;
                    Call(session.Window, "QueueOutput", "\r\u001b[2K5420.2 # ");
                };
                EventInfo status = session.Window.GetType().GetEvent("StatusChanged", InstanceFlags);
                status.GetAddMethod(true).Invoke(session.Window, new object[] { transition });
                try
                {
                    Call(session.Window, "QueueOutput", "\u001b[0m");
                    Reject(() => session.Control("key", Args("key", key)), "Pager-only approval exemption reached a prompt after the pager disappeared: " + key);
                    Assert(queued && session.Sent.Length == 0, "A stale pager request wrote terminal bytes.");
                }
                finally { status.GetRemoveMethod(true).Invoke(session.Window, new object[] { transition }); }
            }
        }
    }
    private static void TestApprovalDisclosure()
    {
        using (var session = new Session("approve", "auto"))
        {
            session.ShowHidden(); bool seen = false; string approvedText = null;
            inspectDialog = dialog =>
            {
                if (dialog.Title != "RelayDesk command approval") return;
                dialog.Opacity = 0; dialog.ShowInTaskbar = false; seen = true;
                approvedText = ((TextBox)Find(dialog, "CommandApprovalText")).Text;
                dialog.Dispatcher.BeginInvoke(new Action(() => dialog.DialogResult = false), DispatcherPriority.Background);
            };
            try
            {
                Reject(() => session.Control("text", Args("text", "show switch", "submit", true)), "A denied approval still permitted interactive submission.");
                Assert(seen && approvedText.Contains("show switch") && approvedText.Contains("Then press Enter") && session.Sent.Length == 0, "Approval omitted the submitted Enter or denial wrote terminal bytes.");
                Assert(!(bool)Field(session.Window, "approvalPending"), "Denying approval left the session approval flag stuck.");
            }
            finally { inspectDialog = null; }
        }
    }
    private static void TestRequiredRecording()
    {
        string data = Path.Combine(root, "required-recording"); Directory.CreateDirectory(data);
        var platform = app.GetType("RelayDesk.Platform").GetProperty("DataDirectoryOverride");
        Type history = app.GetType("RelayDesk.LocalHistory");
        Action<bool> saveSettings = required =>
        {
            object settings = Activator.CreateInstance(app.GetType("RelayDesk.HistorySettings"));
            Change(settings, "RequireWorkingLogging", required);
            history.GetMethod("SaveSettings", StaticFlags).Invoke(null, new[] { settings });
        };
        platform.SetValue(null, data, null);
        try
        {
            saveSettings(false);
            using (var session = new Session("full", "auto"))
            {
                Action restore = BlockAuditFile(data);
                try
                {
                    session.Control("start", Args("command", "show version"));
                    Assert(session.Sent == "show version\r" && !String.IsNullOrEmpty((string)Field(session.Window, "auditWarning")), "Optional logging stopped best-effort input or concealed its write failure.");
                }
                finally { restore(); }
            }
            saveSettings(true);
            using (var session = new Session("full", "auto"))
            {
                Reject(() => session.Control("start", Args("command", "show version")), "Required logging accepted a command while recording was off.");
                Reject(() => session.Control("text", Args("text", "x")), "Required logging accepted text while recording was off.");
                Reject(() => session.Control("key", Args("key", "Tab")), "Required logging accepted a key while recording was off.");
                Reject(() => session.Control("cancel", Args()), "Required logging accepted cancellation input while recording was off.");
                Assert(session.Sent.Length == 0, "Recording-off rejection wrote terminal bytes.");
            }
            using (var session = new Session("approve", "auto"))
            {
                ((CheckBox)Field(session.Window, "recordSession")).IsChecked = true;
                session.ShowHidden();
                inspectDialog = dialog => { if (dialog.Title == "RelayDesk command approval") { dialog.Opacity = 0; dialog.ShowInTaskbar = false; dialog.Dispatcher.BeginInvoke(new Action(() => dialog.DialogResult = true), DispatcherPriority.Background); } };
                try
                {
                    var request = session.Control("start", Args("command", "show version"));
                    session.Feed("show version\r\ncorrelated output\r\n5420.2 # ");
                    var kinds = new HashSet<string>();
                    var records = (IEnumerable)history.GetMethod("ReadSession", StaticFlags).Invoke(null, new[] { Field(session.Window, "localSessionId") });
                    foreach (object entry in records)
                        if ((string)entry.GetType().GetProperty("RequestId").GetValue(entry, null) == (string)request["requestId"])
                            kinds.Add((string)entry.GetType().GetProperty("Kind").GetValue(entry, null));
                    Assert(kinds.Contains("command") && kinds.Contains("approval") && kinds.Contains("result") && kinds.Contains("output"), "Command, approval, result and output did not share one request ID.");
                }
                finally { inspectDialog = null; }
            }
            using (var session = new Session("full", "auto"))
            {
                ((CheckBox)Field(session.Window, "recordSession")).IsChecked = true;
                Action restore = BlockAuditFile(data);
                try
                {
                    Reject(() => session.Control("start", Args("command", "show version")), "Required logging dispatched a command when its audit write failed.");
                    Assert(session.Sent.Length == 0 && !String.IsNullOrEmpty((string)Field(session.Window, "auditWarning")), "A failed required audit wrote bytes or omitted its warning.");
                }
                finally { restore(); }
                Reject(() => session.Control("start", Args("command", "show version")), "Repairing storage silently resumed agent input without local retry.");
                Call(session.Window, "RetryRecording");
                session.Control("start", Args("command", "show version"));
                restore = BlockAuditFile(data);
                try { session.Feed("show version\r\noutput-write-failure\r\n5420.2 # "); }
                finally { restore(); }
                string sent = session.Sent;
                Assert(!String.IsNullOrEmpty((string)Field(session.Window, "auditWarning")), "Output recording failure was hidden.");
                Reject(() => session.Control("start", Args("command", "show ports")), "Output failure did not pause future commands.");
                Reject(() => session.Control("text", Args("text", "x")), "Output failure did not pause interactive text.");
                Reject(() => session.Control("key", Args("key", "Tab")), "Output failure did not pause interactive keys.");
                Reject(() => session.Control("cancel", Args()), "Output failure did not pause cancellation input.");
                Assert(session.Sent == sent, "Paused agent input wrote terminal bytes.");
                Call(session.Window, "RetryRecording");
                session.Control("start", Args("command", "show ports"));
                Assert(session.Sent == sent + "show ports\r" && Field(session.Window, "auditWarning") == null, "Local retry did not resume new input after repair.");
                session.Feed("show ports\r\ndone\r\n5420.3 # ");
            }
            using (var session = new Session("full", "auto"))
            {
                ((CheckBox)Field(session.Window, "recordSession")).IsChecked = true;
                string settingsPath = Path.Combine(data, "history", "settings.protected"); byte[] settings = File.ReadAllBytes(settingsPath);
                try
                {
                    File.WriteAllText(settingsPath, "corrupt fixture settings");
                    Reject(() => session.Control("start", Args("command", "show version")), "Unreadable recording policy allowed a command.");
                    Reject(() => session.Control("text", Args("text", "x")), "Unreadable recording policy allowed text.");
                    Reject(() => session.Control("key", Args("key", "Tab")), "Unreadable recording policy allowed a key.");
                    Reject(() => session.Control("cancel", Args()), "Unreadable recording policy allowed cancellation input.");
                    Assert(session.Sent.Length == 0, "Unreadable policy rejection wrote terminal bytes.");
                }
                finally { File.WriteAllBytes(settingsPath, settings); }
            }
        }
        finally { inspectDialog = null; platform.SetValue(null, root, null); }
    }
    private static Action BlockAuditFile(string data)
    {
        string path = Path.Combine(data, "history", DateTime.UtcNow.ToString("yyyyMMdd") + ".jsonl");
        string backup = path + ".fixture-backup";
        File.Move(path, backup); Directory.CreateDirectory(path);
        return delegate { Directory.Delete(path); File.Move(backup, path); };
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" "/out:$binary" $source
if ($LASTEXITCODE -ne 0) { throw 'Session controls fixture compilation failed.' }
& $binary $Executable $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Session controls checks failed.' }
Write-Output "Isolated session control test data: $testRoot"
