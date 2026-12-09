param([switch]$Approval)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testDirectory = New-RelayDeskTestDirectory 'agent-files'
$source = Join-Path $testDirectory 'AgentFilesSmoke.cs'
$binary = Join-Path $testDirectory 'AgentFilesSmoke.exe'

@'
using RelayDesk;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

internal static class AgentFilesSmoke
{
    private const string Path = "/var/tmp/approved.txt";
    private static readonly byte[] Token = { 24, 42 };
    private const string Hardlink = "hardlink@openssh.com";
    private const string Rename = "posix-rename@openssh.com";

    public static int Main(string[] args)
    {
        var profile = new HostProfile { Name = "Loopback approval test fixture", Address = "127.0.0.1", Port = 1, User = "fixture" };
        if (args.Length != 0)
        {
            Platform.DataDirectoryOverride = args[0];
            profile.AgentEnabled = true;
            profile.AgentFilesEnabled = true;
            Platform.SaveProfiles(new List<HostProfile> { profile });
            Reject("denied", () => AgentFiles.Write(profile, Path, new string('a', 65527) + "TAIL-END!"));
            Console.WriteLine("Approval was denied before any connection.");
            return 0;
        }

        Reject("disabled", () => AgentFiles.Read(profile, Path));
        profile.AgentEnabled = true;
        Reject("disabled", () => AgentFiles.Read(profile, Path));
        profile.AgentFilesEnabled = true;
        Reject("absolute", () => AgentFiles.Read(profile, "/var/tmp/../approved.txt"));
        Reject("absolute", () => AgentFiles.Read(profile, Path + "\nnext"));
        Reject("64 KiB", () => AgentFiles.Write(profile, Path, new string('\u00e9', 32769)));
        profile.PuttySession = "Fixture";
        Reject("direct OpenSSH", () => AgentFiles.Read(profile, Path));
        JumpRoute();
        ReadSmall();
        ReadOversize();
        ReadSymbolicLink();
        WriteNew();
        PreserveChanged();
        Console.WriteLine("PASS: scoped file gate, bounded reads, symlink rejection, no-clobber create, and changed-destination abort.");
        return 0;
    }

    private static void JumpRoute()
    {
        var approved = new HostProfile { Address = "files.example.invalid", User = "fixture", JumpHost = "jump@bastion.example.invalid:2222", AgentEnabled = true, AgentFilesEnabled = true };
        List<string> arguments = AgentFiles.SftpArguments(approved);
        int jump = arguments.IndexOf("-J");
        Check(jump >= 0 && jump + 1 < arguments.Count && arguments[jump + 1] == approved.JumpHost, "Agent file access dropped the approved jump route.");
        Check(arguments.Contains("-oStrictHostKeyChecking=yes") && arguments.Contains("-oBatchMode=yes") && arguments.Contains("-oForwardAgent=no"), "Jump route weakened the SFTP security options.");
        Check(arguments.Skip(arguments.IndexOf("--")).SequenceEqual(new[] { "--", approved.Address, "sftp" }), "The SFTP target or subsystem changed.");
        var same = typeof(AgentFiles).GetMethod("SameAuthorizedProfile", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var changed = Platform.CopyProfile(approved);
        Check((bool)same.Invoke(null, new object[] { changed, approved }), "An unchanged approved route was rejected.");
        changed.JumpHost = "other@different.example.invalid:2222";
        Check(!(bool)same.Invoke(null, new object[] { changed, approved }), "A changed jump route retained a prior file approval.");
        changed = Platform.CopyProfile(approved); changed.AutoConfigSnapshots = true; changed.ConfigSnapshotCommand = "show configuration";
        Check(!(bool)same.Invoke(null, new object[] { changed, approved }), "Enabling automatic snapshots retained a prior file approval.");
        string previousData = Platform.DataDirectoryOverride;
        string policyData = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(AgentFilesSmoke).Assembly.Location), "recording-policy");
        try
        {
            Platform.DataDirectoryOverride = policyData;
            var policy = typeof(AgentFiles).GetMethod("ValidateRecordingPolicy", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            policy.Invoke(null, new object[] { approved, true });
            LocalHistory.SaveSettings(new HistorySettings { RequireWorkingLogging = true });
            bool denied = false;
            try { policy.Invoke(null, new object[] { approved, true }); }
            catch (System.Reflection.TargetInvocationException error) { denied = error.InnerException is AgentFileException; }
            Check(denied, "Required logging did not block a direct file write after approval.");
            LocalHistory.SaveSettings(new HistorySettings());
            denied = false;
            try { policy.Invoke(null, new object[] { changed, true }); }
            catch (System.Reflection.TargetInvocationException error) { denied = error.InnerException is AgentFileException; }
            Check(denied, "Automatic snapshots did not block a direct file write after approval.");
        }
        finally { Platform.DataDirectoryOverride = previousData; }
        approved.JumpHost = "jump@bastion.example.invalid;whoami";
        try { AgentFiles.SftpArguments(approved); }
        catch (ArgumentException) { return; }
        throw new Exception("An unsafe jump route was accepted by agent file access.");
    }

