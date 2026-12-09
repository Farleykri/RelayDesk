[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'pager'
$fixtureSource = Join-Path $testRoot 'PagerFixture.cs'
$fixtureBinary = Join-Path $testRoot 'PagerFixture.exe'

try {
    @'
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal sealed class SshTerminal : IDisposable
    {
        internal readonly List<string> Sent = new List<string>();
        internal event Action<string> Output;
        internal event Action Exited;
        internal bool IsRunning { get; private set; }
        internal SshTerminal(HostProfile profile) { IsRunning = true; }
        internal static SshTerminal CreateLocalShell(string kind) { throw new InvalidOperationException("Local shells are not used by this fixture."); }
        internal static string LocalShellExecutable(string kind) { throw new InvalidOperationException("Local shells are not used by this fixture."); }
        internal void Start() { }
        internal void Send(string value) { Sent.Add(value); }
        internal void Emit(string value) { if (Output != null) Output(value); }
        public void Dispose() { IsRunning = false; if (Exited != null) Exited(); }
    }
}

internal static class PagerFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        try
        {
            TestPages();
            TestPromptRedraw();
            TestBlockedInput();
            TestReconnectReset();
            TestHostKeyFailureGuidance();
            Console.WriteLine("RelayDesk pager behavior and host-key failure guidance checks passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static object Field(object value, string name)
    {
        return value.GetType().GetField(name, Flags).GetValue(value);
    }

    private static object Call(object value, string name, params object[] args)
    {
        return value.GetType().GetMethod(name, Flags).Invoke(value, args);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static LiveSshWindow OpenShared()
    {
        var window = new LiveSshWindow(new HostProfile { Name = "5420 fixture", Address = "192.0.2.42", User = "fixture", Port = 22 });
        TrustForFixture(window);
        Feed(window, "5420.1 # ");
        Call(window, "ToggleSharing");
        Assert(Field(window, "sharing") != null, "The fixture could not share its authenticated terminal.");
        return window;
    }

    private static void TrustForFixture(LiveSshWindow window)
    {
        window.GetType().GetField("hostIdentityInspector", Flags).SetValue(window,
            new Func<HostProfile, HostKeyInspection>(profile => new HostKeyInspection { Lines = new List<string> { "synthetic trusted fixture" } }));
    }

    private static void FinishIdentityCheck(LiveSshWindow window)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while ((bool)Field(window, "hostIdentityChecking") && DateTime.UtcNow < deadline)
        {
            DrainDispatcher();
            System.Threading.Thread.Sleep(1);
        }
        Assert(!(bool)Field(window, "hostIdentityChecking") && !window.RequiresHostIdentityVerification, "The synthetic identity preflight did not finish successfully.");
    }

    private static SshTerminal Terminal(LiveSshWindow window)
    {
        return (SshTerminal)Field(window, "terminal");
    }

    private static void Feed(LiveSshWindow window, string output)
    {
        Terminal(window).Emit(output);
        Call(window, "DrainOutput");
    }

    private static void DrainDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; }));
        Dispatcher.PushFrame(frame);
    }

    private static string Status(LiveSshWindow window) { return ((TextBlock)Field(window, "status")).Text; }

    private static object Start(LiveSshWindow window, string command, object identity)
    {
        Type requestType = typeof(LiveSshWindow).GetNestedType("AgentRequest", BindingFlags.NonPublic);
        object request = Activator.CreateInstance(requestType, Flags, null, new object[] { command }, null);
        Call(window, "StartAgentCommand", identity, request);
        return request;
    }

    private static object Start(LiveSshWindow window, string command)
    {
        return Start(window, command, Field(window, "shareIdentity"));
    }

    private static string Output(object request)
    {
        object completion = Field(request, "Completed");
        object task = completion.GetType().GetProperty("Task").GetValue(completion, null);
        Assert((bool)task.GetType().GetProperty("IsCompleted").GetValue(task, null), "The page request did not complete.");
        object reply = task.GetType().GetProperty("Result").GetValue(task, null);
        Assert(Field(reply, "Error") == null, "The page request returned an error.");
        return (string)Field(reply, "Output");
    }

    private static void RejectContinuation(LiveSshWindow window, object identity, string reason)
    {
        int count = Terminal(window).Sent.Count;
        bool rejected = false;
        try { Start(window, null, identity); }
        catch (TargetInvocationException error)
        {
            if (!(error.InnerException is InvalidOperationException)) throw;
            rejected = true;
        }
        Assert(rejected && Terminal(window).Sent.Count == count, "Space was not rejected " + reason + ".");
    }

    private static void TestPages()
    {
        LiveSshWindow window = OpenShared();
        try
        {
            object first = Start(window, "show ports");
            Assert(Terminal(window).Sent[0] == "show ports\r", "The command was not sent with Enter.");
            Feed(window, "show ports\r\nfirst page\r\n--More--");
            string output = Output(first);
            Assert(output.Contains("first page") && output.Contains("continue_shared_ssh_output"), "The first page did not return continuation guidance.");

            object second = Start(window, null);
            Assert(Terminal(window).Sent[1] == " ", "Continuation did not send exactly one Space without Enter.");
            Feed(window, "\u001b[?25h\u001b[0m");
            object pending = Field(second, "Completed");
            object pendingTask = pending.GetType().GetProperty("Task").GetValue(pending, null);
            Assert(!(bool)pendingTask.GetType().GetProperty("IsCompleted").GetValue(pendingTask, null) && Object.ReferenceEquals(Field(window, "activeRequest"), second), "A decorative VT frame completed a continuation before the next page arrived.");
            Feed(window, "\r\u001b[2Ksecond page\r\n--More--");
            output = Output(second);
            Assert(output.Contains("second page") && !output.Contains("first page"), "Continuation did not capture only the next page.");

            object last = Start(window, null);
            Assert(Terminal(window).Sent[2] == " ", "The next continuation changed the pager keystroke.");
            Feed(window, "\r\u001b[2Klast page\r\n5420.2 # ");
            output = Output(last);
            Assert(output.Contains("last page") && !output.Contains("Output paused"), "The final page did not complete at the original prompt identity.");
            RejectContinuation(window, Field(window, "shareIdentity"), "at a command prompt");
        }
        finally { Call(window, "CloseTerminal"); }
    }

    private static void TestPromptRedraw()
    {
        LiveSshWindow window = OpenShared();
        try
        {
            object first = Start(window, "show ports");
            Feed(window, "show ports\r\nfirst page\r\nPress <SPACE> to continue");
            Output(first);
            object last = Start(window, null);
            Feed(window, "\r\u001b[2K5420.3 # ");
            Assert(!Output(last).Contains("Output paused"), "A prompt redrawn without a newline did not complete continuation.");
        }
        finally { Call(window, "CloseTerminal"); }
    }

    private static void TestBlockedInput()
    {
        foreach (string prompt in new[] { "5420.1 # ", "Proceed? [y/n]", "Password:" })
        {
            LiveSshWindow window = OpenShared();
            try
            {
                object identity = Field(window, "shareIdentity");
                Feed(window, "\r\n" + prompt);
                RejectContinuation(window, identity, "at " + prompt);
            }
            finally { Call(window, "CloseTerminal"); }
        }

        LiveSshWindow revoked = OpenShared();
        try
        {
            object identity = Field(revoked, "shareIdentity");
            Feed(revoked, "\r\n--More--");
            Call(revoked, "StopSharing", "Fixture stopped sharing.");
            RejectContinuation(revoked, identity, "after sharing stopped");
        }
        finally { Call(revoked, "CloseTerminal"); }
    }
    private static void TestReconnectReset()
    {
        LiveSshWindow window = OpenShared();
        try
        {
            SshTerminal old = Terminal(window);
            object previousIdentity = Field(window, "shareIdentity");
            Feed(window, "\u001b[?1049h\u001b[?1h\u001b[?2004h\u001b[");
            window.GetType().GetField("linesNeededForPrompt", Flags).SetValue(window, 12000L);
            window.GetType().GetField("inputPending", Flags).SetValue(window, true);
            Call(window, "ReconnectSession");
            FinishIdentityCheck(window);
            var screen = Field(window, "screen");
            Assert(!Object.ReferenceEquals(old, Terminal(window)) && Field(window, "sharing") == null && !(bool)Field(window, "inputPending"), "Reconnect retained the old terminal, sharing lease or pending input.");
            Assert(!(bool)screen.GetType().GetProperty("IsAlternateScreen", Flags).GetValue(screen, null) &&
                !(bool)screen.GetType().GetProperty("ApplicationCursorKeys", Flags).GetValue(screen, null) &&
                !(bool)screen.GetType().GetProperty("BracketedPaste", Flags).GetValue(screen, null), "Reconnect did not reset alternate-screen, cursor or bracketed-paste state.");
            Call(window, "QueueTerminalOutput", old, "stale callback must not appear");
            Call(window, "DrainOutput");
            Assert(!((string)Call(screen, "GetTranscript")).Contains("stale callback must not appear"), "Old connection output contaminated the new terminal.");
            Feed(window, "5420.1 # ");
            Call(window, "ToggleSharing");
            Assert(Field(window, "sharing") != null && !Object.ReferenceEquals(previousIdentity, Field(window, "shareIdentity")), "Reconnect prompt without LF could not be shared explicitly with a new identity.");
        }
        finally { Call(window, "CloseTerminal"); }
    }

    private static void TestHostKeyFailureGuidance()
    {
        var unknown = new LiveSshWindow(new HostProfile { Name = "unknown identity fixture", Address = "192.0.2.42", User = "fixture", Port = 22 });
        TrustForFixture(unknown);
        try
        {
            Feed(unknown, "No ED25519 host key is ");
            Terminal(unknown).Emit("known for 192.0.2.42 and you have requested strict checking.\r\nHost key verification failed.\r\n");
            Terminal(unknown).Dispose();
            DrainDispatcher();
            string guidance = (string)Field(unknown, "hostKeyFailure");
            Assert(guidance != null && guidance.Contains("not trusted yet") && guidance.Contains("Verify host key"),
                "A chunked unknown-host message did not produce actionable first-key verification guidance.");
            Assert(Status(unknown).Contains("Verify host key") && !Status(unknown).Equals("The SSH session ended.", StringComparison.Ordinal),
                "The SSH exit callback replaced actionable unknown-key guidance with a generic ended message.");
            Assert(Field(unknown, "sharing") == null, "An unverified SSH identity became shared.");
            Call(unknown, "ReconnectSession");
            FinishIdentityCheck(unknown);
            Assert(String.IsNullOrEmpty((string)Field(unknown, "hostKeyFailure")), "Reconnect retained the previous host-key failure classification.");
            Feed(unknown, "fixture@nas:~$ ");
            Assert(!Status(unknown).Contains("not trusted yet") && !Status(unknown).Contains("identity changed"),
                "The new connection inherited the old host-key failure guidance.");
        }
        finally { Call(unknown, "CloseTerminal"); }

        var changed = new LiveSshWindow(new HostProfile { Name = "changed identity fixture", Address = "192.0.2.43", User = "fixture", Port = 22 });
        try
        {
            Feed(changed, "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\r\n@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\r\n");
            Terminal(changed).Emit("Offending ED25519 key in known_hosts:8\r\nHost key verification failed.\r\n");
            Terminal(changed).Dispose();
            DrainDispatcher();
            string guidance = (string)Field(changed, "hostKeyFailure");
            Assert(guidance != null && guidance.Contains("identity changed") && guidance.Contains("will not replace") && !guidance.Contains("not trusted yet"),
                "A changed host identity was incorrectly described as a first-time host key.");
            Assert(Status(changed).Contains("identity changed"), "The changed-identity warning was lost when SSH exited.");
        }
        finally { Call(changed, "CloseTerminal"); }

        var generic = new LiveSshWindow(new HostProfile { Name = "generic verification fixture", Address = "192.0.2.44", User = "fixture", Port = 22 });
        try
        {
            Terminal(generic).Emit("Host key verification failed.\r\n");
            Terminal(generic).Dispose();
            DrainDispatcher();
            string guidance = (string)Field(generic, "hostKeyFailure");
            Assert(guidance != null && guidance.IndexOf("verification failed", StringComparison.OrdinalIgnoreCase) >= 0 &&
                guidance.Contains("Verify host key") && !guidance.Contains("not trusted yet") && !guidance.Contains("identity changed"),
                "A generic verification failure invented an unknown or changed host-key classification.");
            Assert(Status(generic).Contains("Verify host key"), "A generic host-key failure lost its inspection guidance on exit.");
        }
        finally { Call(generic, "CloseTerminal"); }
    }
}
'@ | Set-Content -LiteralPath $fixtureSource -Encoding UTF8

    $desktopSources = @(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Filter '*.cs' -File | Where-Object { $_.Name -notin 'SshTerminal.cs', 'Mcp.cs', 'AgentFiles.cs' } | ForEach-Object FullName)
    & (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:PagerFixture "/out:$fixtureBinary" `
        "/reference:$(Join-Path $wpf 'WindowsBase.dll')" `
        "/reference:$(Join-Path $wpf 'PresentationCore.dll')" `
        "/reference:$(Join-Path $wpf 'PresentationFramework.dll')" `
        "/reference:$(Join-Path $framework 'System.Xaml.dll')" `
        "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')" `
        "/reference:$(Join-Path $framework 'System.Security.dll')" `
        /reference:System.Data.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
        @desktopSources $fixtureSource
    if ($LASTEXITCODE -ne 0) { throw 'Pager fixture compilation failed.' }
    & $fixtureBinary $testRoot
    if ($LASTEXITCODE -ne 0) { throw 'Pager behavior checks failed.' }
}
finally {
    Write-Output "Isolated pager test data: $testRoot"
}
