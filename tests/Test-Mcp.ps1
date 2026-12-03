[CmdletBinding()]
param([string]$Executable)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk-mcp.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'mcp'
$profileDirectory = Join-Path $testRoot 'RelayDesk'
$profileFile = Join-Path $profileDirectory 'profiles.json'
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$process = $null

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-Rpc([string]$Method, [hashtable]$RequestParams = @{}) {
    $script:requestId++
    $request = @{ jsonrpc = '2.0'; id = $script:requestId; method = $Method; params = $RequestParams }
    $process.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 8 -Compress))
    $reply = $process.StandardOutput.ReadLineAsync()
    if (-not $reply.Wait(12000)) { throw "MCP request $Method timed out." }
    if (-not $reply.Result) { throw "MCP exited during $Method." }
    $message = $reply.Result | ConvertFrom-Json
    Assert-True ($message.id -eq $script:requestId) "Unexpected response ID for $Method."
    return $message
}

function Invoke-McpTool([string]$Name, [hashtable]$InputArgs = @{}) {
    return (Invoke-Rpc 'tools/call' @{ name = $Name; arguments = $InputArgs }).result
}

function Test-LoopbackAccess {
    $probe = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork, [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
    try {
        $probe.Connect([Net.IPEndPoint]$listener.LocalEndpoint)
        $accepted = $listener.AcceptTcpClient()
        $accepted.Dispose()
        return $true
    }
    catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -is [Net.Sockets.SocketException] -and $cause.SocketErrorCode -eq [Net.Sockets.SocketError]::AccessDenied) {
            return $false
        }
        throw
    }
    finally { $probe.Dispose() }
}

