[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'host-identity-preflight'
$source = Join-Path $testRoot 'HostIdentityPreflightFixture.cs'
$binary = Join-Path $testRoot 'HostIdentityPreflightFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal sealed class SshTerminal : IDisposable
    {
        internal event Action<string> Output;
        internal event Action Exited;
        internal bool IsRunning { get; private set; }
        internal int Starts;
        internal SshTerminal(HostProfile profile) { }
        internal static SshTerminal CreateLocalShell(string kind) { throw new InvalidOperationException("Local shells are not used by this fixture."); }
        internal static string LocalShellExecutable(string kind) { throw new InvalidOperationException("Local shells are not used by this fixture."); }
        internal void Start() { Starts++; IsRunning = true; }
        internal void Send(string value) { throw new InvalidOperationException("No SSH input is expected in this fixture."); }
        internal void Emit(string value) { if (Output != null) Output(value); }
        public void Dispose() { bool running = IsRunning; IsRunning = false; if (running && Exited != null) Exited(); }
    }
    internal sealed class HostKeyInspection
    {
        internal bool Conflict;
        internal string Summary;
        internal List<string> Lines = new List<string>();
        internal bool HasMatchingEntries { get { return Lines.Count != 0; } }
    }
    internal static class HostKeyTrust
    {
        internal static HostKeyInspection InspectExisting(HostProfile profile)
        {
            throw new InvalidOperationException("The isolated fixture must inject its known-host inspection.");
        }
    }
    internal sealed class HostKeyTrustWindow
    {
        internal static Func<bool?> Verify;
        internal static int Dialogs;
        internal Window Owner { get; set; }
        internal HostKeyTrustWindow(HostProfile profile) { }
        internal bool? ShowDialog() { Dialogs++; return Verify == null ? false : Verify(); }
    }
}

