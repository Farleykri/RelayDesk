[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'persistent-sessions'
$source = Join-Path $testRoot 'PersistentSessionsFixture.cs'
$binary = Join-Path $testRoot 'PersistentSessionsFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal sealed class SshTerminal : IDisposable
    {
        internal static int Instances;
        internal readonly List<string> Sent = new List<string>();
        internal bool FailNextSend;
        internal Action BeforeSendFailure;
        internal event Action<string> Output;
        internal event Action Exited;
        internal bool IsRunning { get; private set; }
        internal SshTerminal(HostProfile profile) { Instances++; }
        internal static SshTerminal CreateLocalShell(string kind) { throw new InvalidOperationException("Local shells are not used by this fixture."); }
        internal static string LocalShellExecutable(string kind) { throw new InvalidOperationException("Local shells are not used by this fixture."); }
        internal void Start() { IsRunning = true; }
        internal void Send(string value)
        {
            if (!IsRunning) throw new InvalidOperationException("Fixture terminal closed.");
            if (FailNextSend)
            {
                FailNextSend = false;
                if (BeforeSendFailure != null) BeforeSendFailure();
                throw new IOException("Isolated fixture transport failure.");
            }
            Sent.Add(value);
        }
        internal void Emit(string value) { if (Output != null) Output(value); }
        public void Dispose() { IsRunning = false; if (Exited != null) Exited(); }
    }
}

