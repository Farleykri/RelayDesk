[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$root = New-RelayDeskTestDirectory 'install-helper'
. (Join-Path $project 'scripts\Install-RelayDesk.ps1')
Add-Type -AssemblyName System.IO.Compression, System.Web.Extensions
$script:assertions = 0
function Assert-Test($Condition, [string]$Message) { $script:assertions++; if (!$Condition) { throw $Message } }
function Reject-Test([scriptblock]$Action, [string]$Message) { $failed = $false; try { & $Action } catch { $failed = $true; $script:lastFailure = $_.Exception.Message }; Assert-Test $failed $Message }

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
foreach ($version in @('2.1.0', '2.2.0')) {
    $source = Join-Path $root ($version + '.cs')
    ('using System.Reflection; [assembly: AssemblyProduct("RelayDesk")] [assembly: AssemblyVersion("' + $version + '.0")] [assembly: AssemblyFileVersion("' + $version + '.0")] internal static class Fixture { public static int Main() { return 0; } }') | Set-Content -LiteralPath $source -Encoding UTF8
    & $compiler /nologo /target:exe /platform:x64 "/out:$(Join-Path $root ($version + '.exe'))" $source
    if ($LASTEXITCODE -ne 0) { throw 'Installer binary fixture compilation failed.' }
}
$script:newBytes = [IO.File]::ReadAllBytes((Join-Path $root '2.2.0.exe'))
$script:oldBytes = [IO.File]::ReadAllBytes((Join-Path $root '2.1.0.exe'))
$script:license = [Text.Encoding]::UTF8.GetBytes('MIT License fixture')
function New-TestZip($Entries, [switch]$Symlink) {
    $memory = New-Object IO.MemoryStream
    $zip = New-Object IO.Compression.ZipArchive $memory, ([IO.Compression.ZipArchiveMode]::Create), $true
    try {
        foreach ($pair in $Entries.GetEnumerator()) {
            $entry = $zip.CreateEntry($pair.Key)
            if ($Symlink -and $pair.Key -eq 'RelayDesk.exe') { $entry.ExternalAttributes = -1577123840 }
            $output = $entry.Open()
            try { $output.Write($pair.Value, 0, $pair.Value.Length) } finally { $output.Dispose() }
        }
    }
    finally { $zip.Dispose() }
    $bytes = $memory.ToArray(); $memory.Dispose(); return ,$bytes
}
function Set-TestRelease([byte[]]$Package, [byte[]]$Desktop = $script:newBytes, [byte[]]$Mcp = $script:newBytes) {
    $script:responses = @{}
    $script:httpCalls = 0
    $base = 'https://github.com/Farleykri/RelayDesk/releases/download/v2.2.0/'
    $release = @{ tag_name = 'v2.2.0'; draft = $false; prerelease = $false; assets = @(
        @{ name = 'RelayDesk-Windows-x64.zip'; browser_download_url = $base + 'RelayDesk-Windows-x64.zip' },
        @{ name = 'RelayDesk-update.json'; browser_download_url = $base + 'RelayDesk-update.json' }) }
    $manifest = @{ schema = 1; version = '2.2.0'; asset = 'RelayDesk-Windows-x64.zip'; sha256 = (Get-RelayDeskHash $Package); files = @{ 'RelayDesk.exe' = (Get-RelayDeskHash $Desktop); 'RelayDesk-mcp.exe' = (Get-RelayDeskHash $Mcp) } }
    $script:responses['https://api.github.com/repos/Farleykri/RelayDesk/releases/latest'] = [Text.Encoding]::UTF8.GetBytes(($release | ConvertTo-Json -Depth 8 -Compress))
    $script:responses[$base + 'RelayDesk-update.json'] = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 8 -Compress))
    $script:responses[$base + 'RelayDesk-Windows-x64.zip'] = $Package
}
function Open-RelayDeskHttpResponse([Uri]$Address) {
    $script:httpCalls++
    if (!$script:responses.ContainsKey($Address.AbsoluteUri)) { throw 'The synthetic request address was unexpected.' }
    $data = $script:responses[$Address.AbsoluteUri]
    if ($data -is [hashtable]) { $status = $data.Status; $headers = @{ Location = $data.Location }; $bytes = [byte[]]@() }
    else { $status = 200; $headers = @{}; $bytes = [byte[]]$data }
    $response = [pscustomobject]@{ StatusCode = $status; ContentLength = $bytes.Length; Headers = $headers; Bytes = $bytes }
    $response | Add-Member ScriptMethod GetResponseStream { return New-Object IO.MemoryStream (,$this.Bytes) }
    $response | Add-Member ScriptMethod Close { }
    return $response
}
function Get-Process { [CmdletBinding()] param([string[]]$Name); return @($script:processFixtures) }
$script:processFixtures = @()

