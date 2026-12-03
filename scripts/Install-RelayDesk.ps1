#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [string]$InstallDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\RelayDesk'),
    [switch]$NoLaunch,
    [switch]$StartMenuShortcut
)

$ErrorActionPreference = 'Stop'

function Assert-RelayDeskLocalPath([string]$Path) {
    if ([String]::IsNullOrWhiteSpace($Path) -or $Path -notmatch '\A[A-Za-z]:[\\/]' -or $Path.Substring(2).Contains(':') -or $Path -match '[\x00-\x1f\x7f]') {
        throw 'Choose an absolute local Windows installation folder.'
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.Length -le [IO.Path]::GetPathRoot($full).Length) { throw 'Choose an installation folder, not a drive root.' }
    $full = $full.TrimEnd('\', '/')
    $current = $full
    while ($current) {
        if (([IO.File]::Exists($current) -or [IO.Directory]::Exists($current)) -and
            (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw 'Installation paths cannot contain links, junctions or cloud placeholders. Use the default local installation folder.'
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
    return $full
}

function Assert-RelayDeskDownloadUri([Uri]$Address) {
    $allowed = @('api.github.com', 'github.com', 'release-assets.githubusercontent.com', 'objects.githubusercontent.com')
    if (!$Address.IsAbsoluteUri -or $Address.Scheme -cne 'https' -or $Address.Port -ne 443 -or $Address.UserInfo -or $Address.Fragment -or
        $allowed -notcontains $Address.DnsSafeHost.ToLowerInvariant()) {
        throw 'A release download attempted an unapproved address.'
    }
}

function Open-RelayDeskHttpResponse([Uri]$Address) {
    $request = [Net.HttpWebRequest]::Create($Address)
    $request.AllowAutoRedirect = $false
    $request.Timeout = 15000
    $request.ReadWriteTimeout = 15000
    $request.UserAgent = 'RelayDesk-Verified-Installer'
    $request.Accept = 'application/json, application/octet-stream'
    $request.UseDefaultCredentials = $false
    return $request.GetResponse()
}

function Read-RelayDeskLimitedBytes([IO.Stream]$InputStream, [int]$Limit) {
    $output = New-Object IO.MemoryStream
    try {
        $buffer = New-Object byte[] 16384
        while (($count = $InputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            if ($output.Length + $count -gt $Limit) { throw 'A release file exceeded its size limit.' }
            $output.Write($buffer, 0, $count)
        }
        return ,$output.ToArray()
    }
    finally { $output.Dispose() }
}

function Get-RelayDeskHttpBytes([Uri]$Address, [int]$Limit) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    for ($redirect = 0; $redirect -lt 6; $redirect++) {
        Assert-RelayDeskDownloadUri $Address
        $response = Open-RelayDeskHttpResponse $Address
        try {
            $status = [int]$response.StatusCode
            if ($status -in @(301, 302, 303, 307, 308)) {
                $location = $response.Headers['Location']
                if (!$location) { throw 'The release server omitted its redirect address.' }
                $Address = New-Object Uri $Address, $location
                continue
            }
            if ($status -ne 200 -or $response.ContentLength -gt $Limit) { throw 'The release server returned an invalid or oversized response.' }
            $stream = $response.GetResponseStream()
            try { return ,(Read-RelayDeskLimitedBytes $stream $Limit) }
            finally { $stream.Dispose() }
        }
        finally { $response.Close() }
    }
    throw 'The release server returned too many redirects.'
}

function ConvertFrom-RelayDeskJson([byte[]]$Bytes) {
    Add-Type -AssemblyName System.Web.Extensions
    $json = New-Object Web.Script.Serialization.JavaScriptSerializer
    $json.MaxJsonLength = 1048576
    $json.RecursionLimit = 32
    $value = $json.DeserializeObject((New-Object Text.UTF8Encoding $false, $true).GetString($Bytes))
    if ($value -isnot [Collections.Generic.Dictionary[string, object]]) { throw 'The release metadata is invalid.' }
    return ,$value
}

function Get-RelayDeskRelease([byte[]]$Bytes) {
    $value = ConvertFrom-RelayDeskJson $Bytes
    if (!$value.ContainsKey('draft') -or $value['draft'] -isnot [bool] -or $value['draft'] -or
        !$value.ContainsKey('prerelease') -or $value['prerelease'] -isnot [bool] -or $value['prerelease']) { throw 'No stable release was returned.' }
    $tag = $value['tag_name']
    if ($tag -isnot [string] -or $tag -cnotmatch '\Av?[0-9]+\.[0-9]+\.[0-9]+\z') { throw 'The release version is invalid.' }
    $version = [version]$tag.TrimStart('v')
    $assets = $value['assets']
    if ($assets -isnot [object[]] -or $assets.Count -gt 50) { throw 'The release assets are invalid.' }
    $urls = @{}
    foreach ($asset in $assets) {
        if ($asset -isnot [Collections.Generic.Dictionary[string, object]]) { throw 'The release asset metadata is invalid.' }
        $name = $asset['name']
        if ($name -cne 'RelayDesk-Windows-x64.zip' -and $name -cne 'RelayDesk-update.json') { continue }
        $expected = 'https://github.com/Farleykri/RelayDesk/releases/download/' + $tag + '/' + $name
        if ($urls.ContainsKey($name) -or $asset['browser_download_url'] -cne $expected) { throw 'The release assets do not match the official repository and version.' }
        $urls[$name] = [Uri]$expected
    }
    if ($urls.Count -ne 2) { throw 'The release is missing the official package or checksum manifest.' }
    return [pscustomobject]@{ Version = $version; Package = $urls['RelayDesk-Windows-x64.zip']; Manifest = $urls['RelayDesk-update.json'] }
}

function Get-RelayDeskManifest([byte[]]$Bytes, [version]$Version) {
    $value = ConvertFrom-RelayDeskJson $Bytes
    $files = $value['files']
    if ($value['schema'] -isnot [int] -or $value['schema'] -ne 1 -or $value['version'] -cne $Version.ToString(3) -or
        $value['asset'] -cne 'RelayDesk-Windows-x64.zip' -or $value['sha256'] -isnot [string] -or $value['sha256'] -cnotmatch '\A[0-9a-fA-F]{64}\z' -or
        $files -isnot [Collections.Generic.Dictionary[string, object]] -or $files.Count -ne 2) { throw 'The checksum manifest does not match this release.' }
    foreach ($name in @('RelayDesk.exe', 'RelayDesk-mcp.exe')) {
        if (!$files.ContainsKey($name) -or $files[$name] -isnot [string] -or $files[$name] -cnotmatch '\A[0-9a-fA-F]{64}\z') { throw 'The application checksums are invalid.' }
    }
    return $value
}

function Get-RelayDeskHash([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Get-RelayDeskFileHash([string]$Path) {
    $null = Assert-RelayDeskLocalPath $Path
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        if ($stream.Length -lt 1 -or $stream.Length -gt 33554432) { throw 'An application file is empty or oversized.' }
        return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
    }
    finally { $sha.Dispose(); $stream.Dispose() }
}

function Get-RelayDeskBinaryVersion([string]$Path) {
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($info.ProductName -cne 'RelayDesk') { throw 'An application file is not identified as RelayDesk.' }
    $version = [Reflection.AssemblyName]::GetAssemblyName($Path).Version
    if ($version.Revision -ne 0) { throw 'An application file has an unexpected version.' }
    return $version
}

function Expand-RelayDeskPackage([byte[]]$Package, [string]$Directory, $Manifest, [version]$Version) {
    Add-Type -AssemblyName System.IO.Compression
    $null = Assert-RelayDeskLocalPath $Directory
    $null = [IO.Directory]::CreateDirectory($Directory)
    $memory = New-Object IO.MemoryStream (,$Package)
    $archive = New-Object IO.Compression.ZipArchive $memory, ([IO.Compression.ZipArchiveMode]::Read), $false
    $seen = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $expanded = [long]0
    try {
        if ($archive.Entries.Count -lt 3 -or $archive.Entries.Count -gt 4) { throw 'The package has unexpected files or is missing its license.' }
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if (($name -cne 'RelayDesk.exe' -and $name -cne 'RelayDesk-mcp.exe' -and $name -cne 'README.md' -and $name -cne 'LICENSE') -or
                !$seen.Add($name) -or $entry.Length -lt 1 -or $entry.Length -gt 33554432 -or (($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000) { throw 'The package contains an unexpected, linked, duplicate or oversized file.' }
            $expanded += $entry.Length
            if ($expanded -gt 67108864) { throw 'The expanded package exceeds its size limit.' }
            $stream = $entry.Open()
            try { $bytes = Read-RelayDeskLimitedBytes $stream ([int]$entry.Length) }
            finally { $stream.Dispose() }
            if ($name -ceq 'README.md') { continue }
            if ($name -cne 'LICENSE' -and (Get-RelayDeskHash $bytes) -ine $Manifest['files'][$name]) { throw 'An application file failed checksum verification.' }
            $target = Join-Path $Directory $name
            $null = Assert-RelayDeskLocalPath $target
            [IO.File]::WriteAllBytes($target, $bytes)
            if ($name -cne 'LICENSE' -and (Get-RelayDeskBinaryVersion $target) -ne (New-Object Version $Version.Major, $Version.Minor, $Version.Build, 0)) { throw 'The application version does not match the release.' }
        }
        foreach ($name in @('RelayDesk.exe', 'RelayDesk-mcp.exe', 'LICENSE')) { if (!$seen.Contains($name)) { throw 'The package is missing an application file or license.' } }
    }
    finally { $archive.Dispose(); $memory.Dispose() }
}

function Assert-RelayDeskNotRunning([string]$Directory) {
    foreach ($process in @(Get-Process -Name 'RelayDesk', 'RelayDesk-mcp' -ErrorAction SilentlyContinue)) {
        try { $path = $process.MainModule.FileName }
        catch { continue }
        if ($path -and [String]::Equals([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path)), $Directory, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'RelayDesk or its MCP helper is running from this folder. Use the in-app update controls, or close it and reconnect the client before trying again. No process was stopped.'
        }
    }
}

function New-RelayDeskPrivateDirectory([string]$Path) {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $security = New-Object Security.AccessControl.DirectorySecurity
    $security.SetOwner($sid)
    $security.SetAccessRuleProtection($true, $false)
    $rule = New-Object Security.AccessControl.FileSystemAccessRule $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'
    $security.AddAccessRule($rule)
    $null = [IO.Directory]::CreateDirectory($Path, $security)
}

function Install-RelayDeskFiles([string]$Directory, [string]$Stage, $Manifest) {
    $names = @('RelayDesk.exe', 'RelayDesk-mcp.exe')
    $originals = @{}
    foreach ($name in $names) {
        $target = Join-Path $Directory $name
        if ([IO.File]::Exists($target)) {
            $originals[$name] = Get-RelayDeskFileHash $target
            $backup = Join-Path $Stage ($name + '.original')
            [IO.File]::Copy($target, $backup, $false)
            if ((Get-RelayDeskFileHash $backup) -cne $originals[$name]) { throw 'An original application backup could not be verified.' }
        }
    }
    $written = New-Object 'Collections.Generic.List[string]'
    try {
        foreach ($name in $names) {
            $target = Join-Path $Directory $name
            $payload = Join-Path (Join-Path $Stage 'payload') $name
            $null = Assert-RelayDeskLocalPath $target
            if ((Get-RelayDeskFileHash $payload) -ine $Manifest['files'][$name]) { throw 'The staged application changed before installation.' }
            if ($originals.ContainsKey($name)) {
                if ((Get-RelayDeskFileHash $target) -cne $originals[$name]) { throw 'The installed application changed during preparation.' }
                [IO.File]::Replace($payload, $target, (Join-Path $Stage ($name + '.replaced')))
            }
            else { [IO.File]::Move($payload, $target) }
            $written.Add($name)
            if ((Get-RelayDeskFileHash $target) -ine $Manifest['files'][$name]) { throw 'An installed application checksum could not be verified.' }
        }
    }
    catch {
        try {
            foreach ($name in $written) {
                $target = Join-Path $Directory $name
                $null = Assert-RelayDeskLocalPath $target
                if ($originals.ContainsKey($name)) {
                    if ((Get-RelayDeskFileHash $target) -ine $Manifest['files'][$name]) { throw 'An application file changed during rollback. Existing versions were retained for recovery.' }
                    $restore = Join-Path $Stage ($name + '.restore')
                    [IO.File]::Copy((Join-Path $Stage ($name + '.original')), $restore, $false)
                    if ((Get-RelayDeskFileHash $restore) -cne $originals[$name]) { throw 'A rollback checksum could not be verified.' }
                    [IO.File]::Replace($restore, $target, (Join-Path $Stage ($name + '.rollback-replaced')))
                }
                elseif ([IO.File]::Exists($target) -and (Get-RelayDeskFileHash $target) -ieq $Manifest['files'][$name]) { [IO.File]::Delete($target) }
            }
            foreach ($name in $originals.Keys) { if ((Get-RelayDeskFileHash (Join-Path $Directory $name)) -cne $originals[$name]) { throw 'Original application restoration could not be verified.' } }
        }
        catch { throw 'Installation failed and automatic recovery could not finish. Verified rollback copies are retained in the installation staging folder; repair the app before launching it.' }
        throw 'Installation failed. Original application files were preserved or restored; staging and backup files were retained.'
    }
}

function New-RelayDeskShortcut([string]$Directory, [string]$ShortcutPath) {
    $null = Assert-RelayDeskLocalPath $ShortcutPath
    if ([IO.File]::Exists($ShortcutPath)) { return $false }
    $folder = [IO.Path]::GetDirectoryName($ShortcutPath)
    $null = [IO.Directory]::CreateDirectory($folder)
    $temporary = Join-Path $folder ('.relaydesk-' + [Guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($temporary)
        $shortcut.TargetPath = Join-Path $Directory 'RelayDesk.exe'
        $shortcut.WorkingDirectory = $Directory
        $shortcut.Description = 'RelayDesk local terminal workspace'
        $shortcut.Save()
        [IO.File]::Move($temporary, $ShortcutPath)
        return $true
    }
    finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}

function Install-RelayDesk {
    [CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
    param([string]$InstallDirectory, [switch]$NoLaunch, [switch]$StartMenuShortcut)

    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or ![Environment]::Is64BitOperatingSystem) { throw 'RelayDesk requires 64-bit Windows. No download or installation was performed.' }
    if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run this installer with Windows PowerShell 5.1 (powershell.exe). No download or installation was performed.' }
    $directory = Assert-RelayDeskLocalPath $InstallDirectory
    if (!$PSCmdlet.ShouldProcess($directory, 'Download and install the verified official RelayDesk release for this user')) {
        return [pscustomobject]@{ Version = $null; InstallDirectory = $directory; ChecksumVerified = $false; Launched = $false; NextStep = 'No download or installation was performed.' }
    }
    $stage = $null
    $mutex = $null
    $ownsMutex = $false
    try {
        $key = Get-RelayDeskHash ([Text.Encoding]::UTF8.GetBytes($directory.ToUpperInvariant()))
        $mutex = New-Object Threading.Mutex $false, ('Local\RelayDesk.UpdateInstall.' + $key)
        try { $ownsMutex = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $ownsMutex = $true }
        if (!$ownsMutex) { throw 'Another installation for this folder is active.' }
        Assert-RelayDeskNotRunning $directory
        $desktop = Join-Path $directory 'RelayDesk.exe'
        $mcp = Join-Path $directory 'RelayDesk-mcp.exe'
        $hasDesktop = [IO.File]::Exists($desktop)
        $hasMcp = [IO.File]::Exists($mcp)
        if ($hasDesktop -ne $hasMcp -or ([IO.Directory]::Exists($directory) -and [IO.Directory]::GetFileSystemEntries($directory).Length -gt 0 -and !$hasDesktop)) { throw 'A nonempty target folder is not a complete RelayDesk installation. Choose a new empty folder.' }
        $existing = $null
        if ($hasDesktop) {
            $null = Get-RelayDeskFileHash $desktop; $null = Get-RelayDeskFileHash $mcp
            $existing = Get-RelayDeskBinaryVersion $desktop
            if ((Get-RelayDeskBinaryVersion $mcp) -ne $existing) { throw 'The existing RelayDesk application versions differ. Repair the folder or choose a new one.' }
        }
        $release = Get-RelayDeskRelease (Get-RelayDeskHttpBytes ([Uri]'https://api.github.com/repos/Farleykri/RelayDesk/releases/latest') 1048576)
        if ($existing -and $existing -gt (New-Object Version $release.Version.Major, $release.Version.Minor, $release.Version.Build, 0)) { throw 'The installed application is newer than the latest stable release. Downgrading is refused.' }
        $manifest = Get-RelayDeskManifest (Get-RelayDeskHttpBytes $release.Manifest 65536) $release.Version
        $package = Get-RelayDeskHttpBytes $release.Package 67108864
        if ((Get-RelayDeskHash $package) -ine $manifest['sha256']) { throw 'The official package failed checksum verification.' }
        $null = [IO.Directory]::CreateDirectory($directory)
        $stage = Join-Path $directory ('.relaydesk-install-' + [Guid]::NewGuid().ToString('N'))
        $null = Assert-RelayDeskLocalPath $stage
        New-RelayDeskPrivateDirectory $stage
        Expand-RelayDeskPackage $package (Join-Path $stage 'payload') $manifest $release.Version
        Assert-RelayDeskNotRunning $directory
        Install-RelayDeskFiles $directory $stage $manifest
        $notice = Join-Path $directory 'RelayDesk-LICENSE.txt'
        if (![IO.File]::Exists($notice)) { [IO.File]::Copy((Join-Path (Join-Path $stage 'payload') 'LICENSE'), $notice, $false) }
        $shortcut = $false
        $warnings = New-Object 'Collections.Generic.List[string]'
        if ($StartMenuShortcut) {
            $shortcutPath = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Microsoft\Windows\Start Menu\Programs\RelayDesk.lnk'
            try { $shortcut = New-RelayDeskShortcut $directory $shortcutPath }
            catch { $warnings.Add('The app was installed, but the Start menu shortcut could not be created. Existing shortcuts were kept.') }
        }
        $launched = $false
        if (!$NoLaunch) {
            $start = New-Object Diagnostics.ProcessStartInfo $desktop
            $start.UseShellExecute = $false
            $start.WorkingDirectory = $directory
            try {
                $child = [Diagnostics.Process]::Start($start)
                if ($child) { $child.Dispose(); $launched = $true }
            }
            catch { $warnings.Add('The app was installed, but its process could not be launched. Open RelayDesk.exe from the installation folder.') }
        }
        return [pscustomobject]@{ Version = $release.Version.ToString(3); InstallDirectory = $directory; ChecksumVerified = $true; Launched = $launched; ShortcutCreated = $shortcut; BackupDirectory = $stage; Warnings = $warnings.ToArray(); NextStep = 'Open RelayDesk, then open Agent access > Connect Codex or Claude to choose and approve a client connection. A launched process does not confirm that a window is ready; another RelayDesk instance may already own the workspace.' }
    }
    catch {
        $message = [string]$_.Exception.Message
        $message = [regex]::Replace($message, 'https?://\S+', '[address omitted]')
        $message = [regex]::Replace($message, '[\x00-\x1f\x7f]', ' ')
        if ($message.Length -gt 500) { $message = $message.Substring(0, 500) }
        throw ('RelayDesk installation did not complete: ' + $message)
    }
    finally { if ($ownsMutex) { $mutex.ReleaseMutex() }; if ($mutex) { $mutex.Dispose() } }
}

if ($MyInvocation.InvocationName -ne '.') {
    $arguments = @{}
    foreach ($key in $PSBoundParameters.Keys) { $arguments[$key] = $PSBoundParameters[$key] }
    $arguments['InstallDirectory'] = $InstallDirectory
    Install-RelayDesk @arguments
}
