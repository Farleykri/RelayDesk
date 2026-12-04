[CmdletBinding()]
param([string]$Executable)
$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk-mcp.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'app-lock-mcp'
$store = Join-Path $testRoot 'isolated-store'
$fixtureSource = Join-Path $testRoot 'AppLockMcpFixture.cs'
$fixtureBinary = Join-Path $testRoot 'AppLockMcpFixture.exe'
$children = New-Object 'Collections.Generic.List[Diagnostics.Process]'
$script:requestId = 0
$script:assertions = 0

function Assert-Test($Condition, [string]$Message) { $script:assertions++; if (!$Condition) { throw $Message } }
function Start-TestProcess([string]$File, [string]$Arguments) {
    $start = New-Object Diagnostics.ProcessStartInfo $File, $Arguments
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = New-Object Text.UTF8Encoding $false
    $start.StandardErrorEncoding = New-Object Text.UTF8Encoding $false
    $originalEncoding = [Console]::InputEncoding
    try {
        [Console]::InputEncoding = New-Object Text.UTF8Encoding $false
        $child = [Diagnostics.Process]::Start($start)
    }
    finally { [Console]::InputEncoding = $originalEncoding }
    $child.StandardInput.AutoFlush = $true
    $children.Add($child)
    return $child
}
function Read-TestLine([Diagnostics.Process]$Child) {
    $reply = $Child.StandardOutput.ReadLineAsync()
    if (!$reply.Wait(15000)) { throw 'An isolated app-lock fixture request timed out.' }
    if ($null -eq $reply.Result) { throw ('The isolated app-lock fixture exited: ' + $Child.StandardError.ReadToEnd()) }
    return $reply.Result
}
function Invoke-Fixture([string]$Action) {
    $fixture.StandardInput.WriteLine($Action)
    Assert-Test ((Read-TestLine $fixture) -ceq $Action) ('Fixture failed: ' + $Action)
}
function Write-Rpc([string]$Method, [hashtable]$Parameters = @{}) {
    $script:requestId++
    $client.StandardInput.WriteLine((@{jsonrpc='2.0'; id=$script:requestId; method=$Method; params=$Parameters} | ConvertTo-Json -Depth 8 -Compress))
}
function Read-Rpc {
    $reply = (Read-TestLine $client) | ConvertFrom-Json
    Assert-Test ($reply.id -eq $script:requestId) 'MCP response ID changed.'
    return $reply
}
function Invoke-Rpc([string]$Method, [hashtable]$Parameters = @{}) { Write-Rpc $Method $Parameters; return Read-Rpc }
function Invoke-Tool([string]$Name, [hashtable]$Arguments = @{}) { return (Invoke-Rpc 'tools/call' @{name=$Name;arguments=$Arguments}).result }
function Assert-Locked($Result, [string]$Description) {
    Assert-Test ($Result.isError -and $Result.content[0].text -match 'lock|unlock') ($Description + ' was not blocked by app lock: ' + $Result.content[0].text)
    Assert-Test ($Result.content[0].text -notmatch 'Private sample host|lock-fixture|simulated command output') ($Description + ' disclosed host or command data while locked.')
}