$good = New-TestZip @{ 'RelayDesk.exe' = $newBytes; 'RelayDesk-mcp.exe' = $newBytes; 'LICENSE' = $license; 'README.md' = [Text.Encoding]::UTF8.GetBytes('fixture README') }
Set-TestRelease $good
$target = Join-Path $root 'install'
$whatIf = Install-RelayDesk -InstallDirectory $target -NoLaunch -WhatIf
Assert-Test (!$whatIf.ChecksumVerified -and $httpCalls -eq 0 -and ![IO.Directory]::Exists($target)) 'WhatIf downloaded or wrote files.'
$defaultWhatIf = & (Join-Path $project 'scripts\Install-RelayDesk.ps1') -NoLaunch -WhatIf
Assert-Test ($defaultWhatIf.InstallDirectory -eq (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\RelayDesk') -and !$defaultWhatIf.ChecksumVerified) 'Direct script invocation lost its default installation folder or WhatIf guard.'
$result = Install-RelayDesk -InstallDirectory $target -NoLaunch
Assert-Test ($result.Version -eq '2.2.0' -and $result.ChecksumVerified -and !$result.Launched) 'Verified no-launch installation failed.'
Assert-Test ((Get-RelayDeskFileHash (Join-Path $target 'RelayDesk.exe')) -eq (Get-RelayDeskHash $newBytes)) 'Installed desktop hash differs.'
Assert-Test ((Get-RelayDeskFileHash (Join-Path $target 'RelayDesk-mcp.exe')) -eq (Get-RelayDeskHash $newBytes)) 'Installed MCP hash differs.'
Assert-Test ([IO.File]::ReadAllText((Join-Path $target 'RelayDesk-LICENSE.txt')) -eq 'MIT License fixture') 'The license notice was not installed.'
Assert-Test (![IO.File]::Exists((Join-Path $target 'README.md'))) 'The installer wrote an unsolicited README.'
[IO.File]::WriteAllText((Join-Path $target 'unrelated.txt'), 'keep')
[IO.File]::WriteAllText((Join-Path $target 'RelayDesk-LICENSE.txt'), 'existing user notice')
$second = Install-RelayDesk -InstallDirectory $target -NoLaunch
Assert-Test ($second.ChecksumVerified -and [IO.File]::ReadAllText((Join-Path $target 'unrelated.txt')) -eq 'keep') 'Reinstallation lost an unrelated file.'
Assert-Test ([IO.File]::ReadAllText((Join-Path $target 'RelayDesk-LICENSE.txt')) -eq 'existing user notice') 'An existing notice was overwritten.'
$script:processFixtures = @([pscustomobject]@{ MainModule = [pscustomobject]@{ FileName = (Join-Path $target 'RelayDesk.exe') } })
$before = $httpCalls
Reject-Test { Install-RelayDesk -InstallDirectory $target -NoLaunch } 'A running same-path application was replaced.'
Assert-Test ($httpCalls -eq $before) 'A running installation triggered release downloads.'
$script:processFixtures = @()
$shortcutPath = Join-Path $root 'shortcuts\RelayDesk.lnk'
Assert-Test (New-RelayDeskShortcut $target $shortcutPath) 'The isolated Start menu shortcut could not be created.'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
Assert-Test ($shortcut.TargetPath -eq (Join-Path $target 'RelayDesk.exe')) 'The shortcut points to another executable.'
$shortcutBytes = [IO.File]::ReadAllBytes($shortcutPath)
Assert-Test (!(New-RelayDeskShortcut $target $shortcutPath)) 'An existing shortcut was overwritten.'
Assert-Test ((Get-RelayDeskHash ([IO.File]::ReadAllBytes($shortcutPath))) -eq (Get-RelayDeskHash $shortcutBytes)) 'An existing shortcut changed.'

foreach ($address in @('http://github.com/x', 'https://evil.invalid/x', 'https://github.com.evil.invalid/x', 'https://github.com:444/x', 'https://user:password@github.com/x', 'file:///C:/x')) {
    Reject-Test { Get-RelayDeskHttpBytes ([Uri]$address) 10 } 'An unsafe download address was allowed.'
}
$script:responses['https://github.com/redirect'] = @{ Status = 302; Location = 'https://evil.invalid/payload' }
$before = $httpCalls
Reject-Test { Get-RelayDeskHttpBytes ([Uri]'https://github.com/redirect') 10 } 'A redirect escaped the HTTPS host allowlist.'
Assert-Test ($httpCalls -eq $before + 1) 'An unapproved redirect was contacted.'
$script:responses['https://github.com/loop'] = @{ Status = 302; Location = 'https://github.com/loop' }
$before = $httpCalls
Reject-Test { Get-RelayDeskHttpBytes ([Uri]'https://github.com/loop') 10 } 'Redirect loops were not bounded.'
Assert-Test ($httpCalls -eq $before + 6) 'The redirect limit is incorrect.'
$script:responses['https://github.com/oversize'] = New-Object byte[] 11
Reject-Test { Get-RelayDeskHttpBytes ([Uri]'https://github.com/oversize') 10 } 'An oversized download was accepted.'
foreach ($metadata in @(
    @{ tag_name = 'v2.2.0'; draft = $true; prerelease = $false; assets = @() },
    @{ tag_name = 'v2.2.0'; draft = $false; prerelease = $true; assets = @() },
    @{ tag_name = 'v2.2.0'; draft = $false; prerelease = $false; assets = @(@{ name = 'RelayDesk-Windows-x64.zip'; browser_download_url = 'https://github.com/other/repo/releases/download/v2.2.0/RelayDesk-Windows-x64.zip' }) })) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($metadata | ConvertTo-Json -Depth 8 -Compress))
    Reject-Test { Get-RelayDeskRelease $bytes } 'Draft, prerelease or cross-repository metadata was accepted.'
}