try {
    $null = [IO.Directory]::CreateDirectory($profileDirectory)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $profiles = @(
        @{ Id = 'local-test'; Name = 'Loopback'; Address = '127.0.0.1'; Port = $port; User = 'test'; Group = 'Fixtures'; Notes = 'private-note'; IdentityFile = 'private-key-path'; PuttySession = ''; AgentEnabled = $true; AgentFilesEnabled = $false }
        @{ Id = 'disabled'; Name = 'Disabled'; Address = '127.0.0.1'; Port = $port; AgentEnabled = $false; AgentFilesEnabled = $true }
        @{ Id = 'lookalike'; Name = 'String boolean'; Address = '127.0.0.1'; Port = $port; AgentEnabled = 'true' }
        @{ Id = 'duplicate'; Name = 'Duplicate A'; Address = '127.0.0.1'; Port = $port; AgentEnabled = $true }
        @{ Id = 'DUPLICATE'; Name = 'Duplicate B'; Address = '127.0.0.1'; Port = $port; AgentEnabled = $false }
        @{ Id = 'files-enabled'; Name = 'File requests'; Address = '127.0.0.1'; Port = $port; User = 'test'; AgentEnabled = $true; AgentFilesEnabled = $true }
        @{ Id = 'putty'; Name = 'PuTTY test'; Address = '127.0.0.1'; Port = $port; User = 'test'; PuttySession = 'saved'; AgentEnabled = $true }
        @{ Id = 'invalid-port'; Name = 'Invalid port test'; Address = '127.0.0.1'; Port = -1; AgentEnabled = $true }
    )
    [IO.File]::WriteAllText($profileFile, (ConvertTo-Json -InputObject $profiles -Depth 5), [Text.UTF8Encoding]::new($false))

    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.CreateNoWindow = $true
    $start.Arguments = '--data-dir "' + $profileDirectory + '"'
    $process = [Diagnostics.Process]::Start($start)
    $process.StandardInput.AutoFlush = $true
    $script:requestId = 0

    Assert-True ((Invoke-Rpc 'tools/list').error.code -eq -32002) 'A request before initialization should fail.'
    $initial = Invoke-Rpc 'initialize' @{ protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = @{ name = 'RelayDesk test'; version = '1' } }
    Assert-True ($initial.result.protocolVersion -eq '2025-11-25') 'Protocol negotiation failed.'
    $process.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $toolNames = (Invoke-Rpc 'tools/list').result.tools.name
    Assert-True (@($toolNames).Count -eq 17) 'Tool list count is wrong.'
    foreach ($name in 'list_hosts', 'check_ssh_port', 'linux_health', 'read_text_file', 'write_text_file', 'list_shared_ssh_sessions', 'run_shared_ssh_command', 'continue_shared_ssh_output', 'get_shared_ssh_state', 'read_shared_ssh_output', 'start_shared_ssh_command', 'get_shared_ssh_command', 'send_shared_ssh_key', 'send_shared_ssh_text', 'cancel_shared_ssh_command', 'list_mcp_hosts', 'open_mcp_host') {
        Assert-True ($toolNames -contains $name) "Missing tool $name."
    }
    Assert-True ($initial.result.instructions -match 'list_mcp_hosts.*open_mcp_host') 'Server instructions omitted the approved-host workflow.'
    foreach ($invalid in @(@{}, @{ hostId = '' }, @{ hostId = ' local-test' }, @{ hostId = 'local-test ' }, @{ hostId = ('x' * 129) }, @{ hostId = "bad`n" }, @{ hostId = 'local-test'; target = '127.0.0.1' }, @{ hostId = 'local-test'; password = 'never-send' })) {
        Assert-True ((Invoke-McpTool 'open_mcp_host' $invalid).isError) 'Approved-host open accepted invalid arguments.'
    }
    Assert-True ((Invoke-McpTool 'list_mcp_hosts' @{ hostId = 'local-test' }).isError) 'Approved-host listing accepted an argument.'
    $offline = Invoke-McpTool 'list_mcp_hosts'
    Assert-True ($offline.isError -and $offline.content[0].text -match 'Open RelayDesk desktop') 'Approved-host listing read profiles without the desktop provider.'
    Assert-True ((Invoke-McpTool 'open_mcp_host' @{ hostId = 'local-test' }).isError) 'Approved-host open bypassed the desktop provider.'

    $listed = Invoke-McpTool 'list_hosts'
    Assert-True (-not $listed.isError) 'Host listing failed.'
    Assert-True ($listed.content[0].text -notmatch 'private-note|private-key-path|127\.0\.0\.1') 'Host listing included private profile fields.'
    $visible = ($listed.content[0].text | ConvertFrom-Json).hosts.id
    Assert-True (@($visible).Count -eq 4 -and $visible -contains 'local-test' -and $visible -contains 'putty' -and $visible -contains 'invalid-port' -and $visible -contains 'files-enabled') 'Host listing did not enforce explicit, unique opt-in.'

    foreach ($name in 'disabled', 'lookalike', 'duplicate', 'unknown', 'invalid-port') {
        Assert-True ((Invoke-McpTool 'check_ssh_port' @{ hostId = $name }).isError) "Reachability accepted blocked profile $name."
    }
    Assert-True ((Invoke-McpTool 'check_ssh_port' @{ hostId = 'local-test'; port = 1 }).isError) 'Reachability accepted a caller-supplied port.'
    Assert-True ((Invoke-McpTool 'linux_health' @{ hostId = 'local-test'; command = 'forbidden' }).isError) 'Linux metrics accepted a caller-supplied command.'
    Assert-True ((Invoke-McpTool 'linux_health' @{ hostId = 'putty' }).isError) 'Linux metrics accepted a saved PuTTY session.'
    Assert-True ((Invoke-McpTool 'read_text_file' @{ hostId = 'local-test'; path = '/tmp/fixture' }).isError) 'A file read bypassed the file-specific opt-in.'
    Assert-True ((Invoke-McpTool 'write_text_file' @{ hostId = 'local-test'; path = '/tmp/fixture'; text = '' }).isError) 'A file write bypassed the file-specific opt-in.'
    Assert-True ((Invoke-McpTool 'write_text_file' @{ hostId = 'disabled'; path = '/tmp/fixture'; text = '' }).isError) 'The file option bypassed the host-wide opt-in.'
    Assert-True ((Invoke-McpTool 'read_text_file' @{ hostId = 'files-enabled'; path = '/tmp/../fixture' }).isError) 'A file request accepted a relative path segment.'
    Assert-True ((Invoke-McpTool 'write_text_file' @{ hostId = 'files-enabled'; path = '/tmp/fixture'; text = 'a' * 65537 }).isError) 'A file write exceeded its input limit.'

    $reachability = Invoke-McpTool 'check_ssh_port' @{ hostId = 'local-test' }
    Assert-True (-not $reachability.isError) 'Loopback reachability returned a tool error.'
    $connected = $reachability.content[0].text | ConvertFrom-Json
    if ($connected.reachable) {
        Assert-True ($listener.Pending()) 'Reachability reported success without connecting to the configured port.'
        $client = $listener.AcceptTcpClient()
        $client.Dispose()
    }
    else {
        Assert-True (-not (Test-LoopbackAccess)) 'Reachability failed even though the configured loopback port accepted a native socket.'
        Write-Warning 'Windows socket policy blocked the loopback success case. The MCP tool correctly reported unreachable.'
    }

    $profiles[0].AgentEnabled = $false
    [IO.File]::WriteAllText($profileFile, (ConvertTo-Json -InputObject $profiles -Depth 5), [Text.UTF8Encoding]::new($false))
    Assert-True ((Invoke-McpTool 'check_ssh_port' @{ hostId = 'local-test' }).isError) 'A persistent MCP process ignored a revoked host opt-in.'
    'RelayDesk MCP checks passed.'
}
finally {
    $listener.Stop()
    if ($process) {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(3000)) { $process.Kill() }
        $process.Dispose()
    }
    Remove-RelayDeskTestDirectory $testRoot
}
