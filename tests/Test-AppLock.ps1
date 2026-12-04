[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'app-lock'
$project = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$fixturePath = Join-Path $testRoot 'AppLockFixture.cs'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using RelayDesk;

namespace RelayDesk
{
    public static class Platform
    {
        public static string DataDirectoryOverride;
        public static string DataDirectory { get { return DataDirectoryOverride; } }
    }
}

internal static class AppLockFixture
{
    private const string Password = "synthetic-master-phrase-42";
    private static int assertions;
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (InvalidOperationException) { rejected = true; } catch (ArgumentException) { rejected = true; }
        Assert(rejected, message);
    }
    private static string PathFor(string root, string name)
    {
        AppLock.DisposeDesktop();
        AppLock.RemoteStateProvider = null;
        Platform.DataDirectoryOverride = Path.Combine(root, name);
        return Path.Combine(Platform.DataDirectory, "app-lock.json");
    }
    public static int Main(string[] args)
    {
        string path = PathFor(args[0], "main");
        Assert(!AppLock.IsEnabled && !AppLock.IsLocked && !Directory.Exists(Platform.DataDirectory), "Fresh settings were not optional and read-only.");
        string disabled = AppLock.CaptureAccess();
        AppLock.InitializeDesktop();
        AppLock.InitializeDesktop();
        Assert(AppLock.GetLocalStatus().Count == 3 && !(bool)AppLock.GetLocalStatus()["enabled"], "Broker status included private configuration or fresh lock was enabled.");
        Reject(() => AppLock.Configure("", "short", false, 5, false), "Short master password accepted.");
        Reject(() => AppLock.Configure("", Password, false, 241, false), "Invalid idle timeout accepted.");
        Assert(!File.Exists(path), "Rejected settings wrote configuration.");
        int changes = 0;
        EventHandler changed = delegate { changes++; };
        AppLock.Changed += changed;
        AppLock.Configure("", Password, false, 5, false);
        Assert(AppLock.IsEnabled && !AppLock.IsLocked, "Local setup did not enable and unlock.");
        Assert(changes == 1 && AppLock.GetSettings().IdleMinutes == 5 && !AppLock.GetSettings().HelloEnabled, "Saved settings or notification were incorrect.");
        string text = File.ReadAllText(path);
        Assert(!text.Contains(Password) && !text.Contains("Verifier") && text.Contains("protected"), "Master password or verifier metadata was exposed in saved JSON.");
        Assert(File.GetAccessControl(path).AreAccessRulesProtected, "Lock configuration inherited broad permissions.");
        Reject(() => AppLock.EnsureAccess(disabled), "Pre-enable request survived enabling app lock.");
        string access = AppLock.CaptureAccess();
        AppLock.EnsureAccess(access);
        AppLock.Lock();
        Assert(AppLock.IsLocked && (bool)AppLock.GetLocalStatus()["locked"], "Lock state did not reach backend status.");
        Reject(() => AppLock.EnsureAccess(access), "An old access epoch survived lock.");
        Reject(() => AppLock.CaptureAccess(), "Locked access was accepted.");
        string stale = AppLock.BeginUnlock();
        AppLock.Lock();
        string error;
        Assert(!AppLock.TryUnlockWithPassword(Password, stale, out error) && AppLock.IsLocked, "Delayed authentication survived another lock.");
        string challenge = AppLock.BeginUnlock();
        int beforeFailure = changes;
        Assert(!AppLock.TryUnlockWithPassword("synthetic-wrong-phrase", challenge, out error), "Wrong master password accepted.");
        Assert(changes == beforeFailure && AppLock.IsLocked, "Failed password changed access or emitted unlock notification.");
        Assert(!AppLock.TryUnlockWithPassword(Password, challenge, out error), "Password retry throttle was bypassed.");
        AppLock.DisposeDesktop();
        AppLock.InitializeDesktop();
        Assert(AppLock.IsLocked && !AppLock.TryUnlockWithPassword(Password, AppLock.BeginUnlock(), out error), "Restart bypassed lock or retry delay.");
        Thread.Sleep(1100);
        Assert(AppLock.TryUnlockWithPassword(Password, AppLock.BeginUnlock(), out error) && !AppLock.IsLocked, "Correct password could not unlock after delay.");
        string replacement = AppLock.CaptureAccess();
        Assert(replacement != access, "Re-unlock reused old access epoch.");
        Reject(() => AppLock.EnsureAccess(access), "Old request survived re-unlock.");
        Reject(() => AppLock.Configure("synthetic-wrong-phrase", "", false, 15, true), "Settings changed without current master password.");
        Assert(AppLock.GetSettings().IdleMinutes == 5 && !AppLock.GetSettings().DisconnectOnLock, "Rejected settings change changed preferences.");
        Thread.Sleep(1100);
        AppLock.Configure(Password, "", false, 15, true);
        Assert(AppLock.GetSettings().IdleMinutes == 15 && AppLock.GetSettings().DisconnectOnLock, "Authenticated settings did not persist.");
        AppLock.DisposeDesktop();
        AppLock.InitializeDesktop();
        Assert(AppLock.IsLocked, "Configured app did not start locked.");
        Reject(() => AppLock.Configure(Password, "", false, 5, false), "Locked settings could be changed.");
        Reject(() => AppLock.Disable(Password), "Locked application could disable its lock.");
        Assert(AppLock.TryUnlockWithPassword(Password, AppLock.BeginUnlock(), out error), "Retaining existing master password broke unlock.");
        Dictionary<string, object> state = AppLock.GetLocalStatus();
        AppLock.DisposeDesktop();
        Assert(AppLock.IsLocked, "Separate helper with no desktop provider failed open.");
        AppLock.RemoteStateProvider = () => state;
        Assert(AppLock.CaptureAccess() == (string)state["epoch"], "Valid desktop proof was not accepted by helper.");
        Assert(!AppLock.TryUnlockWithPassword(Password, (string)state["epoch"], out error), "Helper process could perform local unlock.");
        string remoteAccess = AppLock.CaptureAccess();
        state["epoch"] = Guid.NewGuid().ToString("N");
        Reject(() => AppLock.EnsureAccess(remoteAccess), "Helper accepted stale desktop proof.");
        state["locked"] = true;
        Reject(() => AppLock.CaptureAccess(), "Helper accepted locked desktop proof.");
        state["locked"] = false; state["epoch"] = "invalid";
        Reject(() => AppLock.CaptureAccess(), "Helper accepted malformed desktop proof.");
        AppLock.RemoteStateProvider = () => { throw new IOException("synthetic provider offline"); };
        Reject(() => AppLock.CaptureAccess(), "Unavailable provider failed open.");
        AppLock.RemoteStateProvider = null;
        AppLock.InitializeDesktop();
        Assert(AppLock.TryUnlockWithPassword(Password, AppLock.BeginUnlock(), out error), "Owner could not unlock after helper-mode fixture.");
        string beforeDisable = AppLock.CaptureAccess();
        AppLock.Disable(Password);
        Assert(!AppLock.IsEnabled && !AppLock.IsLocked, "Authenticated disable did not restore optional mode.");
        Reject(() => AppLock.EnsureAccess(beforeDisable), "Disabled app accepted old enabled request.");
        AppLock.DisposeDesktop();
        AppLock.InitializeDesktop();
        Assert(!AppLock.IsEnabled && !AppLock.IsLocked, "Disabled settings did not persist.");
        Assert(!File.ReadAllText(path).Contains(Password), "Disable wrote a plaintext master password.");

        string invalidPath = PathFor(args[0], "malformed");
        Directory.CreateDirectory(Platform.DataDirectory);
        File.WriteAllText(invalidPath, "{\"schema\":1,\"protected\":\"invalid\"}");
        AppLock.InitializeDesktop();
        Assert(AppLock.IsEnabled && AppLock.IsLocked && AppLock.GetSettings().Error != null, "Malformed config failed open.");
        Assert(!AppLock.TryUnlockWithPassword(Password, "invalid", out error), "Corrupt configuration unlocked.");
        Reject(() => AppLock.Configure("", Password, false, 5, false), "Corrupt config was overwritten by setup.");
        Reject(() => AppLock.CaptureAccess(), "Corrupt config allowed backend access.");

        string largePath = PathFor(args[0], "oversized");
        Directory.CreateDirectory(Platform.DataDirectory);
        File.WriteAllText(largePath, new string('x', 20000));
        AppLock.InitializeDesktop();
        Assert(AppLock.IsEnabled && AppLock.IsLocked, "Oversized config failed open.");

        string missingPath = PathFor(args[0], "changed");
        AppLock.InitializeDesktop();
        AppLock.Configure("", Password, false, 0, false);
        File.Move(missingPath, missingPath + ".fixture-backup");
        Assert(AppLock.IsLocked && AppLock.IsEnabled && AppLock.GetSettings().Error != null, "Removing active config bypassed runtime lock.");
        Reject(() => AppLock.CaptureAccess(), "Missing active config allowed backend access.");
        Dictionary<string, object> deletedState = AppLock.GetLocalStatus();
        AppLock.DisposeDesktop();
        AppLock.RemoteStateProvider = () => deletedState;
        Reject(() => AppLock.CaptureAccess(), "Missing config bypassed a live locked desktop in the separate helper.");
        deletedState["locked"] = false; deletedState["epoch"] = Guid.NewGuid().ToString("N");
        Assert(AppLock.CaptureAccess() == (string)deletedState["epoch"], "Helper ignored a valid live owner proof when local config was missing.");
        AppLock.RemoteStateProvider = () => { throw new IOException("synthetic desktop absent"); };
        Assert(!AppLock.IsEnabled && AppLock.CaptureAccess() == disabled, "Disabled config could not use legacy tools with no desktop.");
        AppLock.RemoteStateProvider = () => new Dictionary<string, object> { { "enabled", false }, { "locked", false }, { "epoch", disabled } };
        Assert(AppLock.CaptureAccess() == disabled, "Live disabled desktop was not accepted for optional mode.");
        AppLock.RemoteStateProvider = () => new Dictionary<string, object>();
        Reject(() => AppLock.CaptureAccess(), "Malformed live proof silently fell back to disabled mode.");

        string unreadablePath = PathFor(args[0], "unreadable");
        AppLock.InitializeDesktop();
        AppLock.Configure("", Password, false, 5, false);
        using (var blocking = new FileStream(unreadablePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(AppLock.IsLocked && AppLock.GetSettings().Error != null, "Unreadable config failed open.");
        Assert(AppLock.IsLocked, "Restoring readability silently restored runtime access.");
        AppLock.Changed -= changed;
        AppLock.DisposeDesktop();
        Assert(!WindowsHello.VerifyAsync(IntPtr.Zero).Result, "Hello accepted a missing local window.");
        Console.WriteLine("PASS: " + assertions + " isolated app-lock assertions; no real data, SSH, or authentication prompts.");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $fixturePath -Encoding UTF8
$arguments = @('/nologo','/langversion:5','/platform:x64','/warnaserror+','/target:exe',
    "/out:$(Join-Path $testRoot 'AppLockFixture.exe')",
    "/reference:$(Join-Path $framework 'System.Security.dll')",
    "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')",
    (Join-Path $project 'src\AppLock.cs'),(Join-Path $project 'src\WindowsHello.cs'),$fixturePath)
& (Join-Path $framework 'csc.exe') @arguments
if ($LASTEXITCODE -ne 0) { throw 'App-lock fixture compilation failed.' }
& (Join-Path $testRoot 'AppLockFixture.exe') $testRoot
if ($LASTEXITCODE -ne 0) { throw 'App-lock fixture failed.' }

$deferredPath = Join-Path $testRoot 'DeferredHelloFixture.cs'
@'
using System;
using System.IO;
using System.Threading.Tasks;
using RelayDesk;

namespace RelayDesk
{
    public static class Platform
    {
        public static string DataDirectoryOverride;
        public static string DataDirectory { get { return DataDirectoryOverride; } }
    }
    internal static class WindowsHello
    {
        internal static int Calls;
        internal static TaskCompletionSource<bool> Pending;
        internal static Task<bool> VerifyAsync(IntPtr window) { Calls++; return Pending.Task; }
    }
}

internal static class DeferredHelloFixture
{
    private static int assertions;
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
    private static Task<bool> Start()
    {
        WindowsHello.Pending = new TaskCompletionSource<bool>();
        return AppLock.TryUnlockWithHelloAsync(new IntPtr(1), AppLock.BeginUnlock());
    }
    private static void Configure(string directory, bool hello)
    {
        AppLock.DisposeDesktop();
        Platform.DataDirectoryOverride = directory;
        AppLock.InitializeDesktop();
        AppLock.Configure("", "synthetic-fallback-phrase-81", hello, 5, false);
        AppLock.Lock();
    }
    public static int Main(string[] args)
    {
        Configure(Path.Combine(args[0], "deferred-hello"), true);
        Task<bool> delayed = Start();
        Assert(!delayed.IsCompleted, "Deferred verification did not await local result.");
        AppLock.Lock();
        WindowsHello.Pending.SetResult(true);
        Assert(!delayed.Result && AppLock.IsLocked, "Delayed Hello success bypassed a later lock.");
        Task<bool> canceled = Start();
        WindowsHello.Pending.SetResult(false);
        Assert(!canceled.Result && AppLock.IsLocked, "Canceled Hello unlocked the app.");
        Task<bool> valid = Start();
        WindowsHello.Pending.SetResult(true);
        Assert(valid.Result && !AppLock.IsLocked, "Current local Hello success could not unlock.");
        AppLock.Lock();
        Task<bool> changed = Start();
        string path = Path.Combine(Platform.DataDirectory, "app-lock.json");
        File.Move(path, path + ".fixture-backup");
        WindowsHello.Pending.SetResult(true);
        Assert(!changed.Result && AppLock.IsLocked, "Delayed Hello ignored a changed lock configuration.");
        Configure(Path.Combine(args[0], "restarted-hello"), true);
        Task<bool> restarted = Start();
        AppLock.DisposeDesktop();
        AppLock.InitializeDesktop();
        WindowsHello.Pending.SetResult(true);
        Assert(!restarted.Result && AppLock.IsLocked, "Delayed Hello survived a desktop owner restart.");
        Configure(Path.Combine(args[0], "disabled-hello"), false);
        int calls = WindowsHello.Calls;
        Task<bool> disabled = Start();
        Assert(disabled.IsCompleted && !disabled.Result && WindowsHello.Calls == calls && AppLock.IsLocked, "Unconfigured Hello invoked verification or unlocked.");
        AppLock.DisposeDesktop();
        Console.WriteLine("PASS: " + assertions + " deferred-authentication assertions with a refusing/held test adapter; no Windows Hello prompt.");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $deferredPath -Encoding UTF8
$deferredArguments = @('/nologo','/langversion:5','/platform:x64','/warnaserror+','/target:exe',
    "/out:$(Join-Path $testRoot 'DeferredHelloFixture.exe')",
    "/reference:$(Join-Path $framework 'System.Security.dll')",
    "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')",
    (Join-Path $project 'src\AppLock.cs'),$deferredPath)
& (Join-Path $framework 'csc.exe') @deferredArguments
if ($LASTEXITCODE -ne 0) { throw 'Deferred authentication fixture compilation failed.' }
& (Join-Path $testRoot 'DeferredHelloFixture.exe') $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Deferred authentication fixture failed.' }