    private static void ReadSmall()
    {
        using (var wire = new MemoryStream())
        using (var requests = new MemoryStream())
        {
            Frame(wire, 2, null, body => UInt(body, 3));
            Parent(wire, 1);
            Attrs(wire, 2, 3);
            Parent(wire, 3);
            Handle(wire, 4);
            Attrs(wire, 5, 3);
            Frame(wire, 103, 6, body => Bytes(body, Encoding.UTF8.GetBytes("hi!")));
            Status(wire, 7, 1);
            Status(wire, 8, 0);
            wire.Position = 0;
            Check(Encoding.UTF8.GetString(new SftpClient(wire, requests).ReadFile(Path)) == "hi!", "Incorrect read result.");
            Check(RequestTypes(requests).SequenceEqual(new byte[] { 1, 16, 7, 16, 3, 8, 5, 5, 4 }), "Unexpected read requests.");
        }
    }

    private static void ReadOversize()
    {
        using (var wire = new MemoryStream())
        using (var requests = new MemoryStream())
        {
            Frame(wire, 2, null, body => UInt(body, 3));
            Parent(wire, 1);
            Attrs(wire, 2, 1);
            Parent(wire, 3);
            Handle(wire, 4);
            Attrs(wire, 5, 1);
            for (uint id = 6; id <= 9; id++)
                Frame(wire, 103, id, body => Bytes(body, new byte[16384]));
            Frame(wire, 103, 10, body => Bytes(body, new byte[1]));
            Status(wire, 11, 0);
            wire.Position = 0;
            Reject("64 KiB", () => new SftpClient(wire, requests).ReadFile(Path));
            Check(RequestTypes(requests).Last() == 4, "Read handle was left open.");
        }
    }

    private static void ReadSymbolicLink()
    {
        using (var wire = new MemoryStream())
        using (var requests = new MemoryStream())
        {
            Frame(wire, 2, null, body => UInt(body, 3));
            Parent(wire, 1);
            Attrs(wire, 2, 5, mode: 0xA1FF);
            wire.Position = 0;
            Reject("Symbolic links", () => new SftpClient(wire, requests).ReadFile(Path));
            Check(RequestTypes(requests).SequenceEqual(new byte[] { 1, 16, 7 }), "Client attempted to open a symlink.");
        }
    }

