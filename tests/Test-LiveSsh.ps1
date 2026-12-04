[CmdletBinding()]
param([string]$Executable)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk-mcp.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'live-ssh'
$fixtureSource = Join-Path $testRoot 'LiveSshFixture.cs'
$fixtureBinary = Join-Path $testRoot 'LiveSshFixture.exe'
$profileDirectory = Join-Path $testRoot 'shared profile'
$isolatedDirectory = Join-Path $testRoot 'isolated profile'
$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$script:requestId = 0

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Start-FixtureProcess([string]$File, [string]$Arguments) {
    $startInfo = [Diagnostics.ProcessStartInfo]::new($File, $Arguments)
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $startInfo.CreateNoWindow = $true
    $originalEncoding = [Console]::InputEncoding
    try {
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        $child = [Diagnostics.Process]::Start($startInfo)
    }
    finally { [Console]::InputEncoding = $originalEncoding }
    $children.Add($child)
    $child.StandardInput.AutoFlush = $true
    return $child
}

function Read-Line([Diagnostics.Process]$Child, [string]$Description) {
    $reply = $Child.StandardOutput.ReadLineAsync()
    if (-not $reply.Wait(12000)) { throw "$Description timed out." }
    if ($null -eq $reply.Result) { throw "$Description exited before responding." }
    return $reply.Result
}

function Invoke-Rpc([Diagnostics.Process]$Client, [string]$Method, [hashtable]$Parameters = @{}) {
    $script:requestId++
    $request = @{ jsonrpc = '2.0'; id = $script:requestId; method = $Method; params = $Parameters }
    $Client.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 8 -Compress))
    $response = (Read-Line $Client $Method) | ConvertFrom-Json
    Assert-True ($response.id -eq $script:requestId) "Unexpected response ID for $Method (expected $script:requestId, received '$($response.id)', error '$($response.error.code)')."
    return $response
}

function Initialize-Mcp([string]$ProfilePath, [switch]$WithUtf8Bom) {
    $client = Start-FixtureProcess $Executable ('--data-dir "' + $ProfilePath + '"')
    if ($WithUtf8Bom) { $client.StandardInput.Write([char]0xfeff) }
    $response = Invoke-Rpc $client 'initialize' @{
        protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = @{ name = 'RelayDesk live SSH test'; version = '1' }
    }
    Assert-True ($null -ne $response.result) 'MCP initialization failed.'
    $client.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    return $client
}

function Invoke-McpTool([Diagnostics.Process]$Client, [string]$Name, [hashtable]$ToolArgs = @{}) {
    return (Invoke-Rpc $Client 'tools/call' @{ name = $Name; arguments = $ToolArgs }).result
}

function Get-SharedSessions([Diagnostics.Process]$Client) {
    $result = Invoke-McpTool $Client 'list_shared_ssh_sessions'
    Assert-True ($result -and -not $result.isError) "Session listing failed: $($result.content[0].text)"
    return ($result.content[0].text | ConvertFrom-Json).sessions
}

function Invoke-Fixture([Diagnostics.Process]$Fixture, [string]$Action) {
    $Fixture.StandardInput.WriteLine($Action)
    $response = Read-Line $Fixture "Fixture $Action"
    Assert-True ($response -ceq $Action) "Fixture could not $Action. Response: $response"
}

