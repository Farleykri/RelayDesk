[CmdletBinding()]
param(
    [string]$BuildDirectory,
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($BuildDirectory)) { $BuildDirectory = Join-Path $PSScriptRoot 'release' }
if ([String]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $PSScriptRoot 'artifacts' }
$BuildDirectory = (Resolve-Path -LiteralPath $BuildDirectory).Path
$names = @('RelayDesk.exe', 'RelayDesk-mcp.exe')
$version = $null
$files = @{}
foreach ($name in $names) {
    $path = Join-Path $BuildDirectory $name
    $current = [Version][Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion
    if ($null -ne $version -and $current -ne $version) { throw 'Build both binaries from the same version before packaging.' }
    $version = $current
    $files[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
}
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$package = Join-Path $OutputDirectory 'RelayDesk-Windows-x64.zip'
$manifest = Join-Path $OutputDirectory 'RelayDesk-update.json'
if ((Test-Path -LiteralPath $package) -or (Test-Path -LiteralPath $manifest)) { throw 'Choose an empty output directory; existing release artifacts will not be overwritten.' }
$inputs = @($names | ForEach-Object { Join-Path $BuildDirectory $_ }) + @((Join-Path $PSScriptRoot 'README.md'), (Join-Path $PSScriptRoot 'LICENSE'))
Compress-Archive -LiteralPath $inputs -DestinationPath $package
$description = @{ schema = 1; version = $version.ToString(3); asset = 'RelayDesk-Windows-x64.zip'; sha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash; files = $files }
[IO.File]::WriteAllText($manifest, ($description | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
Write-Output ('Release v' + $version.ToString(3))
Write-Output $package
Write-Output $manifest
