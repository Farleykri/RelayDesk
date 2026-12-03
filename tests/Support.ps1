$script:RelayDeskTestDirectories = @{}
$script:RelayDeskTestPathSafetyType = $null

function New-RelayDeskTestDirectory {
    param([Parameter(Mandatory = $true)][ValidatePattern('\A[a-z0-9-]+\z')][string] $Name)

    $baseDirectory = $env:RELAYDESK_TEST_ROOT
    if ([String]::IsNullOrWhiteSpace($baseDirectory)) {
        $baseDirectory = Join-Path ([IO.Path]::GetTempPath()) 'RelayDesk.Tests'
    }
    $baseDirectory = [IO.Path]::GetFullPath($baseDirectory)
    if ($baseDirectory.Length -gt ([IO.Path]::GetPathRoot($baseDirectory)).Length) {
        $baseDirectory = $baseDirectory.TrimEnd([IO.Path]::DirectorySeparatorChar)
    }
    $directory = Join-Path $baseDirectory ($Name + '-' + [Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($directory)
    $script:RelayDeskTestDirectories[$directory] = $baseDirectory
    return $directory
}

function Remove-RelayDeskTestDirectory {
    param([Parameter(Mandatory = $true)][string] $Path)

    $directory = [IO.Path]::GetFullPath($Path)
    if (-not $script:RelayDeskTestDirectories.ContainsKey($directory) -or
        -not [String]::Equals([IO.Path]::GetDirectoryName($directory), $script:RelayDeskTestDirectories[$directory], [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to remove a directory that was not created by this test.'
    }
    if ([IO.Directory]::Exists($directory)) {
        $item = Get-Item -LiteralPath $directory -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            if ($null -eq $script:RelayDeskTestPathSafetyType) {
                $types = Add-Type -Path (Join-Path $PSScriptRoot '..\src\UpdatePathSafety.cs') -PassThru
                $script:RelayDeskTestPathSafetyType = $types | Where-Object FullName -EQ 'RelayDesk.UpdatePathSafety'
            }
            $method = $script:RelayDeskTestPathSafetyType.GetMethod('EnsureSafePath', [Reflection.BindingFlags]'Static,NonPublic,Public')
            [void]$method.Invoke($null, [object[]]@([string]$directory))
        }
        Remove-Item -LiteralPath $directory -Recurse -Force
    }
    $script:RelayDeskTestDirectories.Remove($directory)
}