    private static void WriteNew()
    {
        using (var wire = new MemoryStream())
        using (var requests = new MemoryStream())
        {
            Frame(wire, 2, null, body => { UInt(body, 3); Text(body, Hardlink); Text(body, "1"); });
            Parent(wire, 1);
            Status(wire, 2, 2);
            Handle(wire, 3);
            Status(wire, 4, 0);
            Attrs(wire, 5, 3);
            Status(wire, 6, 0);
            Parent(wire, 7);
            Status(wire, 8, 0);
            Status(wire, 9, 0);
            wire.Position = 0;
            new SftpClient(wire, requests).WriteFile(Path, Encoding.UTF8.GetBytes("new"));
            Check(RequestTypes(requests).SequenceEqual(new byte[] { 1, 16, 7, 3, 6, 8, 4, 16, 200, 13 }), "Unexpected create requests.");
            string raw = Encoding.UTF8.GetString(requests.ToArray());
            string temporary = System.Text.RegularExpressions.Regex.Match(raw, @"/var/tmp/\.relaydesk-[0-9a-f]{32}\.tmp").Value;
            Check(raw.Contains(Hardlink) && temporary.Length > 0 && raw.EndsWith(temporary), "Create did not use a no-clobber hard link followed by staging-only cleanup.");
        }
    }

    private static void PreserveChanged()
    {
        using (var wire = new MemoryStream())
        using (var requests = new MemoryStream())
        {
            Frame(wire, 2, null, body => { UInt(body, 3); Text(body, Rename); Text(body, "1"); });
            Parent(wire, 1);
            Attrs(wire, 2, 7);
            Handle(wire, 3);
            Status(wire, 4, 0);
            Handle(wire, 5);
            Attrs(wire, 6, 0);
            Status(wire, 7, 0);
            Attrs(wire, 8, 0);
            Status(wire, 9, 0);
            Parent(wire, 10);
            Attrs(wire, 11, 7, modified: 2);
            Status(wire, 12, 0);
            wire.Position = 0;
            Reject("changed", () => new SftpClient(wire, requests).WriteFile(Path, new byte[0]));
            Check(RequestTypes(requests).SequenceEqual(new byte[] { 1, 16, 7, 3, 4, 3, 8, 10, 8, 4, 16, 7, 13 }),
                "Failed changed-destination guard or staging cleanup.");
        }
    }

