[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'persistent-host-access'
$fixtureSource = Join-Path $testRoot 'PersistentHostFixture.cs'
$fixtureBinary = Join-Path $testRoot 'PersistentHostFixture.exe'

@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal static class Workbench { internal static void UseDarkTitle(Window value) { } }

    internal sealed class LocalShellWindow
    {
        internal string ShellKind { get; private set; }
        internal HostProfile Profile { get; private set; }
        internal bool IsRunning { get; private set; }
        internal event EventHandler StatusChanged;
        internal LocalShellWindow(string kind) { ShellKind = kind; Profile = new HostProfile { Id = "local-shell-" + kind, Name = kind }; }
        internal UIElement TakeSessionContent() { return new Grid(); }
        internal void StartEmbeddedSession() { IsRunning = true; if (StatusChanged != null) StatusChanged(this, EventArgs.Empty); }
        internal void CloseEmbeddedSession() { IsRunning = false; if (StatusChanged != null) StatusChanged(this, EventArgs.Empty); }
        internal void OnAppLocked(bool disconnect) { IsRunning = false; }
        internal void OnAppUnlocked() { }
    }

    internal sealed class LiveSshWindow
    {
        internal string ProfileId;
        internal bool IsClosed;
        internal bool IsShared;
        internal bool IsAgentActive { get { return false; } }
        internal string AgentAccessStatus = "login_required";
        internal string SharedSessionId;
        internal int Requests;
        internal Action OnRequest;
        internal event EventHandler StatusChanged;
        internal LiveSshWindow(HostProfile profile) { ProfileId = profile.Id; }
        internal void RequestPersistentAccess()
        {
            Requests++;
            if (OnRequest != null) OnRequest();
            if (AgentAccessStatus == "ready") { IsShared = true; if (SharedSessionId == null) SharedSessionId = Guid.NewGuid().ToString("N"); }
            if (StatusChanged != null) StatusChanged(this, EventArgs.Empty);
        }
        internal Dictionary<string, object> GetPersistentAccessState()
        {
            return new Dictionary<string, object> { { "id", ProfileId }, { "state", AgentAccessStatus }, { "secret", "must not be exposed" } };
        }
        internal UIElement TakeSessionContent() { return new Grid { Children = { new TextBlock { Text = "Isolated terminal fixture" } } }; }
        internal void StartEmbeddedSession() { }
        internal void CloseEmbeddedSession() { IsClosed = true; IsShared = false; if (StatusChanged != null) StatusChanged(this, EventArgs.Empty); }
        internal void ApplyHostOptions(HostProfile profile) { }
        internal void OnAppLocked(bool disconnect) { IsShared = false; SharedSessionId = null; }
        internal void OnAppUnlocked() { }
    }

    internal static class LiveSshBridge
    {
        internal static Func<Dictionary<string, object>> List;
        internal static Func<string, Dictionary<string, object>> Open;
        internal sealed class Lease : IDisposable { public void Dispose() { List = null; Open = null; } }
        internal static IDisposable ServeHosts(Func<Dictionary<string, object>> list, Func<string, Dictionary<string, object>> open)
        {
            if (List != null || Open != null) throw new InvalidOperationException("Duplicate fixture provider.");
            List = list; Open = open; return new Lease();
        }
    }
}