try {
    $null = [IO.Directory]::CreateDirectory($profileDirectory)
    $null = [IO.Directory]::CreateDirectory($isolatedDirectory)

    @'
using System;
using System.Threading;
using System.Collections.Generic;
using RelayDesk;

internal static class LiveSshFixture
{
    private static readonly ManualResetEvent Blocked = new ManualResetEvent(false);
    private static readonly ManualResetEvent Released = new ManualResetEvent(false);
    private static readonly ManualResetEvent HostBlocked = new ManualResetEvent(false);
    private static readonly ManualResetEvent HostReleased = new ManualResetEvent(false);
    private static readonly object HostLock = new object();
    private static volatile bool HostAllowed = true;
    private static IDisposable ApprovedShare;

    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        IDisposable share = null;
        IDisposable secondShare = null;
        IDisposable hostProvider = null;
        try
        {
            string action;
            while ((action = Console.ReadLine()) != null)
            {
                if (action == "share" && share == null)
                    share = LiveSshBridge.Share("5420 fixture", "192.0.2.42:22", SimulateApprovedCommand, SimulateContinuation,
                        (operation, fields) => new Dictionary<string, object> { { "host", "first" }, { "operation", operation }, { "fields", fields } });
                else if (action == "share-second" && secondShare == null)
                    secondShare = LiveSshBridge.Share("secondary fixture", "192.0.2.43:22",
                        command => "secondary received: " + command, () => "secondary continued output",
                        (operation, fields) => new Dictionary<string, object> { { "host", "second" }, { "operation", operation }, { "fields", fields } });
                else if (action == "stop" && share != null)
                {
                    share.Dispose();
                    share = null;
                }
                else if (action == "stop-second" && secondShare != null)
                {
                    secondShare.Dispose();
                    secondShare = null;
                }
                else if (action == "wait-blocked")
                {
                    if (!Blocked.WaitOne(5000)) return 3;
                }
                else if (action == "release")
                    Released.Set();
                else if (action == "serve-hosts" && hostProvider == null)
                    hostProvider = LiveSshBridge.ServeHosts(ListApprovedHosts, OpenApprovedHost);
                else if (action == "stop-hosts" && hostProvider != null)
                {
                    hostProvider.Dispose();
                    hostProvider = null;
                }
                else if (action == "stop-approved")
                {
                    lock (HostLock)
                    {
                        if (ApprovedShare != null) ApprovedShare.Dispose();
                        ApprovedShare = null;
                    }
                }
                else if (action == "revoke-host")
                {
                    lock (HostLock)
                    {
                        HostAllowed = false;
                        if (ApprovedShare != null) ApprovedShare.Dispose();
                        ApprovedShare = null;
                    }
                }
                else if (action == "allow-host") HostAllowed = true;
                else if (action == "wait-host-blocked")
                {
                    if (!HostBlocked.WaitOne(5000)) return 4;
                }
                else if (action == "release-host") HostReleased.Set();
                else
                    return 2;

                Console.WriteLine(action);
            }
            return 0;
        }
        finally
        {
            if (share != null) share.Dispose();
            if (secondShare != null) secondShare.Dispose();
            if (ApprovedShare != null) ApprovedShare.Dispose();
            if (hostProvider != null) hostProvider.Dispose();
        }
    }

    private static string SimulateApprovedCommand(string command)
    {
        if (command == "fixture deny")
            throw new InvalidOperationException("The fixture declined the command.");
        if (command == "fixture block")
        {
            Blocked.Set();
            if (!Released.WaitOne(20000)) throw new InvalidOperationException("The fixture command was not released.");
        }
        return "fixture received: " + command;
    }

    private static string SimulateContinuation()
    {
        return "fixture continued output";
    }

    private static Dictionary<string, object> HostDescriptor(string id, string state)
    {
        return new Dictionary<string, object>
        {
            { "id", id }, { "name", "Approved fixture" }, { "state", state },
            { "sessionId", LiveSshBridge.GetSharedSessionId(ApprovedShare) },
            { "CredentialId", "private-credential-ref" }, { "IdentityFile", "private-key-path" }, { "password", "private-secret" }
        };
    }

    private static Dictionary<string, object> ListApprovedHosts()
    {
        lock (HostLock)
        {
            return new Dictionary<string, object>
            {
                { "hosts", HostAllowed ? new object[] { HostDescriptor("approved-host", ApprovedShare == null ? "unavailable" : "ready") } : new object[0] },
                { "private", "private-secret" }
            };
        }
    }

    private static Dictionary<string, object> OpenApprovedHost(string hostId)
    {
        if (hostId == "blocking-host")
        {
            HostBlocked.Set();
            if (!HostReleased.WaitOne(20000)) throw new InvalidOperationException("The fixture host request was not released.");
            return HostDescriptor(hostId, "login_required");
        }
        lock (HostLock)
        {
            if (!HostAllowed || hostId != "approved-host") throw new InvalidOperationException("The requested host is not approved.");
            if (ApprovedShare == null)
                ApprovedShare = LiveSshBridge.Share("approved fixture", "192.0.2.44:22", command => "approved received: " + command, () => "approved continued");
            return HostDescriptor(hostId, "ready");
        }
    }
}
'@ | Set-Content -LiteralPath $fixtureSource -Encoding UTF8

    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $compiler /nologo /reference:System.Security.dll /target:exe /platform:x64 /langversion:5 /warnaserror+ /r:System.Web.Extensions.dll "/out:$fixtureBinary" `
        (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LiveSshBridge.cs') (Join-Path $project 'src\SessionProtocol.cs') $fixtureSource
    if ($LASTEXITCODE -ne 0) { throw 'Live SSH fixture compilation failed.' }

    $fixture = Start-FixtureProcess $fixtureBinary ('"' + $profileDirectory + '"')
    $client = Initialize-Mcp $profileDirectory -WithUtf8Bom
    $client.StandardInput.WriteLine(([string][char]0xfeff) + '{"jsonrpc":"2.0","id":9000,"method":"ping"}')
    $invalidFrame = (Read-Line $client 'noninitial BOM rejection') | ConvertFrom-Json
    Assert-True ($null -eq $invalidFrame.id -and $invalidFrame.error.code -eq -32700) 'A BOM inside the JSON-RPC stream was accepted.'
    Assert-True ($null -ne (Invoke-Rpc $client 'ping').result) 'A normal frame after the rejected BOM did not parse.'
    $isolated = Initialize-Mcp $isolatedDirectory
    Assert-True (@(Get-SharedSessions $client).Count -eq 0) 'A session was visible before sharing.'
    Assert-True ((Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = ('a' * 32); command = 'show version' }).isError) 'A command ran without an active share.'
    Assert-True ((Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = ('a' * 32) }).isError) 'Output continued without an active share.'
    Assert-True ((Invoke-McpTool $client 'list_mcp_hosts').isError) 'Approved hosts were available before a desktop provider existed.'

    Invoke-Fixture $fixture 'share'
    $session = @(Get-SharedSessions $client)
    Assert-True ($session.Count -eq 1 -and $session[0].sessionId) 'The active share was not returned.'
    $session = $session[0]
    Assert-True ($session.hostName -ceq '5420 fixture' -and $session.target -ceq '192.0.2.42:22') 'The active share labels did not match the fixture.'
    Assert-True (@(Get-SharedSessions $isolated).Count -eq 0) 'Another profile directory could discover the share.'
    $wrongId = [Guid]::NewGuid().ToString('N')
    Assert-True ((Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $wrongId; command = 'show version' }).isError) 'The bridge accepted an incorrect session ID.'
    Assert-True ((Invoke-McpTool $isolated 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = 'show version' }).isError) 'Another profile directory ran a command.'
    Assert-True ((Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = $wrongId }).isError) 'Continuation accepted an incorrect session ID.'
    Assert-True ((Invoke-McpTool $isolated 'continue_shared_ssh_output' @{ sessionId = $session.sessionId }).isError) 'Another profile directory continued output.'
    Assert-True ((Invoke-McpTool $client 'list_shared_ssh_sessions' @{ target = '192.0.2.42' }).isError) 'The list tool accepted a caller-supplied target.'
    Assert-True ((Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = 'show version'; target = '192.0.2.99' }).isError) 'The run tool accepted a caller-supplied target.'
    foreach ($invalidArguments in @(
        @{},
        @{ sessionId = '' },
        @{ sessionId = "invalid`n" },
        @{ sessionId = $session.sessionId; command = ' ' },
        @{ sessionId = $session.sessionId; target = '192.0.2.99' },
        @{ sessionId = $session.sessionId; key = 'Enter' }
    )) {
        Assert-True ((Invoke-McpTool $client 'continue_shared_ssh_output' $invalidArguments).isError) 'Continuation accepted invalid arguments.'
    }

    foreach ($invalid in @('', ' ', "show version`nshow switch", "show version`r", "show`tversion", ('show ' + [char]27), ('x' * 513))) {
        $result = Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = $invalid }
        Assert-True $result.isError 'The command path accepted an invalid command.'
    }

    $denied = Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = 'fixture deny' }
    Assert-True $denied.isError 'An approval denial was reported as success.'
    $command = 'show version'
    $result = Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = $command }
    Assert-True (-not $result.isError) "Approved command had a tool error: $($result.content[0].text)"
    Assert-True (($result.content[0].text | ConvertFrom-Json).output -ceq "fixture received: $command") 'The IPC round trip did not return the command output.'
    $continued = Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = $session.sessionId }
    Assert-True (-not $continued.isError) "Continuation had a tool error: $($continued.content[0].text)"
    Assert-True (($continued.content[0].text | ConvertFrom-Json).output -ceq 'fixture continued output') 'The continuation IPC round trip did not call the continuation handler.'

    Invoke-Fixture $fixture 'share-second'
    $sessions = @(Get-SharedSessions $client)
    $secondSession = @($sessions | Where-Object hostName -CEQ 'secondary fixture')
    Assert-True ($sessions.Count -eq 2 -and $secondSession.Count -eq 1) 'Both shared hosts were not listed.'
    $secondSession = $secondSession[0]
    Assert-True ($secondSession.sessionId -ne $session.sessionId -and $secondSession.target -ceq '192.0.2.43:22') 'The second share did not have its own ID and target.'
    $state = Invoke-McpTool $client 'get_shared_ssh_state' @{ sessionId = $secondSession.sessionId }
    Assert-True (-not $state.isError -and ($state.content[0].text | ConvertFrom-Json).host -ceq 'second') 'Interactive state was not routed to the chosen host.'
    foreach ($invalid in @(
        @{ sessionId = $secondSession.sessionId; key = 'NotAKey' },
        @{ sessionId = $secondSession.sessionId; key = 'Enter'; target = 'other' }
    )) { Assert-True ((Invoke-McpTool $client 'send_shared_ssh_key' $invalid).isError) 'The key tool accepted invalid or caller-directed arguments.' }
    Assert-True ((Invoke-McpTool $client 'start_shared_ssh_command' @{ sessionId = $secondSession.sessionId; command = "show`nconfigure" }).isError) 'Async command accepted multiple lines.'
    Assert-True ((Invoke-McpTool $client 'read_shared_ssh_output' @{ sessionId = $secondSession.sessionId; cursor = -1 }).isError) 'Output accepted a negative cursor.'
    Assert-True ((Invoke-McpTool $client 'read_shared_ssh_output' @{ sessionId = $secondSession.sessionId; maxCharacters = 65537 }).isError) 'Output accepted an excessive length.'
    Assert-True ((Invoke-McpTool $client 'send_shared_ssh_text' @{ sessionId = $secondSession.sessionId; text = 'test'; submit = 'true' }).isError) 'Interactive text coerced a string submit flag.'
    $key = Invoke-McpTool $client 'send_shared_ssh_key' @{ sessionId = $secondSession.sessionId; key = 'Tab' }
    Assert-True (-not $key.isError -and ($key.content[0].text | ConvertFrom-Json).fields.key -ceq 'Tab') 'The named key was not transported intact.'
    Assert-True (@($sessions | Where-Object sessionId -CEQ $session.sessionId).Count -eq 1) 'Adding another share changed the first session ID.'
    $secondResult = Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $secondSession.sessionId; command = $command }
    Assert-True (-not $secondResult.isError -and ($secondResult.content[0].text | ConvertFrom-Json).output -ceq "secondary received: $command") 'A command for the second host was not routed to its own terminal.'
    $secondResult = Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = $secondSession.sessionId }
    Assert-True (-not $secondResult.isError -and ($secondResult.content[0].text | ConvertFrom-Json).output -ceq 'secondary continued output') 'Pager continuation for the second host was not routed to its own terminal.'
    Assert-True ((Invoke-McpTool $isolated 'run_shared_ssh_command' @{ sessionId = $secondSession.sessionId; command = $command }).isError) 'Another profile directory ran a command on the second share.'

    $parallel = Initialize-Mcp $profileDirectory
    $script:requestId++
    $blockedId = $script:requestId
    $client.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $blockedId; method = 'tools/call'; params = @{
        name = 'run_shared_ssh_command'; arguments = @{ sessionId = $session.sessionId; command = 'fixture block' }
    } } | ConvertTo-Json -Depth 8 -Compress))
    Invoke-Fixture $fixture 'wait-blocked'
    Assert-True (@(Get-SharedSessions $parallel).Count -eq 2) 'A busy host blocked discovery of shared sessions.'
    $state = Invoke-McpTool $parallel 'get_shared_ssh_state' @{ sessionId = $session.sessionId }
    Assert-True (-not $state.isError -and ($state.content[0].text | ConvertFrom-Json).host -ceq 'first') 'A long command blocked inspection of its own session.'
    $secondResult = Invoke-McpTool $parallel 'run_shared_ssh_command' @{ sessionId = $secondSession.sessionId; command = $command }
    Assert-True (-not $secondResult.isError -and ($secondResult.content[0].text | ConvertFrom-Json).output -ceq "secondary received: $command") 'A busy host blocked commands on another shared terminal.'
    Assert-True ((Invoke-McpTool $parallel 'continue_shared_ssh_output' @{ sessionId = $session.sessionId }).isError) 'A busy session accepted simultaneous terminal input.'
    Invoke-Fixture $fixture 'stop'
    $remaining = @(Get-SharedSessions $parallel)
    Assert-True ($remaining.Count -eq 1 -and $remaining[0].sessionId -ceq $secondSession.sessionId) 'Stopping one busy share removed or changed another shared host.'
    Invoke-Fixture $fixture 'release'
    $blockedReply = (Read-Line $client 'blocked command response') | ConvertFrom-Json
    Assert-True ($blockedReply.id -eq $blockedId) 'The blocked command returned an unexpected response ID.'
    Assert-True ((Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = $command }).isError) 'A command ran after sharing was stopped.'
    Assert-True ((Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = $session.sessionId }).isError) 'Output continued after sharing was stopped.'
    $secondResult = Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = $secondSession.sessionId }
    Assert-True (-not $secondResult.isError -and ($secondResult.content[0].text | ConvertFrom-Json).output -ceq 'secondary continued output') 'Stopping the first share prevented continuation on the second host.'
    Invoke-Fixture $fixture 'share'
    $sessions = @(Get-SharedSessions $client)
    $nextSession = @($sessions | Where-Object hostName -CEQ '5420 fixture')
    Assert-True ($sessions.Count -eq 2 -and $nextSession.Count -eq 1 -and $nextSession[0].sessionId -ne $session.sessionId) 'A new share reused a revoked session ID.'
    Assert-True (@($sessions | Where-Object sessionId -CEQ $secondSession.sessionId).Count -eq 1) 'Re-sharing one host changed another host session ID.'
    Assert-True ((Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $session.sessionId; command = $command }).isError) 'A revoked session ID could address the replacement share.'
    Assert-True ((Invoke-McpTool $client 'continue_shared_ssh_output' @{ sessionId = $session.sessionId }).isError) 'A revoked session ID could continue output on the replacement share.'
    Invoke-Fixture $fixture 'stop'
    Invoke-Fixture $fixture 'stop-second'
    Assert-True (@(Get-SharedSessions $client).Count -eq 0) 'The last stopped share remained discoverable.'
    Invoke-Fixture $fixture 'share'
    Assert-True (@(Get-SharedSessions $client).Count -eq 1) 'Sharing could not restart after all hosts stopped sharing.'
    Invoke-Fixture $fixture 'stop'

    Invoke-Fixture $fixture 'serve-hosts'
    $hostListing = Invoke-McpTool $client 'list_mcp_hosts'
    Assert-True (-not $hostListing.isError) 'A desktop provider with no shared sessions was unavailable.'
    Assert-True ($hostListing.content[0].text -notmatch 'private|CredentialId|IdentityFile|password|192\.0\.2') 'Approved-host listing leaked private fields.'
    $approvedHosts = ($hostListing.content[0].text | ConvertFrom-Json).hosts
    Assert-True (@($approvedHosts).Count -eq 1 -and $approvedHosts[0].id -ceq 'approved-host') 'Approved-host discovery returned the wrong scope.'
    Assert-True (@(Get-SharedSessions $client).Count -eq 0) 'Listing approved hosts opened a terminal.'
    Assert-True ((Invoke-McpTool $isolated 'list_mcp_hosts').isError) 'Another profile directory could list approved hosts.'
    Assert-True ((Invoke-McpTool $isolated 'open_mcp_host' @{ hostId = 'approved-host' }).isError) 'Another profile directory could open an approved host.'
    foreach ($hostId in 'unknown-host','APPROVED-HOST') {
        Assert-True ((Invoke-McpTool $client 'open_mcp_host' @{ hostId = $hostId }).isError) 'Host open accepted an unapproved or nonexact ID.'
    }
    $opened = Invoke-McpTool $client 'open_mcp_host' @{ hostId = 'approved-host' }
    Assert-True (-not $opened.isError -and $opened.content[0].text -notmatch 'private|CredentialId|IdentityFile|password|192\.0\.2') 'Host open failed or leaked private fields.'
    $openedHost = $opened.content[0].text | ConvertFrom-Json
    Assert-True ($openedHost.id -ceq 'approved-host' -and $openedHost.state -ceq 'ready' -and $openedHost.sessionId) 'Host open did not return a usable host descriptor.'
    $reopened = (Invoke-McpTool $client 'open_mcp_host' @{ hostId = 'approved-host' }).content[0].text | ConvertFrom-Json
    Assert-True ($reopened.sessionId -ceq $openedHost.sessionId -and @(Get-SharedSessions $client).Count -eq 1) 'Repeated open created a duplicate session.'
    Invoke-Fixture $fixture 'stop-approved'
    Assert-True (-not (Invoke-McpTool $client 'list_mcp_hosts').isError -and @(Get-SharedSessions $client).Count -eq 0) 'Stopping the last terminal stopped the desktop host provider.'
    $openedHost = (Invoke-McpTool $client 'open_mcp_host' @{ hostId = 'approved-host' }).content[0].text | ConvertFrom-Json
    Invoke-Fixture $fixture 'revoke-host'
    Assert-True (@(((Invoke-McpTool $client 'list_mcp_hosts').content[0].text | ConvertFrom-Json).hosts).Count -eq 0) 'A revoked approved host remained visible.'
    Assert-True ((Invoke-McpTool $client 'open_mcp_host' @{ hostId = 'approved-host' }).isError) 'A revoked host was reopened.'
    Assert-True ((Invoke-McpTool $client 'run_shared_ssh_command' @{ sessionId = $openedHost.sessionId; command = 'show version' }).isError) 'A revoked host session remained usable.'
    Invoke-Fixture $fixture 'allow-host'
    $openedHost = (Invoke-McpTool $client 'open_mcp_host' @{ hostId = 'approved-host' }).content[0].text | ConvertFrom-Json
    $script:requestId++
    $blockedHostId = $script:requestId
    $client.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $blockedHostId; method = 'tools/call'; params = @{
        name = 'open_mcp_host'; arguments = @{ hostId = 'blocking-host' }
    } } | ConvertTo-Json -Depth 8 -Compress))
    Invoke-Fixture $fixture 'wait-host-blocked'
    Assert-True (-not (Invoke-McpTool $parallel 'list_mcp_hosts').isError) 'A long host-open callback blocked listing.'
    $existing = Invoke-McpTool $parallel 'run_shared_ssh_command' @{ sessionId = $openedHost.sessionId; command = 'show version' }
    Assert-True (-not $existing.isError) 'A long host-open callback blocked another session.'
    Invoke-Fixture $fixture 'stop-hosts'
    Assert-True ((Invoke-McpTool $parallel 'list_mcp_hosts').isError) 'Disposed host provider remained available while terminal sharing kept the hub alive.'
    Assert-True (-not (Invoke-McpTool $parallel 'run_shared_ssh_command' @{ sessionId = $openedHost.sessionId; command = 'show version' }).isError) 'Stopping the host provider revoked an independently shared terminal.'
    Invoke-Fixture $fixture 'release-host'
    $blockedHostReply = (Read-Line $client 'revoked host-open callback') | ConvertFrom-Json
    Assert-True ($blockedHostReply.id -eq $blockedHostId -and $blockedHostReply.result.isError) 'An in-flight revoked provider callback returned host access.'
    Invoke-Fixture $fixture 'stop-approved'
    Assert-True ((Invoke-McpTool $client 'list_mcp_hosts').isError) 'Disposed host provider was recreated by a request.'
    Invoke-Fixture $fixture 'serve-hosts'
    Assert-True (-not (Invoke-McpTool $client 'list_mcp_hosts').isError) 'Host provider could not restart after final lease disposal.'
    Invoke-Fixture $fixture 'stop-hosts'

    'RelayDesk live SSH IPC checks passed.'
}
finally {
    foreach ($child in $children) {
        $child.StandardInput.Close()
        if (-not $child.WaitForExit(3000)) { $child.Kill() }
        $child.Dispose()
    }
    Remove-RelayDeskTestDirectory $testRoot
}