internal static class PersistentSessionsFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string DummyPassword = "isolated-fixture-password-not-a-user-secret";
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static void Set(object value, string name, object data) { value.GetType().GetField(name, Flags).SetValue(value, data); }
    private static object Call(object value, string name, params object[] args) { return value.GetType().GetMethod(name, Flags).Invoke(value, args); }
    private static Exception Cause(Exception error) { while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException; return error; }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (Exception error) { if (!(Cause(error) is InvalidOperationException)) throw; rejected = true; }
        Assert(rejected, message);
    }
    private static HostProfile Profile(bool grant)
    {
        return new HostProfile { Name = "persistent fixture", Address = "192.0.2.42", User = "fixture", AgentCommandMode = "full", DeviceType = "linux", PersistentMcpAccess = grant };
    }
    private static void Save(HostProfile profile)
    {
        List<HostProfile> profiles = Platform.LoadProfiles();
        int index = profiles.FindIndex(item => item.Id == profile.Id);
        if (index < 0) profiles.Add(Platform.CopyProfile(profile)); else profiles[index] = Platform.CopyProfile(profile);
        Platform.SaveProfiles(profiles);
    }
    private static HostProfile Saved(string id) { return Platform.LoadProfiles().Single(item => item.Id == id); }
    private sealed class Fixture : IDisposable
    {
        internal readonly LiveSshWindow Window;
        internal readonly HostProfile Initial;
        internal SshTerminal Terminal { get { return (SshTerminal)Field(Window, "terminal"); } }
        internal Fixture(HostProfile profile)
        {
            Platform.NormalizeHostOptions(profile); Initial = Platform.CopyProfile(profile); Save(profile);
            Window = new LiveSshWindow(Platform.CopyProfile(profile));
            Set(Window, "hostIdentityInspector", new Func<HostProfile, HostKeyInspection>(value => new HostKeyInspection
            {
                HostToken = HostKeyTrust.HostToken(value), Exists = true, Conflict = false,
                KnownHostsPath = Path.Combine(Platform.DataDirectory, "fixture-known_hosts"),
                Lines = new List<string> { "synthetic fixture trust only" }, Summary = "Isolated trusted-host fixture."
            }));
            Call(Window, "StartTerminal");
            WaitForTerminal();
        }
        private void WaitForTerminal()
        {
            var frame = new DispatcherFrame(); var clock = System.Diagnostics.Stopwatch.StartNew();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += delegate { if (!(bool)Field(Window, "hostIdentityChecking") || clock.ElapsedMilliseconds > 2500) frame.Continue = false; };
            timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
            Assert(Terminal.IsRunning && (bool)Field(Window, "terminalStarted") && !(bool)Field(Window, "hostIdentityChecking"), "The isolated trusted host inspection did not start its fake terminal.");
        }
        internal void Reconnect() { Call(Window, "ReconnectSession"); WaitForTerminal(); }
        internal void Feed(string value) { Terminal.Emit(value); Call(Window, "DrainOutput"); }
        internal void Password(bool remember)
        {
            ((CheckBox)Field(Window, "rememberPassword")).IsChecked = remember;
            ((PasswordBox)Field(Window, "passwordInput")).Password = DummyPassword;
            Call(Window, "SendPassword");
        }
        internal Dictionary<string, object> State() { return Window.GetPersistentAccessState(); }
        internal Dictionary<string, object> Control(string operation, Dictionary<string, object> arguments)
        {
            return (Dictionary<string, object>)Call(Window, "ControlForAgent", Field(Window, "shareIdentity"), operation, arguments);
        }
        public void Dispose() { Call(Window, "CloseTerminal"); Window.Close(); }
    }
    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        try
        {
            TestAutomaticGrant(); TestRevokedAndPaused(); TestBrokerReuse(); TestReRequestPolicy(); TestAutomaticPassword(); TestKeyboardInteractiveRemember(); TestRememberPassword(); TestPasswordTransportFailure(); TestReconnectAndManualCache();
            Console.WriteLine("RelayDesk persistent auto-sharing, live revocation, persisted pause, broker reuse and local remembered/automatic-password checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(Cause(error)); return 1; }
    }
    private static void TestAutomaticGrant()
    {
        using (var fixture = new Fixture(Profile(true)))
        {
            Assert(!fixture.Window.IsShared, "Persistent access shared an unauthenticated terminal.");
            fixture.Feed("fixture@host:~# ");
            Assert(fixture.Window.IsShared && (string)fixture.State()["state"] == "ready" && fixture.Window.SharedSessionId != null, "An approved host did not share after reaching its authenticated prompt.");
            string id = fixture.Window.SharedSessionId;
            fixture.Feed("\r\nfixture@host:~# ");
            Assert(fixture.Window.SharedSessionId == id, "Repeated prompt output rotated the active shared session ID.");
        }
        using (var fixture = new Fixture(Profile(false)))
        {
            fixture.Feed("fixture@host:~# ");
            Assert(!fixture.Window.IsShared, "A host without a persistent grant auto-shared.");
            Reject(() => fixture.Window.RequestPersistentAccess(), "An unapproved host could request persistent access.");
        }
    }
    private static void TestRevokedAndPaused()
    {
        foreach (string change in new[] { "revoke", "pause", "blocked", "endpoint" })
        {
            using (var fixture = new Fixture(Profile(true)))
            {
                fixture.Feed("fixture@host:~# "); Assert(fixture.Window.IsShared, "Live revocation fixture failed to share.");
                HostProfile saved = Saved(fixture.Initial.Id);
                if (change == "revoke") saved.PersistentMcpAccess = false;
                else if (change == "pause") saved.PersistentMcpPaused = true;
                else if (change == "blocked") saved.AgentCommandMode = "blocked";
                else saved.Address = "192.0.2.99";
                Save(saved);
                Reject(() => fixture.Control("key", new Dictionary<string, object> { { "key", "Tab" } }), "Changed durable access still permitted terminal input: " + change);
                Assert(fixture.Terminal.Sent.Count == 0 && !fixture.Window.IsShared, "Revocation did not stop input and sharing: " + change);
            }
        }
        HostProfile paused;
        using (var fixture = new Fixture(Profile(true)))
        {
            fixture.Feed("fixture@host:~# ");
            Call(fixture.Window, "TakeOverForTyping");
            paused = Saved(fixture.Initial.Id);
            Assert(paused.PersistentMcpPaused && !fixture.Window.IsShared, "Taking the keyboard did not persist a host-wide pause.");
            fixture.Feed("\r\nfixture@host:~# ");
            Assert(!fixture.Window.IsShared, "Prompt output resumed a paused host without consent.");
        }
        using (var reopened = new Fixture(paused))
        {
            reopened.Feed("fixture@host:~# ");
            Assert(!reopened.Window.IsShared && (string)reopened.State()["state"] == "paused", "Reopening bypassed the persisted take-control pause.");
            Reject(() => reopened.Window.RequestPersistentAccess(), "A paused host reopened through persistent access.");
            Call(reopened.Window, "ResumePersistentHost");
            Assert(reopened.Window.IsShared && !Saved(paused.Id).PersistentMcpPaused, "Explicit resume did not restore the approved host.");
            Call(reopened.Window, "ToggleSharing");
            Assert(!reopened.Window.IsShared && Saved(paused.Id).PersistentMcpPaused, "Pause MCP host did not persist its stop state.");
        }
    }
    private static void TestBrokerReuse()
    {
        using (var fixture = new Fixture(Profile(true)))
        {
            fixture.Feed("fixture@host:~# "); string sessionId = fixture.Window.SharedSessionId;
            int instances = SshTerminal.Instances, opens = 0;
            using (var broker = new PersistentHostAccess(profile => { opens++; return fixture.Window; }, id => id == fixture.Initial.Id ? fixture.Window : null))
            {
                var first = (Dictionary<string, object>)Call(broker, "OpenHost", fixture.Initial.Id);
                var second = (Dictionary<string, object>)Call(broker, "OpenHost", fixture.Initial.Id);
                Assert((string)first["state"] == "ready" && (string)first["sessionId"] == sessionId && (string)second["sessionId"] == sessionId && SshTerminal.Instances == instances && opens == 2, "Opening an existing approved host duplicated its terminal or changed its shared ID.");
                HostProfile saved = Saved(fixture.Initial.Id); saved.PersistentMcpAccess = false; Save(saved);
                Reject(() => Call(broker, "OpenHost", fixture.Initial.Id), "The broker reopened a revoked persistent host.");
            }
        }
    }
    private static void TestReRequestPolicy()
    {
        foreach (string change in new[] { "mode", "device", "shorter", "longer" })
        {
            HostProfile initial = Profile(true); initial.ShareMinutes = 10;
            using (var fixture = new Fixture(initial))
            {
                fixture.Feed("fixture@host:~# ");
                string oldId = fixture.Window.SharedSessionId;
                DateTime oldExpiry = (DateTime)Field(fixture.Window, "shareExpires");
                fixture.Window.RequestPersistentAccess();
                Assert(fixture.Window.SharedSessionId == oldId && (DateTime)Field(fixture.Window, "shareExpires") == oldExpiry,
                    "Re-requesting unchanged access rotated or extended its grant.");
                HostProfile saved = Saved(initial.Id);
                if (change == "mode") saved.AgentCommandMode = "diagnostics";
                else if (change == "device") saved.DeviceType = "generic";
                else saved.ShareMinutes = change == "shorter" ? 1 : 20;
                Save(saved);
                Reject(() => fixture.Window.RequestPersistentAccess(), "Re-requesting access swallowed a durable policy change: " + change);
                Assert(!fixture.Window.IsShared && !(bool)Field(fixture.Window, "persistentAccessRequested"), "A changed policy retained or automatically resumed its old grant.");
                fixture.Window.RequestPersistentAccess();
                Assert(fixture.Window.IsShared && fixture.Window.SharedSessionId != oldId && (DateTime)Field(fixture.Window, "shareExpires") <= oldExpiry,
                    "Revised access reused an old ID or extended the original grant: " + change);
                if (change == "shorter") Assert((DateTime)Field(fixture.Window, "shareExpires") <= DateTime.UtcNow.AddMinutes(1), "A shortened duration did not apply to revised access.");
            }
        }
        using (var fixture = new Fixture(Profile(true)))
        {
            fixture.Feed("fixture@host:~# ");
            Set(fixture.Window, "shareExpires", DateTime.UtcNow.AddSeconds(-1));
            Reject(() => fixture.Window.RequestPersistentAccess(), "Re-requesting an expired grant renewed access instead of pausing it.");
            Assert(!fixture.Window.IsShared && Saved(fixture.Initial.Id).PersistentMcpPaused, "Expired re-request did not persist its pause.");
            Call(fixture.Window, "ResumePersistentHost");
            Assert(fixture.Window.IsShared && !Saved(fixture.Initial.Id).PersistentMcpPaused, "Explicit local resume did not start a new grant after expiry.");
        }
        HostProfile running = Profile(true); running.ShareMinutes = 10;
        using (var fixture = new Fixture(running))
        {
            fixture.Feed("fixture@host:~# ");
            DateTime oldExpiry = (DateTime)Field(fixture.Window, "shareExpires");
            fixture.Control("start", new Dictionary<string, object> { { "command", "uptime" } });
            HostProfile saved = Saved(running.Id); saved.ShareMinutes = 20; Save(saved);
            Reject(() => fixture.Window.RequestPersistentAccess(), "A running command hid a revised host policy.");
            fixture.Feed("uptime\r\nreply\r\nfixture@host:~# ");
            Assert(!fixture.Window.IsShared, "A prompt automatically resumed access revoked by a policy change.");
            fixture.Window.RequestPersistentAccess();
            Assert(fixture.Window.IsShared && (DateTime)Field(fixture.Window, "shareExpires") <= oldExpiry, "Delayed re-sharing extended the previous active deadline.");
        }
    }
    private static HostProfile PasswordProfile(bool grant)
    {
        HostProfile profile = Profile(grant);
        profile.CredentialId = CredentialVault.Save("automatic login fixture", DummyPassword, "password");
        profile.AutoSignIn = true;
        return profile;
    }
    private static void TestAutomaticPassword()
    {
        foreach (string prompt in new[] { "fixture@192.0.2.42's password:" })
        {
            using (var fixture = new Fixture(PasswordProfile(true)))
            {
                fixture.Feed(prompt);
                Assert(fixture.Terminal.Sent.Count == 1 && fixture.Terminal.Sent[0] == DummyPassword + "\r", "A narrow initial login prompt did not receive exactly one local password attempt.");
                fixture.Feed("\r\nPermission denied, please try again.\r\n" + prompt);
                fixture.Feed("\r\n" + prompt);
                Assert(fixture.Terminal.Sent.Count == 1 && (string)fixture.State()["state"] == "authentication_failed", "Automatic authentication retried after failure.");
            }
        }
        foreach (string prompt in new[] { "Password:", "(fixture@192.0.2.42) Password:", "Enter passphrase for key 'fixture':", "Passphrase:", "OTP:", "Verification code:", "[sudo] password for fixture:", "sudo's password:", "other@192.0.2.42's password:", "fixture@192.0.2.99's password:" })
        {
            using (var fixture = new Fixture(PasswordProfile(true)))
            {
                fixture.Feed(prompt);
                Assert(fixture.Terminal.Sent.Count == 0, "A non-login challenge received the stored password: " + prompt);
            }
        }
        using (var fixture = new Fixture(PasswordProfile(false)))
        {
            fixture.Feed("fixture@192.0.2.42's password:"); fixture.Feed("\r\nfixture@host:~# ");
            Assert(fixture.Terminal.Sent.Count == 1 && !fixture.Window.IsShared, "Automatic local sign-in granted MCP access to a manual-only host.");
        }
        using (var fixture = new Fixture(PasswordProfile(true)))
        {
            fixture.Feed("fixture@192.0.2.42's password:"); fixture.Feed("\r\nfixture@host:~# ");
            int before = fixture.Terminal.Sent.Count;
            fixture.Feed("\r\nPassword:");
            Assert(fixture.Terminal.Sent.Count == before, "An authenticated terminal reused its initial-login password for a later challenge.");
        }
    }
    private static void TestKeyboardInteractiveRemember()
    {
        foreach (bool ipv6 in new[] { false, true })
        {
            HostProfile profile = Profile(true);
            if (ipv6) profile.Address = "2001:db8::42";
            string prompt = ipv6 ? "(fixture@[2001:db8::42]) Password:" : "(fixture@192.0.2.42) Password:";
            using (var fixture = new Fixture(profile))
            {
                int credentials = CredentialVault.List().Count;
                fixture.Feed(prompt);
                Assert(((PasswordBox)Field(fixture.Window, "passwordInput")).IsEnabled && ((CheckBox)Field(fixture.Window, "rememberPassword")).IsEnabled, "The identity-bound keyboard-interactive password prompt disabled Remember while allowing local password input.");
                fixture.Password(true);
                Assert(CredentialVault.List().Count == credentials && !Saved(profile.Id).AutoSignIn && Field(fixture.Window, "pendingRememberedPassword") != null, "Keyboard-interactive Remember saved a password before authentication.");
                fixture.Feed("\r\nWelcome to TrueNAS\r\nfixture@truenas[~]# ");
                HostProfile saved = Saved(profile.Id); string secret;
                Assert(saved.AutoSignIn && CredentialVault.List().Count == credentials + 1 && CredentialVault.TryGetForAutomaticSignIn(saved.CredentialId, out secret) && secret == DummyPassword, "The checked keyboard-interactive login password was not remembered after the authenticated TrueNAS prompt.");
            }
        }
        foreach (string prompt in new[] { "(other@192.0.2.42) Password:", "(fixture@192.0.2.99) Password:", "(fixture@192.0.2.42) OTP:", "(fixture@192.0.2.42) Verification code:", "[sudo] password for fixture:", "sudo's password:" })
        {
            using (var fixture = new Fixture(Profile(true)))
            {
                fixture.Feed(prompt);
                Assert(!((CheckBox)Field(fixture.Window, "rememberPassword")).IsEnabled, "Remember was enabled for another identity, sudo or a one-time challenge: " + prompt);
                Assert(fixture.Terminal.Sent.Count == 0, "An excluded keyboard-interactive challenge received automatic input.");
            }
        }
    }
    private static void TestRememberPassword()
    {
        using (var failed = new Fixture(Profile(true)))
        {
            int credentials = CredentialVault.List().Count;
            failed.Feed("fixture@192.0.2.42's password:"); failed.Password(true);
            var pending = (byte[])Field(failed.Window, "pendingRememberedPassword");
            Assert(pending != null && CredentialVault.List().Count == credentials && !Saved(failed.Initial.Id).AutoSignIn, "Remember persisted a password before authentication completed.");
            failed.Feed("\r\nPermission denied\r\nfixture@192.0.2.42's password:");
            Assert(Field(failed.Window, "pendingRememberedPassword") == null && pending.All(value => value == 0) && CredentialVault.List().Count == credentials && !Saved(failed.Initial.Id).AutoSignIn, "Failed login retained or stored a remembered password.");
        }
        using (var fixture = new Fixture(Profile(true)))
        {
            int credentials = CredentialVault.List().Count;
            fixture.Feed("Password:"); fixture.Password(true);
            var pending = (byte[])Field(fixture.Window, "pendingRememberedPassword");
            fixture.Feed("\r\nWelcome\r\nfixture@host:~# ");
            HostProfile saved = Saved(fixture.Initial.Id); string secret;
            Assert(saved.AutoSignIn && saved.CredentialId != null && CredentialVault.List().Count == credentials + 1 && CredentialVault.TryGetForAutomaticSignIn(saved.CredentialId, out secret) && secret == DummyPassword, "Authenticated remember did not save and link a local encrypted password.");
            Assert(Field(fixture.Window, "pendingRememberedPassword") == null && pending.All(value => value == 0), "Successful remember retained its temporary plaintext buffer.");
            string profiles = File.ReadAllText(Path.Combine(Platform.DataDirectory, "profiles.json"));
            string state = new JavaScriptSerializer().Serialize(fixture.State()) + new JavaScriptSerializer().Serialize(fixture.Control("inspect", new Dictionary<string, object>()));
            Assert(!profiles.Contains(DummyPassword) && !state.Contains(DummyPassword), "A remembered password appeared in profile JSON or MCP state.");
            string history = Path.Combine(Platform.DataDirectory, "history");
            if (Directory.Exists(history)) foreach (string path in Directory.GetFiles(history, "*.jsonl", SearchOption.AllDirectories))
                Assert(!File.ReadAllText(path).Contains(DummyPassword), "A remembered password appeared in local audit output.");
        }
        using (var challenge = new Fixture(Profile(true)))
        {
            int credentials = CredentialVault.List().Count;
            challenge.Feed("Verification code:"); challenge.Password(true); challenge.Feed("\r\nfixture@host:~# ");
            Assert(CredentialVault.List().Count == credentials && !Saved(challenge.Initial.Id).AutoSignIn && Field(challenge.Window, "pendingRememberedPassword") == null, "An OTP challenge was stored as a remembered SSH password.");
        }
    }
    private static void TestPasswordTransportFailure()
    {
        using (var fixture = new Fixture(Profile(true)))
        {
            int credentials = CredentialVault.List().Count;
            byte[] attempted = null;
            fixture.Feed("fixture@192.0.2.42's password:");
            fixture.Terminal.FailNextSend = true;
            fixture.Terminal.BeforeSendFailure = delegate { attempted = (byte[])Field(fixture.Window, "pendingRememberedPassword"); };
            fixture.Password(true);
            Assert(attempted != null && attempted.Length > 0 && attempted.All(value => value == 0) && Field(fixture.Window, "pendingRememberedPassword") == null, "A failed password transport retained its remembered plaintext buffer.");
            Assert(fixture.Terminal.Sent.Count == 0 && CredentialVault.List().Count == credentials && !Saved(fixture.Initial.Id).AutoSignIn, "A failed password write submitted or stored the credential.");
            fixture.Feed("\r\nUnrelated terminal output\r\nfixture@host:~# ");
            HostProfile saved = Saved(fixture.Initial.Id);
            Assert(CredentialVault.List().Count == credentials && !saved.AutoSignIn && saved.CredentialId == null, "A later unrelated prompt committed the password from a failed transport write.");
        }
    }
    private static void TestReconnectAndManualCache()
    {
        using (var fixture = new Fixture(Profile(true)))
        {
            fixture.Feed("fixture@192.0.2.42's password:"); fixture.Password(true);
            var pending = (byte[])Field(fixture.Window, "pendingRememberedPassword");
            SshTerminal old = fixture.Terminal;
            fixture.Reconnect();
            Assert(!Object.ReferenceEquals(old, fixture.Terminal) && Field(fixture.Window, "pendingRememberedPassword") == null && pending.All(value => value == 0) && !(bool)Field(fixture.Window, "autoPasswordAttempted") && !(bool)Field(fixture.Window, "automaticLoginFailed"), "Reconnect retained old authentication attempt or plaintext remember state.");
            fixture.Feed("fixture@192.0.2.42's password:");
            Assert(fixture.Terminal.Sent.Count == 0, "Reconnect reused an uncommitted remembered password.");
        }
        using (var fixture = new Fixture(PasswordProfile(true)))
        {
            fixture.Feed("fixture@192.0.2.42's password:"); Assert(fixture.Terminal.Sent.Count == 1, "Reconnect fixture did not perform its initial attempt.");
            fixture.Reconnect(); fixture.Feed("fixture@192.0.2.42's password:");
            Assert(fixture.Terminal.Sent.Count == 1, "A new connection did not reset the one-attempt automatic-login gate.");
        }
        string id = CredentialVault.Save("manual cache fixture", DummyPassword, "password"); CredentialVault.Unlock(id);
        var tools = new HostToolsWindow(Profile(false)); tools.Close(); string manual;
        Assert(CredentialVault.TryGetUnlocked(id, out manual) && manual == DummyPassword, "Closing Host tools locked an explicitly unlocked manual credential before app shutdown.");
        CredentialVault.Lock(); Assert(!CredentialVault.TryGetUnlocked(id, out manual), "Explicit vault lock did not clear manual credentials.");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$desktopSources = @(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Filter '*.cs' -File | Where-Object { $_.Name -notin 'SshTerminal.cs', 'Mcp.cs', 'AgentFiles.cs' } | ForEach-Object FullName)
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:PersistentSessionsFixture `
    /reference:System.Web.Extensions.dll /reference:System.Security.dll /reference:System.Data.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
    "/out:$binary" @desktopSources $source
if ($LASTEXITCODE -ne 0) { throw 'Persistent session fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Persistent session checks failed.' }
Write-Output "Isolated persistent session test data: $testRoot"
