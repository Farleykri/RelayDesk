[CmdletBinding()]
param(
    [string]$BuildDirectory,
    [switch]$Interactive
)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($BuildDirectory)) { $BuildDirectory = Join-Path $PSScriptRoot '..\release' }
$BuildDirectory = (Resolve-Path -LiteralPath $BuildDirectory).Path
$windowsPowerShell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$tests = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'Test-*.ps1' -File | Sort-Object Name)
foreach ($test in $tests) {
    if ($test.Name -eq 'Test-Desktop.ps1' -and -not $Interactive) { continue }
    $arguments = @('-NoProfile', '-File', $test.FullName)
    if ($test.Name -in 'Test-Mcp.ps1', 'Test-LiveSsh.ps1', 'Test-AppLockMcp.ps1') {
        $arguments += @('-Executable', (Join-Path $BuildDirectory 'RelayDesk-mcp.exe'))
    }
    elseif ($test.Name -in 'Test-Desktop.ps1', 'Test-FeatureWindows.ps1', 'Test-SessionControls.ps1', 'Test-AppLockUi.ps1', 'Test-AutomaticSnapshots.ps1', 'Test-SessionAssist.ps1', 'Test-LocalToolkitWindows.ps1') {
        $arguments += @('-Executable', (Join-Path $BuildDirectory 'RelayDesk.exe'))
    }
    Write-Output ('Running ' + $test.Name)
    & $windowsPowerShell @arguments
    if ($LASTEXITCODE -ne 0) { throw ($test.Name + ' failed with exit code ' + $LASTEXITCODE) }
}