$badEntries = @(
    @{ 'RelayDesk.exe' = $newBytes; 'RelayDesk-mcp.exe' = $newBytes; 'LICENSE' = $license; '../outside.txt' = $license },
    @{ 'RelayDesk.exe' = $newBytes; 'RelayDesk-mcp.exe' = $newBytes; 'LICENSE' = $license; 'extra.exe' = $newBytes },
    @{ 'RelayDesk.exe' = $newBytes; 'RelayDesk-mcp.exe' = $oldBytes; 'LICENSE' = $license })
$case = 0
foreach ($entries in $badEntries) {
    $case++; $package = New-TestZip $entries
    Set-TestRelease $package $entries['RelayDesk.exe'] $entries['RelayDesk-mcp.exe']
    $bad = Join-Path $root ('bad-' + $case)
    Reject-Test { Install-RelayDesk -InstallDirectory $bad -NoLaunch } 'An unsafe or mismatched package was installed.'
    Assert-Test (![IO.File]::Exists((Join-Path $bad 'RelayDesk.exe'))) 'An invalid package reached the installed location.'
}
$linked = New-TestZip @{ 'RelayDesk.exe' = $newBytes; 'RelayDesk-mcp.exe' = $newBytes; 'LICENSE' = $license } -Symlink
Set-TestRelease $linked
Reject-Test { Install-RelayDesk -InstallDirectory (Join-Path $root 'symlink-zip') -NoLaunch } 'A linked ZIP entry was installed.'
Set-TestRelease $good
$script:responses['https://github.com/Farleykri/RelayDesk/releases/download/v2.2.0/RelayDesk-Windows-x64.zip'] = [byte[]]@(1, 2, 3)
$bad = Join-Path $root 'bad-hash'
Reject-Test { Install-RelayDesk -InstallDirectory $bad -NoLaunch } 'A corrupt package hash was ignored.'
Assert-Test (![IO.Directory]::Exists($bad)) 'Checksum failure created an install folder.'