internal static class HostIdentityPreflightFixture
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static int assertions;
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static object Call(object value, string name, params object[] args) { return value.GetType().GetMethod(name, Flags).Invoke(value, args); }
    private static SshTerminal Terminal(LiveSshWindow value) { return (SshTerminal)Field(value, "terminal"); }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
    private static HostKeyInspection Known() { return new HostKeyInspection { Lines = new List<string> { "synthetic trusted identity" } }; }
    private static void Inspect(LiveSshWindow window, Func<HostProfile, HostKeyInspection> inspect)
    {
        window.GetType().GetField("hostIdentityInspector", Flags).SetValue(window, inspect);
    }
    private static LiveSshWindow Create(string name, Func<HostProfile, HostKeyInspection> inspect, string jump)
    {
        var profile = new HostProfile { Name = name, Address = "fixture.invalid", User = "fixture", JumpHost = jump, PersistentMcpAccess = true };
        var profiles = Platform.LoadProfiles(); profiles.Add(profile); Platform.SaveProfiles(profiles);
        var window = new LiveSshWindow(profile);
        Inspect(window, inspect);
        return window;
    }
    private static LiveSshWindow Create(string name, Func<HostProfile, HostKeyInspection> inspect) { return Create(name, inspect, null); }
    private static void PumpUntil(Func<bool> complete)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(4);
        while (!complete() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; }));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(1);
        }
        Assert(complete(), "An isolated identity-check callback did not settle before its deadline.");
    }
    private static void PumpForCallback()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
        var frame = new DispatcherFrame();
        timer.Tick += delegate { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static void Settled(LiveSshWindow window) { PumpUntil(() => !(bool)Field(window, "hostIdentityChecking")); }
    private static Border Banner(LiveSshWindow window) { return (Border)Field(window, "hostIdentityBanner"); }
    private static string Status(LiveSshWindow window) { return ((TextBlock)Field(window, "status")).Text; }
    private static void Close(LiveSshWindow window) { Call(window, "CloseTerminal"); window.Close(); }
    [STAThread]
    internal static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        try
        {
            KnownAndPending();
            UnknownAndUserVerification();
            ConflictsAndErrors();
            ClosedAndReplacedChecks();
            StaleVerificationDialogs();
            ChangedIdentityAndJumpRoute();
            Console.WriteLine("RelayDesk SSH identity preflight checks passed (" + assertions + " assertions; no network, real known_hosts, or credentials).");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void KnownAndPending()
    {
        using (var release = new ManualResetEventSlim(false))
        using (var entered = new ManualResetEventSlim(false))
        {
            int inspections = 0;
            var window = Create("known", value => { Interlocked.Increment(ref inspections); entered.Set(); release.Wait(); return Known(); });
            try
            {
                window.StartEmbeddedSession();
                Assert(entered.Wait(1000), "The inspection did not start asynchronously.");
                window.StartEmbeddedSession(); window.RequestPersistentAccess(); window.RequestPersistentAccess();
                Assert(inspections == 1 && Terminal(window).Starts == 0 && window.AgentAccessStatus == "connecting", "Repeated opens duplicated the pending inspection or started SSH early.");
                Assert(HostKeyTrustWindow.Dialogs == 0, "Opening a host unexpectedly opened a modal verification dialog.");
                release.Set(); Settled(window);
                Assert(Terminal(window).Starts == 1 && Banner(window).Visibility == Visibility.Collapsed, "A trusted saved identity did not connect normally.");
                window.StartEmbeddedSession();
                Assert(Terminal(window).Starts == 1, "Repeated startup started the same SSH terminal twice.");
            }
            finally { release.Set(); Close(window); }
        }
    }
    private static void UnknownAndUserVerification()
    {
        bool trusted = false;
        var window = Create("unknown", value => trusted ? Known() : new HostKeyInspection());
        try
        {
            window.StartEmbeddedSession(); Settled(window);
            SshTerminal original = Terminal(window);
            Assert(original.Starts == 0 && window.RequiresHostIdentityVerification && window.AgentAccessStatus == "unavailable", "An unknown identity reached SSH or was not exposed as unavailable.");
            Assert(Banner(window).Visibility == Visibility.Visible && ((Button)Field(window, "hostIdentityVerify")).IsEnabled, "First-use verification was hidden or inaccessible.");
            DockPanel parent = Banner(window).Parent as DockPanel;
            Assert(parent != null && parent.Children[0] == Banner(window) && DockPanel.GetDock(Banner(window)) == Dock.Top, "The verification prompt was not above the transcript.");
            int dialogs = HostKeyTrustWindow.Dialogs;
            window.RequestPersistentAccess(); window.RequestPersistentAccess(); window.StartEmbeddedSession();
            Assert(original.Starts == 0 && HostKeyTrustWindow.Dialogs == dialogs, "Repeated persistent opens bypassed onboarding or opened a modal prompt.");
            HostKeyTrustWindow.Verify = () => false;
            Call(window, "VerifyHostKey");
            Assert(window.RequiresHostIdentityVerification && original.Starts == 0, "Canceling verification released the connection.");
            HostKeyTrustWindow.Verify = () => { trusted = true; return true; };
            Call(window, "VerifyHostKey"); Settled(window);
            Assert(original.Starts == 0 && Terminal(window) != original && Terminal(window).Starts == 1 && !window.RequiresHostIdentityVerification, "Verified enrollment did not reconnect through the trusted check.");
            Assert(Field(window, "hostKeyFailure") == null && Banner(window).Visibility == Visibility.Collapsed, "Successful enrollment retained stale identity failure state.");
        }
        finally { HostKeyTrustWindow.Verify = null; Close(window); }
    }
    private static void ConflictsAndErrors()
    {
        var conflict = Create("revoked", value => new HostKeyInspection { Conflict = true, Lines = new List<string> { "@revoked synthetic" }, Summary = "existing identity cannot be replaced" });
        try
        {
            conflict.StartEmbeddedSession(); Settled(conflict);
            Assert(Terminal(conflict).Starts == 0 && conflict.RequiresHostIdentityVerification && Status(conflict).Contains("revoked"), "A conflicting or revoked entry was allowed to connect.");
            HostKeyTrustWindow.Verify = () => true;
            Call(conflict, "VerifyHostKey"); Settled(conflict);
            Assert(Terminal(conflict).Starts == 0 && conflict.RequiresHostIdentityVerification, "A dialog result bypassed reinspection of an unresolved trust conflict.");
        }
        finally { HostKeyTrustWindow.Verify = null; Close(conflict); }
        var error = Create("inspection-error", value => { throw new IOException("fixture inspection denied"); });
        try
        {
            error.StartEmbeddedSession(); Settled(error);
            Assert(Terminal(error).Starts == 0 && error.RequiresHostIdentityVerification && Status(error).Contains("fixture inspection denied"), "An inspection error connected anyway or lost its actionable message.");
        }
        finally { Close(error); }
    }
    private static void ClosedAndReplacedChecks()
    {
        using (var release = new ManualResetEventSlim(false))
        using (var entered = new ManualResetEventSlim(false))
        {
            var closed = Create("closed", value => { entered.Set(); release.Wait(); return Known(); });
            closed.StartEmbeddedSession(); Assert(entered.Wait(1000), "The close-race inspection did not start.");
            SshTerminal old = Terminal(closed); Close(closed); string status = Status(closed);
            release.Set(); PumpForCallback();
            Assert(old.Starts == 0 && Status(closed) == status, "An inspection finishing after closure started SSH or overwrote the closed state.");
        }
        using (var release = new ManualResetEventSlim(false))
        using (var entered = new ManualResetEventSlim(false))
        {
            int calls = 0;
            var replaced = Create("replaced", value =>
            {
                if (Interlocked.Increment(ref calls) == 1) { entered.Set(); release.Wait(); return new HostKeyInspection { Conflict = true, Summary = "stale inspection" }; }
                return Known();
            });
            try
            {
                replaced.StartEmbeddedSession(); Assert(entered.Wait(1000), "The reconnect-race inspection did not start.");
                SshTerminal old = Terminal(replaced); Call(replaced, "ReconnectSession"); Settled(replaced);
                Assert(old.Starts == 0 && Terminal(replaced).Starts == 1, "Reconnect reused a terminal from an in-flight inspection.");
                release.Set(); PumpForCallback();
                Assert(!replaced.RequiresHostIdentityVerification && !Status(replaced).Contains("stale inspection"), "A superseded inspection changed the replacement terminal state.");
            }
            finally { release.Set(); Close(replaced); }
        }
        using (var release = new ManualResetEventSlim(false))
        using (var entered = new ManualResetEventSlim(false))
        {
            var edited = Create("edited", value => { entered.Set(); release.Wait(); return Known(); });
            try
            {
                edited.StartEmbeddedSession(); Assert(entered.Wait(1000), "The endpoint-edit inspection did not start.");
                var profile = Platform.CopyProfile((HostProfile)Field(edited, "profile")); profile.Address = "different.invalid";
                edited.ApplyHostOptions(profile); release.Set(); PumpForCallback();
                Assert(edited.IsClosed && Terminal(edited).Starts == 0, "A saved endpoint change allowed a pending inspection to start the old identity.");
            }
            finally { release.Set(); Close(edited); }
        }
    }
    private static void ChangedIdentityAndJumpRoute()
    {
        var changed = Create("runtime-change", value => Known());
        try
        {
            changed.StartEmbeddedSession(); Settled(changed);
            Terminal(changed).Emit("WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!\r\nHost key verification failed.\r\n");
            Call(changed, "DrainOutput");
            Assert(changed.RequiresHostIdentityVerification && Banner(changed).Visibility == Visibility.Visible && Status(changed).Contains("identity changed"), "Strict SSH changed-key failure was not shown prominently.");
        }
        finally { Close(changed); }
        int scans = 0;
        var jump = Create("jump-route", value => { scans++; throw new InvalidOperationException("Direct inspection must not be used for a jump route."); }, "jump.invalid");
        try
        {
            jump.StartEmbeddedSession();
            Assert(scans == 0 && Terminal(jump).Starts == 1 && Banner(jump).Visibility == Visibility.Collapsed, "ProxyJump was incorrectly blocked by the direct-only inspection workflow.");
        }
        finally { Close(jump); }
    }
    private static void StaleVerificationDialogs()
    {
        bool trusted = false;
        var replaced = Create("verification-replaced", value => trusted ? Known() : new HostKeyInspection());
        try
        {
            replaced.StartEmbeddedSession(); Settled(replaced);
            HostKeyTrustWindow.Verify = delegate
            {
                trusted = true;
                Call(replaced, "ReconnectSession");
                throw new IOException("stale verification error");
            };
            Call(replaced, "VerifyHostKey"); Settled(replaced);
            Assert(Terminal(replaced).Starts == 1 && !replaced.RequiresHostIdentityVerification && !Status(replaced).Contains("stale verification error"), "An obsolete verification dialog error overwrote a newer connection.");
        }
        finally { HostKeyTrustWindow.Verify = null; Close(replaced); }
        var closed = Create("verification-closed", value => new HostKeyInspection());
        closed.StartEmbeddedSession(); Settled(closed);
        string closedStatus = null;
        HostKeyTrustWindow.Verify = delegate
        {
            Close(closed); closedStatus = Status(closed);
            throw new IOException("closed verification error");
        };
        try
        {
            Call(closed, "VerifyHostKey");
            Assert(Status(closed) == closedStatus && Terminal(closed).Starts == 0, "A verification error changed a closed tab or started SSH.");
        }
        finally { HostKeyTrustWindow.Verify = null; }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$desktopSources = @(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Filter '*.cs' -File | Where-Object { $_.Name -notin 'SshTerminal.cs', 'HostKeyTrust.cs', 'Mcp.cs', 'AgentFiles.cs' } | ForEach-Object FullName)
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:HostIdentityPreflightFixture "/out:$binary" `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" `
    "/reference:$framework\System.Xaml.dll" "/reference:$framework\System.Web.Extensions.dll" "/reference:$framework\System.Security.dll" /reference:System.Data.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
    @desktopSources $source
if ($LASTEXITCODE -ne 0) { throw 'Host identity preflight fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Host identity preflight checks failed.' }
Write-Output "Isolated host identity preflight data: $testRoot"
