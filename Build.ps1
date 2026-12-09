[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [switch]$DesktopOnly
)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $PSScriptRoot 'release' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$source = Join-Path $PSScriptRoot 'src'

if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The inbox .NET Framework x64 C# compiler was not found.'
}
$null = New-Item -Path $OutputDirectory -ItemType Directory -Force
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path

function Invoke-RelayCompiler([string[]] $CompilerArguments) {
    & $compiler /nologo /codepage:65001 /langversion:5 /platform:x64 /optimize+ /warnaserror+ @CompilerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "RelayDesk compilation failed with exit code $LASTEXITCODE."
    }
}

Invoke-RelayCompiler @(
    '/target:winexe'
    "/out:$(Join-Path $OutputDirectory 'RelayDesk.exe')"
    "/resource:$(Join-Path $source 'Main.xaml'),RelayDesk.Main.xaml"
    "/reference:$(Join-Path $wpf 'WindowsBase.dll')"
    "/reference:$(Join-Path $wpf 'PresentationCore.dll')"
    "/reference:$(Join-Path $wpf 'PresentationFramework.dll')"
    "/reference:$(Join-Path $framework 'System.Xaml.dll')"
    "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')"
    "/reference:$(Join-Path $framework 'System.Security.dll')"
    "/reference:$(Join-Path $framework 'System.Data.dll')"
    "/reference:$(Join-Path $framework 'System.IO.Compression.dll')"
    "/reference:$(Join-Path $framework 'System.IO.Compression.FileSystem.dll')"
    (Join-Path $source 'VersionInfo.cs')
    (Join-Path $source 'UpdatePathSafety.cs')
    (Join-Path $source 'Updater.cs')
    (Join-Path $source 'McpClientSetup.cs')
    (Join-Path $source 'McpSetupWindow.cs')
    (Join-Path $source 'UpdateInstaller.cs')
    (Join-Path $source 'Desktop.cs')
    (Join-Path $source 'ProfileEditor.cs')
    (Join-Path $source 'Platform.cs')
    (Join-Path $source 'AppLock.cs')
    (Join-Path $source 'WindowsHello.cs')
    (Join-Path $source 'AppLockWindow.cs')
    (Join-Path $source 'SshTerminal.cs')
    (Join-Path $source 'LiveSshWindow.cs')
    (Join-Path $source 'LiveSshWindow.Controls.cs')
    (Join-Path $source 'LiveSshWindow.Assist.cs')
    (Join-Path $source 'LinuxMetrics.cs')
    (Join-Path $source 'LiveSshWindow.Snapshots.cs')
    (Join-Path $source 'LiveSshWindow.Persistent.cs')
    (Join-Path $source 'LiveSshWindow.HostIdentity.cs')
    (Join-Path $source 'LiveSshBridge.cs')
    (Join-Path $source 'SessionProtocol.cs')
    (Join-Path $source 'TerminalScreen.cs')
    (Join-Path $source 'TerminalView.cs')
    (Join-Path $source 'TerminalSearchWindow.cs')
    (Join-Path $source 'SerialConsoleWindow.cs')
    (Join-Path $source 'LocalShellWindow.cs')
    (Join-Path $source 'RemoteDesktopWindow.cs')
    (Join-Path $source 'DatabaseClient.cs')
    (Join-Path $source 'DatabaseWindow.cs')
    (Join-Path $source 'WorkspaceWindow.cs')
    (Join-Path $source 'LocalHistory.cs')
    (Join-Path $source 'HistoryWindow.cs')
    (Join-Path $source 'SessionReport.cs')
    (Join-Path $source 'FileBrowserWindow.cs')
    (Join-Path $source 'DualFileBrowserWindow.cs')
    (Join-Path $source 'HostTools.cs')
    (Join-Path $source 'LocalPreferences.cs')
    (Join-Path $source 'PersistentHostAccess.cs')
    (Join-Path $source 'HostKeyTrust.cs')
    (Join-Path $source 'LocalAssistantWindow.cs')
)

if (-not $DesktopOnly) {
    Invoke-RelayCompiler @(
        '/target:exe'
        "/out:$(Join-Path $OutputDirectory 'RelayDesk-mcp.exe')"
        "/reference:$(Join-Path $framework 'System.Web.Extensions.dll')"
        "/reference:$(Join-Path $framework 'System.Windows.Forms.dll')"
        "/reference:$(Join-Path $framework 'System.Drawing.dll')"
        "/reference:$(Join-Path $framework 'System.Security.dll')"
        (Join-Path $source 'Mcp.cs')
        (Join-Path $source 'VersionInfo.cs')
        (Join-Path $source 'AgentFiles.cs')
        (Join-Path $source 'Platform.cs')
        (Join-Path $source 'AppLock.cs')
        (Join-Path $source 'WindowsHello.cs')
        (Join-Path $source 'LiveSshBridge.cs')
        (Join-Path $source 'SessionProtocol.cs')
        (Join-Path $source 'LocalHistory.cs')
    )
}