    private static IEnumerable<byte> RequestTypes(MemoryStream stream)
    {
        byte[] bytes = stream.ToArray();
        int offset = 0;
        while (offset < bytes.Length)
        {
            int length = (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
            yield return bytes[offset + 4];
            offset += 4 + length;
        }
    }

    private static void Parent(Stream wire, uint id)
    {
        Frame(wire, 104, id, body => { UInt(body, 1); Text(body, "/var/tmp"); Text(body, ""); UInt(body, 0); });
    }

    private static void Handle(Stream wire, uint id) { Frame(wire, 102, id, body => Bytes(body, Token)); }
    private static void Status(Stream wire, uint id, uint code) { Frame(wire, 101, id, body => UInt(body, code)); }

    private static void Attrs(Stream wire, uint id, uint size, uint mode = 0x81A4, uint modified = 1)
    {
        Frame(wire, 105, id, body =>
        {
            foreach (uint number in new uint[] { 15, 0, size, 1000, 1000, mode, modified, modified })
                UInt(body, number);
        });
    }

    private static void Frame(Stream wire, byte type, uint? id, Action<Stream> fill)
    {
        using (var body = new MemoryStream())
        {
            body.WriteByte(type);
            if (id.HasValue) UInt(body, id.Value);
            fill(body);
            UInt(wire, (uint)body.Length);
            body.WriteTo(wire);
        }
    }

    private static void UInt(Stream stream, uint number)
    {
        foreach (int shift in new[] { 24, 16, 8, 0 }) stream.WriteByte((byte)(number >> shift));
    }

    private static void Text(Stream stream, string value) { Bytes(stream, Encoding.UTF8.GetBytes(value)); }

    private static void Bytes(Stream stream, byte[] bytes)
    {
        UInt(stream, (uint)bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void Check(bool condition, string error)
    {
        if (!condition) throw new Exception(error);
    }

    private static void Reject(string expected, Action operation)
    {
        try { operation(); }
        catch (AgentFileException error)
        {
            Check(error.Message.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0, "Unexpected error: " + error.Message);
            return;
        }
        throw new Exception("The operation should have been rejected: " + expected);
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /reference:System.Security.dll /target:exe /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$binary" `
    (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalHistory.cs') (Join-Path $project 'src\AgentFiles.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Agent file smoke test compilation failed.' }
& $binary
if ($LASTEXITCODE -ne 0) { throw 'Agent file protocol smoke test failed.' }
if (!$Approval) { return }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class RelayDeskSmokeWindow
{
    [StructLayout(LayoutKind.Sequential)]
    public struct GuiInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        private int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);

    [DllImport("user32.dll")]
    public static extern bool GetGUIThreadInfo(uint threadId, ref GuiInfo info);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
'@
$start = [Diagnostics.ProcessStartInfo]::new($binary, ('"' + $testDirectory + '"'))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$child = [Diagnostics.Process]::Start($start)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 125
        $child.Refresh()
        if ($child.HasExited) { throw 'The approval fixture exited before showing the dialog.' }
    } until ($child.MainWindowHandle -ne [IntPtr]::Zero -or [DateTime]::UtcNow -ge $deadline)
    if ($child.MainWindowHandle -eq [IntPtr]::Zero) { throw 'The approval dialog was not visible.' }
    $root = [Windows.Automation.AutomationElement]::FromHandle($child.MainWindowHandle)
    $detailsText = $null
    $previewText = $null
    $deny = $null
    foreach ($entry in $root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
        $name = $entry.Current.Name
        switch ($name) {
            'Host and file path' {
                $detailsText = $entry.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            }
            'Exact write text with control characters escaped' {
                $previewText = $entry.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            }
            'Deny' { $deny = $entry }
            default {
                # In restricted sessions the native fallback provider exposes the edit content as Name.
                if ($name.StartsWith('Host  Loopback approval test fixture')) { $detailsText = $name }
                if ($name.StartsWith('aaaaaaaa')) { $previewText = $name }
            }
        }
    }
    if (!$detailsText -or !$previewText -or !$deny) { throw 'The dialog is missing approval controls.' }
    if (!$detailsText.Contains('/var/tmp/approved.txt') -or !$detailsText.Contains('65536 UTF-8 bytes') -or !$detailsText.Contains('SHA-256')) {
        throw 'The dialog omitted the file path, byte count, or content digest.'
    }
    if ($previewText.Length -ne 65536 -or !$previewText.EndsWith('TAIL-END!')) { throw 'The dialog truncated the preview.' }
    $threadId = [RelayDeskSmokeWindow]::GetWindowThreadProcessId($child.MainWindowHandle, [IntPtr]::Zero)
    $info = [RelayDeskSmokeWindow+GuiInfo]::new()
    $info.Size = [Runtime.InteropServices.Marshal]::SizeOf([type][RelayDeskSmokeWindow+GuiInfo])
    $denyWindow = [IntPtr]$deny.Current.NativeWindowHandle
    if (![RelayDeskSmokeWindow]::GetGUIThreadInfo($threadId, [ref]$info) -or $info.Focus -ne $denyWindow) {
        throw 'Deny is not the initially focused action.'
    }
    $pattern = $null
    if ($deny.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { $pattern.Invoke() }
    elseif (![RelayDeskSmokeWindow]::PostMessage($denyWindow, 0xF5, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'Could not click Deny.' }
    if (!$child.WaitForExit(10000) -or $child.ExitCode -ne 0) { throw 'Denial failed to terminate the request.' }
    $child.StandardOutput.ReadToEnd().Trim()
    Write-Output 'PASS: explicit approval displayed the entire 64 KiB payload and defaulted to Deny.'
}
finally {
    if (!$child.HasExited) { $child.Kill() }
    $child.Dispose()
}