try {
    @'
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using RelayDesk;

internal static class AppLockMcpFixture
{
    private const string Password = "synthetic-master-password";
    private static IDisposable share;
    private static readonly ManualResetEvent Entered = new ManualResetEvent(false);
    private static readonly ManualResetEvent Released = new ManualResetEvent(false);
    private static readonly List<NamedPipeClientStream> HeldPipes = new List<NamedPipeClientStream>();
    private static string Execute(string command)
    {
        if (command == "delayed") { Entered.Set(); if (!Released.WaitOne(12000)) throw new InvalidOperationException("Fixture release timed out."); }
        return "simulated command output";
    }
    private static Dictionary<string, object> Record()
    {
        return new Dictionary<string, object> { {"id", "lock-fixture"}, {"name", "Private sample host"},
            {"state", share == null ? "unavailable" : "ready"}, {"sessionId", LiveSshBridge.GetSharedSessionId(share)} };
    }
    private static void Unlock()
    {
        string error;
        if (!AppLock.TryUnlockWithPassword(Password, AppLock.BeginUnlock(), out error)) throw new InvalidOperationException(error);
    }
    public static void Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        AppLock.InitializeDesktop();
        Platform.SaveProfiles(new List<HostProfile> { new HostProfile { Id="lock-fixture", Name="Private sample host", Address="192.0.2.80", User="demo", AgentEnabled=true } });
        AppLock.Configure("", Password, false, 0, false);
        AppLock.Lock();
        AppLock.Changed += delegate { if (AppLock.IsLocked && share != null) { share.Dispose(); share = null; } };
        using (var hosts = LiveSshBridge.ServeHosts(
            () => new Dictionary<string, object> { {"hosts", new object[] { Record() }} }, id => Record()))
        {
            Console.WriteLine("ready");
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                if (line == "unlock") Unlock();
                else if (line == "lock") AppLock.Lock();
                else if (line == "share") share = LiveSshBridge.Share("Private sample host", "demo@192.0.2.80:22", Execute, () => "simulated page output");
                else if (line == "await-entered") { if (!Entered.WaitOne(5000)) throw new InvalidOperationException("Command was not dispatched."); }
                else if (line == "release") Released.Set();
                else if (line == "remove-config") File.Move(Path.Combine(Platform.DataDirectory, "app-lock.json"), Path.Combine(Platform.DataDirectory, "saved-app-lock.json"));
                else if (line == "restore-config") File.Move(Path.Combine(Platform.DataDirectory, "saved-app-lock.json"), Path.Combine(Platform.DataDirectory, "app-lock.json"));
                else if (line == "block-pipes")
                {
                    string name = (string)typeof(LiveSshBridge).GetMethod("PipeName", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
                    for (int index = 0; index < 8; index++)
                    {
                        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                        pipe.Connect(1000); HeldPipes.Add(pipe);
                    }
                }
                else if (line == "unblock-pipes") { foreach (var pipe in HeldPipes) pipe.Dispose(); HeldPipes.Clear(); }
                else if (line == "raw-blocked")
                {
                    bool denied = false;
                    try { LiveSshBridge.Request("list", null, null); } catch (InvalidOperationException) { denied = true; }
                    if (!denied) throw new InvalidOperationException("Raw pipe exposed locked sessions.");
                    var state = LiveSshBridge.RequestAppLockStatus();
                    if (state.Count != 3 || !(bool)state["locked"]) throw new InvalidOperationException("Lock status exposed unexpected data.");
                }
                else if (line == "transport-blocked")
                {
                    var terminal = (SshTerminal)FormatterServices.GetUninitializedObject(typeof(SshTerminal));
                    int denied = 0;
                    try { terminal.Start(); } catch (InvalidOperationException) { denied++; }
                    try { terminal.Send("test"); } catch (InvalidOperationException) { denied++; }
                    if (denied != 2) throw new InvalidOperationException("A locked SSH transport accepted an operation.");
                }
                else if (line == "exit") { Console.WriteLine(line); break; }
                else throw new InvalidOperationException("Unknown fixture action.");
                Console.WriteLine(line);
            }
        }
        if (share != null) share.Dispose();
        AppLock.DisposeDesktop();
    }
}
'@ | Set-Content -LiteralPath $fixtureSource -Encoding UTF8
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $sources = @('Platform.cs','LiveSshBridge.cs','SessionProtocol.cs','AppLock.cs','WindowsHello.cs','SshTerminal.cs') | ForEach-Object { Join-Path $project ('src\' + $_) }
    & (Join-Path $framework 'csc.exe') /nologo /langversion:5 /platform:x64 /warnaserror+ /target:exe "/out:$fixtureBinary" "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')" "/reference:$(Join-Path $framework 'System.Security.dll')" @sources $fixtureSource
    if ($LASTEXITCODE -ne 0) { throw 'App-lock MCP fixture compilation failed.' }
    $fixture = Start-TestProcess $fixtureBinary ('"' + $store + '"')
    Assert-Test ((Read-TestLine $fixture) -ceq 'ready') 'App-lock fixture did not start.'
    $client = Start-TestProcess $Executable ('--data-dir "' + $store + '"')
    Assert-Test ($null -ne (Invoke-Rpc 'initialize' @{protocolVersion='2025-11-25'; capabilities=@{}; clientInfo=@{name='isolated app-lock test';version='1'}}).result) 'Locked MCP initialization failed.'
    $tools = (Invoke-Rpc 'tools/list').result.tools
    Assert-Test ($tools.Count -ge 17) 'Locked MCP tool discovery failed.'
    foreach ($tool in $tools) { Assert-Locked (Invoke-Tool $tool.name) $tool.name }
    Invoke-Fixture 'raw-blocked'
    Invoke-Fixture 'transport-blocked'
    Invoke-Fixture 'unlock'
    $profiles = Invoke-Tool 'list_hosts'
    Assert-Test (!$profiles.isError -and ($profiles.content[0].text | ConvertFrom-Json).hosts[0].id -ceq 'lock-fixture') 'Local unlock did not enable legacy host discovery.'
    Invoke-Fixture 'share'
    $sessions = ((Invoke-Tool 'list_shared_ssh_sessions').content[0].text | ConvertFrom-Json).sessions
    Assert-Test ($sessions.Count -eq 1) 'Local unlock did not enable shared-session discovery.'
    $sessionId = $sessions[0].sessionId
    Assert-Test (!(Invoke-Tool 'run_shared_ssh_command' @{sessionId=$sessionId;command='show version'}).isError) 'Unlocked fixture command failed.'
    Write-Rpc 'tools/call' @{name='run_shared_ssh_command';arguments=@{sessionId=$sessionId;command='delayed'}}
    Invoke-Fixture 'await-entered'
    Invoke-Fixture 'lock'
    Invoke-Fixture 'unlock'
    Invoke-Fixture 'release'
    $stale = (Read-Rpc).result
    Assert-Test ($stale.isError -and $stale.content[0].text -notmatch 'simulated command output') 'An in-flight result escaped after lock/unlock rotated the epoch.'
    Assert-Test ((Invoke-Tool 'run_shared_ssh_command' @{sessionId=$sessionId;command='show version'}).isError) 'A revoked pre-lock shared-session ID remained usable.'
    Invoke-Fixture 'lock'
    foreach ($name in @('list_hosts','check_ssh_port','linux_health','read_text_file','list_mcp_hosts','list_shared_ssh_sessions')) { Assert-Locked (Invoke-Tool $name @{hostId='lock-fixture'}) $name }
    Invoke-Fixture 'remove-config'
    Assert-Locked (Invoke-Tool 'list_hosts') 'missing-config live desktop discovery'
    Assert-Locked (Invoke-Tool 'linux_health' @{hostId='lock-fixture'}) 'missing-config live desktop SSH'
    Invoke-Fixture 'block-pipes'
    Assert-Locked (Invoke-Tool 'list_hosts') 'missing-config busy live desktop discovery'
    Invoke-Fixture 'unblock-pipes'
    Invoke-Fixture 'restore-config'
    Invoke-Fixture 'exit'
    Assert-Test ($fixture.WaitForExit(5000) -and $fixture.ExitCode -eq 0) 'The fixture desktop did not exit cleanly.'
    Assert-Locked (Invoke-Tool 'list_hosts') 'desktop-absent host discovery'
    $client = Start-TestProcess $Executable ('--data-dir "' + (Join-Path $testRoot 'fresh-disabled-store') + '"')
    $null = Invoke-Rpc 'initialize' @{protocolVersion='2025-11-25'; capabilities=@{}; clientInfo=@{name='isolated disabled lock test';version='1'}}
    $disabled = Invoke-Tool 'list_hosts'
    Assert-Test (!$disabled.isError -and @(($disabled.content[0].text | ConvertFrom-Json).hosts).Count -eq 0) 'A fresh disabled workspace required a desktop broker.'
    Write-Output ('PASS: ' + $script:assertions + ' isolated app-lock MCP assertions; no live SSH, credentials, client changes or Hello prompts.')
}
finally {
    foreach ($child in $children) {
        try { if (!$child.HasExited) { $child.Kill(); $null = $child.WaitForExit(3000) } } catch [InvalidOperationException] { }
        $child.Dispose()
    }
    Remove-RelayDeskTestDirectory $testRoot
}
