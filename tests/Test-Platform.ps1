$ErrorActionPreference = 'Stop'

function Assert-True([bool]$Condition, [string]$Description) {
    if (-not $Condition) {
        throw $Description
    }
}

function Test-LoopbackAllowed([System.Net.IPEndPoint]$Endpoint) {
    $socket = [System.Net.Sockets.Socket]::new($Endpoint.AddressFamily, 'Stream', 'Tcp')
    try {
        $socket.Connect($Endpoint)
        return $true
    } catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -is [System.Net.Sockets.SocketException] -and $cause.SocketErrorCode -eq 'AccessDenied') {
            Write-Warning 'Windows denied the test process access to loopback. Skipping the reachable-port assertion.'
            return $false
        }

        throw
    } finally {
        $socket.Dispose()
    }
}

$source = Join-Path $PSScriptRoot '..\src\Platform.cs'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
. (Join-Path $PSScriptRoot 'Support.ps1')
$testDirectory = New-RelayDeskTestDirectory 'platform'
$assembly = Join-Path $testDirectory 'Platform.dll'
$profilesPath = Join-Path $testDirectory 'profiles.json'
$listener = $null
$platformLoaded = $false

try {
    & $compiler /nologo /target:library /langversion:5 /reference:System.Web.Extensions.dll /reference:System.Security.dll "/out:$assembly" (Resolve-Path -LiteralPath $source).Path (Join-Path $PSScriptRoot '..\src\AppLock.cs') (Join-Path $PSScriptRoot '..\src\WindowsHello.cs')
    if ($LASTEXITCODE -ne 0) {
        throw 'Platform compilation failed.'
    }

    [System.Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($assembly)) | Out-Null
    $platformLoaded = $true
    [RelayDesk.Platform]::DataDirectoryOverride = $testDirectory
    Assert-True (([RelayDesk.Platform]::LoadProfiles()).Count -eq 0) 'An absent profile file must load as an empty list.'

    $profile = [RelayDesk.HostProfile]::new()
    $profile.Name = 'Fixture host'
    $profile.Address = '127.0.0.1'
    $profile.User = 'lab-user'
    $profile.AgentFilesEnabled = $true
    $profiles = [System.Collections.Generic.List[RelayDesk.HostProfile]]::new()
    $profiles.Add($profile)
    [RelayDesk.Platform]::SaveProfiles($profiles)
    $savedProfile = [RelayDesk.Platform]::LoadProfiles()[0]
    Assert-True (-not $savedProfile.AgentFilesEnabled) 'A disabled agent must reject file permission.'
    Assert-True (-not $savedProfile.AllowLegacyRsaHostKey) 'Legacy RSA must be opt-in.'

    $flags = [System.Reflection.BindingFlags]::Static -bor [System.Reflection.BindingFlags]::NonPublic
    $argumentBuilder = [RelayDesk.Platform].GetMethod('InteractiveOpenSshArguments', $flags)
    $defaultArguments = $argumentBuilder.Invoke($null, @($savedProfile, $false))
    Assert-True ($defaultArguments -notcontains '-oHostKeyAlgorithms=+ssh-rsa') 'Normal OpenSSH connections must use their default host key algorithms.'
    $profile.AllowLegacyRsaHostKey = $true
    [RelayDesk.Platform]::SaveProfiles($profiles)
    $savedProfile = [RelayDesk.Platform]::LoadProfiles()[0]
    foreach ($sftp in $false, $true) {
        $arguments = $argumentBuilder.Invoke($null, @($savedProfile, $sftp))
        Assert-True ($arguments -contains '-oHostKeyAlgorithms=+ssh-rsa') 'The explicit fallback must apply to interactive SSH and SFTP.'
        Assert-True (-not ($arguments -match 'StrictHostKeyChecking|PubkeyAcceptedAlgorithms')) 'The fallback must preserve host-key checks and user authentication.'
    }

    $profile.AgentEnabled = $true
    $profile.AgentFilesEnabled = $true
    [RelayDesk.Platform]::SaveProfiles($profiles)
    $savedProfile = [RelayDesk.Platform]::LoadProfiles()[0]
    Assert-True ($savedProfile.Id -eq $profile.Id -and $savedProfile.AgentFilesEnabled) 'Profile IDs and an enabled permission must survive save and reload.'

    Set-Content -LiteralPath $profilesPath -Value '[{"AgentFilesEnabled":true,"AgentEnabled":true}]' -Encoding ASCII
    Assert-True (([RelayDesk.Platform]::LoadProfiles())[0].AgentFilesEnabled) 'JSON property order must not affect permitted file access.'
    Assert-True (-not ([RelayDesk.Platform]::LoadProfiles())[0].AllowLegacyRsaHostKey) 'Old profiles must load without enabling the fallback.'
    Set-Content -LiteralPath $profilesPath -Value '[{"AgentFilesEnabled":true,"AgentEnabled":"true","AllowLegacyRsaHostKey":"true"},{"AgentEnabled":true,"agentfilesenabled":true,"allowlegacyrsahostkey":true}]' -Encoding ASCII
    $malformed = [RelayDesk.Platform]::LoadProfiles()
    Assert-True (-not $malformed[0].AgentEnabled -and -not $malformed[0].AgentFilesEnabled -and -not $malformed[1].AgentFilesEnabled) 'Only explicitly named JSON booleans can grant agent access.'
    Assert-True (-not $malformed[0].AllowLegacyRsaHostKey -and -not $malformed[1].AllowLegacyRsaHostKey) 'Only an explicit JSON boolean can enable legacy RSA.'

    $profile.Notes = 'Saved on second write.'
    $profile.AgentEnabled = $false
    [RelayDesk.Platform]::SaveProfiles($profiles)
    $profile.AgentEnabled = $true
    Assert-True (-not $profile.AgentFilesEnabled) 'Re-enabling agent access must require a new file grant.'
    [RelayDesk.Platform]::SaveProfiles($profiles)
    $savedProfile = [RelayDesk.Platform]::LoadProfiles()[0]
    Assert-True ($savedProfile.Notes -eq $profile.Notes -and -not $savedProfile.AgentFilesEnabled) 'Updating a profile must replace the prior data and permission.'
    Assert-True (@(Get-ChildItem -LiteralPath $testDirectory -Filter '*.tmp').Count -eq 0) 'The store must remove its temporary file after a save.'

    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $profile.Port = $listener.LocalEndpoint.Port
    if (Test-LoopbackAllowed $listener.LocalEndpoint) {
        Assert-True ([RelayDesk.Platform]::CheckTcp($profile, 1000)) 'A listener on IPv4 loopback must be reachable.'
    }
    $listener.Stop()
    Assert-True (-not [RelayDesk.Platform]::CheckTcp($profile, 1000)) 'A closed loopback port must report unavailable.'

    if ([System.Net.Sockets.Socket]::OSSupportsIPv6) {
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::IPv6Loopback, 0)
        $listener.Start()
        $profile.Address = '[::1]'
        $profile.Port = $listener.LocalEndpoint.Port
        if (Test-LoopbackAllowed $listener.LocalEndpoint) {
            Assert-True ([RelayDesk.Platform]::CheckTcp($profile, 1000)) 'A listener on IPv6 loopback must be reachable.'
        }
        $listener.Stop()
    }

    $profile.Address = '127.0.0.1; another-command'
    $rejected = $false
    try {
        [RelayDesk.Platform]::CheckTcp($profile, 1000) | Out-Null
    } catch [System.ArgumentException] {
        $rejected = $true
    }
    Assert-True $rejected 'An invalid address must be rejected before opening a socket.'
    Write-Output 'Platform tests passed.'
} finally {
    if ($null -ne $listener) {
        $listener.Stop()
    }

    if ($platformLoaded) {
        [RelayDesk.Platform]::DataDirectoryOverride = $null
    }
    if (Test-Path -LiteralPath $profilesPath) {
        Remove-Item -LiteralPath $profilesPath
    }
    if (Test-Path -LiteralPath $assembly) {
        Remove-Item -LiteralPath $assembly
    }
    if ((Test-Path -LiteralPath $testDirectory) -and @(Get-ChildItem -LiteralPath $testDirectory -Force).Count -eq 0) {
        Remove-Item -LiteralPath $testDirectory
    }
}