$nonempty = Join-Path $root 'user-folder'; [void][IO.Directory]::CreateDirectory($nonempty)
[IO.File]::WriteAllText((Join-Path $nonempty 'user.txt'), 'keep')
Reject-Test { Install-RelayDesk -InstallDirectory $nonempty -NoLaunch } 'An unrelated nonempty folder was used.'
Assert-Test ([IO.File]::ReadAllText((Join-Path $nonempty 'user.txt')) -eq 'keep') 'An unrelated user file changed.'
$mismatch = Join-Path $root 'mismatch'; [void][IO.Directory]::CreateDirectory($mismatch)
[IO.File]::WriteAllBytes((Join-Path $mismatch 'RelayDesk.exe'), $newBytes)
[IO.File]::WriteAllBytes((Join-Path $mismatch 'RelayDesk-mcp.exe'), $oldBytes)
Reject-Test { Install-RelayDesk -InstallDirectory $mismatch -NoLaunch } 'Existing mismatched versions were overwritten.'
$outside = Join-Path $root 'junction-target'; [void][IO.Directory]::CreateDirectory($outside)
$junction = Join-Path $root 'junction'
$null = New-Item -ItemType Junction -Path $junction -Value $outside
Reject-Test { Install-RelayDesk -InstallDirectory $junction -NoLaunch } 'A junction installation path was followed.'
Assert-Test ([IO.Directory]::GetFileSystemEntries($outside).Length -eq 0) 'The junction target was modified.'

Set-TestRelease $good
$upgrade = Join-Path $root 'upgrade'; [void][IO.Directory]::CreateDirectory($upgrade)
[IO.File]::WriteAllBytes((Join-Path $upgrade 'RelayDesk.exe'), $oldBytes)
[IO.File]::WriteAllBytes((Join-Path $upgrade 'RelayDesk-mcp.exe'), $oldBytes)
$originalHashFunction = (Get-Command Get-RelayDeskFileHash).ScriptBlock
$script:upgradeDesktop = Join-Path $upgrade 'RelayDesk.exe'
$script:upgradeMcp = Join-Path $upgrade 'RelayDesk-mcp.exe'
$script:blockedMcp = $null
$script:newHash = Get-RelayDeskHash $newBytes
$script:originalHashFunction = $originalHashFunction
function Get-RelayDeskFileHash([string]$Path) {
    $value = & $script:originalHashFunction $Path
    if ($Path -eq $script:upgradeDesktop -and $value -eq $script:newHash -and !$script:blockedMcp) {
        $script:blockedMcp = [IO.File]::Open($script:upgradeMcp, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    }
    return $value
}
try { Reject-Test { Install-RelayDesk -InstallDirectory $upgrade -NoLaunch } 'A blocked second replacement did not fail.' }
finally { if ($script:blockedMcp) { $script:blockedMcp.Dispose() }; Set-Item Function:Get-RelayDeskFileHash $originalHashFunction }
Assert-Test ((Get-RelayDeskFileHash (Join-Path $upgrade 'RelayDesk.exe')) -eq (Get-RelayDeskHash $oldBytes)) ('The first executable was not rolled back. ' + $script:lastFailure)
Assert-Test ((Get-RelayDeskFileHash (Join-Path $upgrade 'RelayDesk-mcp.exe')) -eq (Get-RelayDeskHash $oldBytes)) 'The second original executable changed on failure.'
Write-Output ('PASS: ' + $assertions + ' isolated verified installer assertions; no network, real app data, client settings or app launches.')