internal static class PersistentHostFixture
{
    private static int callbacks;
    private static int creations;
    private static int callbackThread;
    private static readonly Dictionary<string, LiveSshWindow> terminals = new Dictionary<string, LiveSshWindow>();

    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        try
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            TestBroker();
            TestWorkspaceReuse();
            application.Shutdown();
            Console.WriteLine("RelayDesk persistent host broker, durable grants, pause, UI dispatch and workspace reuse checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }
    private static HostProfile Host(string name, bool allowed)
    {
        return new HostProfile { Name = name, Address = "192.0.2.42", User = "fixture", PersistentMcpAccess = allowed, Notes = "retain unrelated host notes" };
    }
    private static void Update(string id, Action<HostProfile> edit)
    {
        List<HostProfile> profiles = Platform.LoadProfiles();
        edit(profiles.Single(item => item.Id == id));
        Platform.SaveProfiles(profiles);
    }
    private static LiveSshWindow OpenOrReuse(HostProfile profile)
    {
        callbacks++;
        callbackThread = Thread.CurrentThread.ManagedThreadId;
        LiveSshWindow terminal;
        if (!terminals.TryGetValue(profile.Id, out terminal) || terminal.IsClosed)
        { terminal = new LiveSshWindow(profile); terminals[profile.Id] = terminal; creations++; }
        return terminal;
    }
    private static object[] Listed() { return (object[])LiveSshBridge.List()["hosts"]; }
    private static Dictionary<string, object> Listed(string id)
    {
        return Listed().Cast<Dictionary<string, object>>().Single(item => (string)item["id"] == id);
    }

    private static void TestBroker()
    {
        HostProfile allowed = Host("Approved terminal", true);
        HostProfile paused = Host("Paused terminal", true); paused.PersistentMcpPaused = true;
        HostProfile denied = Host("Not granted", false);
        HostProfile blocked = Host("Blocked terminal", true); blocked.AgentCommandMode = "blocked";
        HostProfile putty = Host("PuTTY only", true); putty.PuttySession = "fixture session";
        Platform.SaveProfiles(new List<HostProfile> { allowed, paused, denied, blocked, putty });
        int uiThread = Thread.CurrentThread.ManagedThreadId;
        Func<Dictionary<string, object>> staleList;
        using (var broker = new PersistentHostAccess(OpenOrReuse, id => terminals.ContainsKey(id) ? terminals[id] : null))
        {
            staleList = LiveSshBridge.List;
            Assert(Listed().Length == 2 && callbacks == 0 && creations == 0, "Listing persistent hosts opened a connection or exposed an unapproved host.");
            Assert((string)Listed(allowed.Id)["state"] == "unavailable" && (string)Listed(paused.Id)["state"] == "paused", "Disconnected and paused states were not distinguished.");
            Assert((string)LiveSshBridge.Open(paused.Id)["state"] == "paused" && callbacks == 0, "Opening a paused host bypassed its durable pause.");
            Reject(() => LiveSshBridge.Open(denied.Id), "A host without persistent approval was opened.");
            Reject(() => LiveSshBridge.Open(blocked.Id), "A blocked host was opened.");
            Reject(() => LiveSshBridge.Open(Guid.NewGuid().ToString("N")), "An unknown host ID was opened.");

            var first = LiveSshBridge.Open(allowed.Id);
            Assert((string)first["state"] == "login_required" && first["sessionId"] == null && callbacks == 1 && creations == 1, "Opening an approved host did not report its login requirement.");
            LiveSshWindow terminal = terminals[allowed.Id];
            Assert(terminal.Requests == 1 && callbackThread == uiThread, "Persistent-access request did not run on the UI thread.");
            terminal.AgentAccessStatus = "connecting";
            Assert((string)LiveSshBridge.Open(allowed.Id)["state"] == "connecting" && creations == 1, "Repeated opening duplicated an existing connection.");
            terminal.AgentAccessStatus = "ready";
            var ready = LiveSshBridge.Open(allowed.Id);
            Assert((string)ready["state"] == "ready" && (string)ready["sessionId"] == terminal.SharedSessionId && ready.Count == 4 && !ready.ContainsKey("secret"), "Ready access did not return only the approved host/session descriptor.");
            int requestCount = terminal.Requests;
            Listed();
            Assert(terminal.Requests == requestCount, "A host-list read requested or resumed persistent access.");

            Update(allowed.Id, item => item.PersistentMcpAccess = false);
            Assert(Listed().Length == 1, "Revoked host approval remained discoverable.");
            Reject(() => LiveSshBridge.Open(allowed.Id), "Opening used a stale cached approval.");
            Assert(terminal.Requests == requestCount, "A revoked host received another access request.");
            Update(allowed.Id, item => { item.PersistentMcpAccess = true; item.Notes = "changed independently"; });
            PersistentHostAccess.SetPaused(allowed.Id, true);
            HostProfile stored = Platform.LoadProfiles().Single(item => item.Id == allowed.Id);
            Assert(stored.PersistentMcpPaused && stored.Notes == "changed independently" && stored.PersistentMcpAccess, "Pausing overwrote unrelated host settings or revoked its grant.");
            Assert((string)LiveSshBridge.Open(allowed.Id)["state"] == "paused" && terminal.Requests == requestCount, "Opening automatically resumed a manually paused host.");
            Update(allowed.Id, item => item.PersistentMcpPaused = false);
            Assert(PersistentHostAccess.IsAllowed(Platform.LoadProfiles().Single(item => item.Id == allowed.Id)), "An explicit profile-editor resume remained blocked by a stale in-process pause.");
            PersistentHostAccess.SetPaused(allowed.Id, true);
            PersistentHostAccess.SetPaused(allowed.Id, false);
            Assert(PersistentHostAccess.IsAllowed(Platform.LoadProfiles().Single(item => item.Id == allowed.Id)), "Explicit resume did not clear the pause.");

            HostProfile future = Host("Added after broker start", true);
            var profiles = Platform.LoadProfiles(); profiles.Add(future); Platform.SaveProfiles(profiles);
            Assert(Listed().Cast<Dictionary<string, object>>().Any(item => (string)item["id"] == future.Id), "A newly saved approved host required a broker restart to appear.");
            Update(future.Id, item => item.Name = "safe\tname\u200b");
            Assert((string)Listed(future.Id)["name"] == "safename", "A persistent-host descriptor exposed control or invisible-format characters.");

            terminal.IsClosed = true;
            LiveSshBridge.Open(allowed.Id);
            Assert(creations == 2 && !Object.ReferenceEquals(terminal, terminals[allowed.Id]), "A closed or invalidated session was reused.");

            int beforeWorker = callbacks;
            Task<Dictionary<string, object>> worker = Task.Factory.StartNew(() => LiveSshBridge.Open(allowed.Id));
            Pump(worker, 2000);
            Assert(callbacks == beforeWorker + 1 && callbackThread == uiThread && worker.Result.ContainsKey("state"), "A pipe-worker callback bypassed UI dispatch.");

            string originalDirectory = Platform.DataDirectoryOverride;
            Platform.DataDirectoryOverride = Path.Combine(originalDirectory, "other workspace");
            Reject(() => LiveSshBridge.List(), "A running broker silently switched profile stores.");
            Platform.DataDirectoryOverride = originalDirectory;

            terminal = terminals[allowed.Id];
            int beforeRevocation = terminal.Requests;
            terminal.OnRequest = () => Update(allowed.Id, item => item.PersistentMcpAccess = false);
            Reject(() => LiveSshBridge.Open(allowed.Id), "Approval revoked during access was still advertised as ready.");
            Assert(terminal.Requests == beforeRevocation + 1, "The revocation fixture did not reach the final access check.");
            terminal.OnRequest = null;
            Update(allowed.Id, item => item.PersistentMcpAccess = true);

            int beforeExpired = callbacks;
            Task expired = Task.Factory.StartNew(() => LiveSshBridge.Open(allowed.Id));
            Thread.Sleep(3300);
            Assert(expired.IsCompleted && expired.IsFaulted, "A queued access request did not expire while the UI was unavailable.");
            DrainDispatcher();
            Assert(callbacks == beforeExpired, "An expired access request opened a terminal after timing out.");
        }
        Assert(LiveSshBridge.List == null && LiveSshBridge.Open == null, "Disposing the broker left its provider registered.");
        Reject(() => staleList(), "A disposed provider still exposed approved hosts.");

        string profilesPath = Path.Combine(Platform.DataDirectory, "profiles.json");
        string original = File.ReadAllText(profilesPath);
        File.Delete(profilesPath);
        Directory.CreateDirectory(profilesPath);
        bool failed = false;
        try { PersistentHostAccess.SetPaused(allowed.Id, true); }
        catch (IOException) { failed = true; }
        catch (UnauthorizedAccessException) { failed = true; }
        finally { Directory.Delete(profilesPath); File.WriteAllText(profilesPath, original); }
        Assert(failed && !PersistentHostAccess.IsAllowed(allowed), "A failed pause write left the host available in the current process.");
        PersistentHostAccess.SetPaused(allowed.Id, false);
    }

    private static void TestWorkspaceReuse()
    {
        HostProfile profile = Host("Workspace fixture", true);
        var workspace = new WorkspaceWindow { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        try
        {
            workspace.Show();
            var connected = new LiveSshWindow(profile) { IsShared = true, AgentAccessStatus = "ready", SharedSessionId = Guid.NewGuid().ToString("N") };
            var pending = new LiveSshWindow(profile) { AgentAccessStatus = "login_required" };
            workspace.AddSession(connected, profile);
            workspace.AddSession(pending, profile);
            Assert(Object.ReferenceEquals(workspace.FindSession(profile.Id), connected), "Workspace lookup did not prefer an existing shared connection.");
            connected.IsClosed = true;
            Assert(Object.ReferenceEquals(workspace.FindSession(profile.Id), pending), "Workspace lookup returned a closed or invalidated session.");
            Assert(workspace.FocusSession(pending), "Workspace could not focus an existing visible session.");
            pending.IsClosed = true;
            Assert(workspace.FindSession(profile.Id) == null && !workspace.FocusSession(pending), "Workspace reused a session that was no longer eligible.");
        }
        finally { workspace.Close(); }
    }

    private static void Pump(Task task, int milliseconds)
    {
        var frame = new DispatcherFrame();
        var age = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += delegate { if (task.IsCompleted || age.ElapsedMilliseconds >= milliseconds) frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame); timer.Stop();
        Assert(task.IsCompleted, "The fixture UI dispatch timed out.");
        task.GetAwaiter().GetResult();
    }

    private static void DrainDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; }));
        Dispatcher.PushFrame(frame);
    }
}
'@ | Set-Content -LiteralPath $fixtureSource -Encoding UTF8

& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /reference:System.Security.dll /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:PersistentHostFixture "/out:$fixtureBinary" `
    "/reference:$(Join-Path $wpf 'WindowsBase.dll')" `
    "/reference:$(Join-Path $wpf 'PresentationCore.dll')" `
    "/reference:$(Join-Path $wpf 'PresentationFramework.dll')" `
    "/reference:$(Join-Path $framework 'System.Xaml.dll')" `
    "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')" `
    (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\PersistentHostAccess.cs') (Join-Path $project 'src\WorkspaceWindow.cs') $fixtureSource
if ($LASTEXITCODE -ne 0) { throw 'Persistent host fixture compilation failed.' }
& $fixtureBinary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Persistent host access checks failed.' }
Write-Output "Isolated persistent host test data: $testRoot"
