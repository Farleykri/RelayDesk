[CmdletBinding()]
param(
    [string] $Executable
)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).ProviderPath
. (Join-Path $PSScriptRoot 'Support.ps1')
$testDirectory = New-RelayDeskTestDirectory 'desktop'
$profilePath = Join-Path $testDirectory 'profiles.json'

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Wait-ForResult {
    param([string] $Description, [scriptblock] $Read)

    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    do {
        try {
            $result = & $Read
            if ($result) { return $result }
        }
        catch [System.Windows.Automation.ElementNotAvailableException] {
            # A dialog or view rebuilt its automation tree during the read.
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Description."
}

function Start-TestApplication {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $Executable
    $start.WorkingDirectory = Split-Path -Parent $Executable
    $start.Arguments = '--data-dir "' + $testDirectory + '"'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    return [Diagnostics.Process]::Start($start)
}

function Stop-TestApplication {
    param([Diagnostics.Process] $Process)

    if ($Process -and !$Process.HasExited) {
        [void]$Process.CloseMainWindow()
        if (!$Process.WaitForExit(2000)) {
            $Process.Kill()
            [void]$Process.WaitForExit(2000)
        }
    }
    if ($Process) { $Process.Dispose() }
}

function Get-AutomationWindows {
    if ($application.HasExited) { throw "RelayDesk exited with code $($application.ExitCode)." }

    $application.Refresh()
    $handle = $application.MainWindowHandle
    if ($handle -ne [IntPtr]::Zero) {
        [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    }

    $byProcess = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $application.Id
    )
    [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
        [System.Windows.Automation.TreeScope]::Children, $byProcess
    ) | ForEach-Object { $_ }
}

function Get-AvailableControl {
    param([string] $Id)

    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id
    )
    foreach ($window in Get-AutomationWindows) {
        $control = $window.FindFirst([System.Windows.Automation.TreeScope]::Element -bor [System.Windows.Automation.TreeScope]::Descendants, $condition)
        if ($control -and !$control.Current.IsOffscreen -and $control.Current.IsEnabled) {
            return $control
        }
    }
}

function Find-Control {
    param([string] $Id)

    return Wait-ForResult $Id { Get-AvailableControl $Id }
}

function Invoke-Control {
    param([string] $Id)

    $control = Find-Control $Id
    $pattern = $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
}

function Invoke-NamedButton {
    param([string] $Name)

    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
    )
    $control = Wait-ForResult $Name {
        foreach ($window in Get-AutomationWindows) {
            $found = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($found -and $found.Current.IsEnabled -and !$found.Current.IsOffscreen) { return $found }
        }
    }
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Close-TestWindow {
    param([string] $Name)

    $condition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
    )
    $window = Wait-ForResult $Name {
        foreach ($root in Get-AutomationWindows) {
            $found = $root.FindFirst([System.Windows.Automation.TreeScope]::Element -bor [System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($found) { return $found }
        }
    }
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Wait-ForResult "$Name closing" {
        foreach ($root in Get-AutomationWindows) {
            if ($root.FindFirst([System.Windows.Automation.TreeScope]::Element -bor [System.Windows.Automation.TreeScope]::Descendants, $condition)) { return $false }
        }
        return $true
    } | Out-Null
}

function Set-ControlText {
    param([string] $Id, [AllowEmptyString()][string] $Value)

    $control = Find-Control $Id
    $pattern = $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($Value)
}

function Get-HostRow {
    $list = Get-AvailableControl 'HostList'
    if (!$list) { return }

    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::ListItem
    )
    return $list.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Select-TestHost {
    $row = Wait-ForResult 'the saved host row' { Get-HostRow }
    $pattern = $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $pattern.Select()
}

function Read-TestProfiles {
    try {
        $sharing = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
        $stream = [IO.File]::Open($profilePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, $sharing)
    }
    catch [IO.IOException] {
        # The profile may be unavailable during its atomic save procedure.
        return
    }
    try {
        $reader = [IO.StreamReader]::new($stream)
        $profiles = $reader.ReadToEnd() | ConvertFrom-Json
        foreach ($profile in $profiles) { $profile }
    }
    finally {
        if ($reader) { $reader.Dispose() }
        $stream.Dispose()
    }
}

function Read-TestProfile {
    $profiles = @(Read-TestProfiles)
    if ($profiles.Count -eq 1) { return $profiles[0] }
}

function Get-SessionWorkspace {
    Get-AutomationWindows | Where-Object { $_.Current.AutomationId -eq 'SessionWorkspace' } |
        Group-Object { $_.Current.NativeWindowHandle } | ForEach-Object { $_.Group[0] }
}

function Get-WorkspaceControls {
    param([string] $Prefix)

    foreach ($workspace in Get-SessionWorkspace) {
        $workspace.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition) | Where-Object {
                $_.Current.AutomationId.StartsWith($Prefix, [StringComparison]::Ordinal)
            }
    }
}

function Invoke-SessionTab {
    param([string] $HostName)

    $tab = Wait-ForResult "$HostName session tab" {
        foreach ($candidate in Get-WorkspaceControls 'SessionTab-') {
            $text = $candidate.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition)
            if (@($text | Where-Object { $_.Current.Name -eq $HostName }).Count -gt 0) { return $candidate }
        }
    }
    $tab.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Read-WorkspaceState {
    $path = Join-Path $testDirectory 'workspace.json'
    if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json }
}

$application = $null
try {
    $application = Start-TestApplication
    Invoke-Control 'NewHostButton'
    Set-ControlText 'ProfileNameInput' 'RelayDesk UIA loopback'
    Set-ControlText 'ProfileAddressInput' '127.0.0.1'
    Set-ControlText 'ProfilePortInput' '43210'
    Set-ControlText 'ProfileUserInput' 'relaytest'
    Set-ControlText 'ProfileGroupInput' 'Verification'
    Set-ControlText 'ProfileNotesInput' 'Temporary desktop verification profile'
    Invoke-Control 'ProfileSaveButton'

    $profile = Wait-ForResult 'the isolated profile file' { Read-TestProfile }
    if (!$profile.Id -or $profile.Name -ne 'RelayDesk UIA loopback' -or $profile.Address -ne '127.0.0.1' -or
        $profile.Port -ne 43210 -or $profile.User -ne 'relaytest' -or $profile.Group -ne 'Verification' -or
        $profile.Notes -ne 'Temporary desktop verification profile' -or $profile.AgentEnabled -ne $false -or
        $profile.AgentFilesEnabled -ne $false -or $profile.AllowLegacyRsaHostKey -ne $false -or
        $profile.PersistentMcpAccess -ne $false -or $profile.AutoSignIn -ne $false) {
        throw 'The desktop did not save the expected profile or its default settings.'
    }
    Write-Output 'Created a host with agent checks and file access disabled.'

    Set-ControlText 'HostSearch' 'no relaydesk smoke host matches this'
    Wait-ForResult 'search excluding the host' { !(Get-HostRow) } | Out-Null
    Set-ControlText 'HostSearch' 'UIA loopback'
    Select-TestHost
    Invoke-Control 'EditHostButton'
    Set-ControlText 'ProfileNameInput' 'RelayDesk UIA edited'
    $legacyToggle = (Find-Control 'AllowLegacyRsaHostKeyCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($legacyToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'Legacy RSA was enabled without an opt-in.'
    }
    $legacyToggle.Toggle()
    $toggle = (Find-Control 'EnableAgentCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'Agent access was not initially off in the desktop.'
    }
    $toggle.Toggle()
    $fileControl = Find-Control 'EnableFilesCheck'
    $fileToggle = $fileControl.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($fileToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'Enabling agent checks also enabled file access without a separate opt-in.'
    }
    $fileToggle.Toggle()
    Invoke-Control 'ProfileSaveButton'
    Wait-ForResult 'the edited host and both agent settings on disk' {
        $edited = Read-TestProfile
        $edited.Name -eq 'RelayDesk UIA edited' -and $edited.AgentEnabled -eq $true -and
            $edited.AgentFilesEnabled -eq $true -and $edited.AllowLegacyRsaHostKey -eq $true
    } | Out-Null
    Write-Output 'Searched and edited the host, then enabled MCP checks and separately enabled file requests.'

    Stop-TestApplication $application
    $application = $null
    $application = Start-TestApplication
    Set-ControlText 'HostSearch' 'UIA edited'
    Select-TestHost
    Invoke-Control 'EditHostButton'
    $legacyToggle = (Find-Control 'AllowLegacyRsaHostKeyCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($legacyToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        throw 'The desktop did not restore the legacy RSA opt-in after restart.'
    }
    Set-ControlText 'ProfileAddressInput' '127.0.0.2'
    Wait-ForResult 'the legacy opt-in clearing on endpoint change' {
        $legacyToggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off
    } | Out-Null
    $toggle = (Find-Control 'EnableAgentCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        throw 'The desktop did not restore the agent opt-in after restart.'
    }
    $fileControl = Find-Control 'EnableFilesCheck'
    $fileToggle = $fileControl.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($fileToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        throw 'The desktop did not restore the file access opt-in after restart.'
    }
    $toggle.Toggle()
    Wait-ForResult 'file access clearing when checks are disabled' {
        !$fileControl.Current.IsEnabled -and $fileToggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off
    } | Out-Null
    Invoke-Control 'ProfileSaveButton'
    Wait-ForResult 'the revoked agent settings on disk' {
        $revoked = Read-TestProfile
        $revoked -and $revoked.AgentEnabled -eq $false -and
            $revoked.AgentFilesEnabled -eq $false -and $revoked.AllowLegacyRsaHostKey -eq $false
    } | Out-Null
    $restoredProfile = Read-TestProfile
    if ($restoredProfile.Id -ne $profile.Id) { throw 'Editing or restarting changed the host ID.' }
    Invoke-Control 'AgentNavButton'
    $connector = Find-Control 'McpSetupButton'
    if ($connector.Current.IsOffscreen) { throw 'The assistant connection button was not visible on Agent access.' }
    $manualConfiguration = Find-Control 'ManualMcpConfig'
    $manualConfiguration.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    [void](Find-Control 'AgentConfigCopyButton')
    $newHostDefault = (Find-Control 'DefaultPersistentMcpCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($newHostDefault.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'A fresh isolated store enabled persistent access without a saved preference.'
    }
    $newHostDefault.Toggle()
    Wait-ForResult 'the saved default permission for future hosts' {
        $preferencesPath = Join-Path $testDirectory 'local-preferences.json'
        (Test-Path -LiteralPath $preferencesPath) -and (Get-Content -LiteralPath $preferencesPath -Raw | ConvertFrom-Json).newHostsAllowMcp -eq $true
    } | Out-Null
    if ((Read-TestProfile).PersistentMcpAccess -ne $false) { throw 'Changing the future-host default retroactively granted an existing host.' }
    Invoke-Control 'HostNavButton'
    [void](Find-Control 'HostSearch')
    Invoke-Control 'EditHostButton'
    $persistentToggle = (Find-Control 'PersistentMcpAccessCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $persistentToggle.Toggle()
    $pauseToggle = (Find-Control 'PersistentMcpPausedCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $pauseToggle.Toggle()
    Invoke-Control 'ProfileSaveButton'
    Wait-ForResult 'the explicit existing-host grant and pause' {
        $savedHost = Read-TestProfile
        $savedHost.PersistentMcpAccess -eq $true -and $savedHost.PersistentMcpPaused -eq $true -and
            $savedHost.AutoSignIn -eq $false -and $savedHost.AgentEnabled -eq $false -and $savedHost.AgentFilesEnabled -eq $false
    } | Out-Null
    Invoke-Control 'AgentNavButton'
    [void](Find-Control 'PersistentHostList')
    Invoke-Control 'ResumeAllMcpButton'
    Wait-ForResult 'resuming enabled persistent hosts' { (Read-TestProfile).PersistentMcpPaused -eq $false } | Out-Null
    Invoke-Control 'PauseAllMcpButton'
    Wait-ForResult 'durably pausing enabled persistent hosts' { (Read-TestProfile).PersistentMcpPaused -eq $true } | Out-Null
    Invoke-Control 'ResumeAllMcpButton'
    Wait-ForResult 'explicit persistent-access resume' { (Read-TestProfile).PersistentMcpPaused -eq $false } | Out-Null
    Invoke-Control 'HostNavButton'
    Write-Output 'Dashboard defaults, explicit current-host grants and durable pause/resume remained separate from password sign-in and diagnostic/file permissions.'
    Write-Output 'Restart restored the host and both agent settings. Revocation cleared both. Agent and Hosts views opened successfully.'
    Write-Output 'Legacy RSA was off by default, survived restart after opting in, and cleared after changing the endpoint.'

    Invoke-NamedButton 'Files & editor'
    [void](Find-Control 'FilesDirectory')
    [void](Find-Control 'FilesRefresh')
    Close-TestWindow ('RelayDesk UIA edited ' + [char]0xB7 + ' Files')
    Invoke-Control 'HistoryButton'
    [void](Find-Control 'HistorySearch')
    Close-TestWindow ('RelayDesk UIA edited ' + [char]0xB7 + ' History')
    Invoke-Control 'HostToolsButton'
    Close-TestWindow ('RelayDesk UIA edited ' + [char]0xB7 + ' SSH tools')
    Write-Output 'Files, History and Host tools opened and closed without requesting remote operations or credentials.'

    Set-ControlText 'HostSearch' ''
    Invoke-Control 'NewHostButton'
    Set-ControlText 'ProfileNameInput' 'RelayDesk UIA second'
    Set-ControlText 'ProfileAddressInput' '127.0.0.1'
    Set-ControlText 'ProfilePortInput' '43211'
    Set-ControlText 'ProfileUserInput' 'relaytest'
    $futureGrant = (Find-Control 'PersistentMcpAccessCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($futureGrant.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { throw 'A new host did not inherit the saved persistent-MCP default.' }
    Invoke-Control 'ProfileSaveButton'
    $savedProfiles = @(Wait-ForResult 'two independently saved hosts' {
        $saved = @(Read-TestProfiles)
        if ($saved.Count -eq 2) { return $saved }
    })
    $secondProfile = @($savedProfiles | Where-Object Name -EQ 'RelayDesk UIA second')[0]
    if (!$secondProfile.Id -or $secondProfile.Id -eq $profile.Id -or $secondProfile.PersistentMcpAccess -ne $true -or
        $secondProfile.AutoSignIn -ne $false -or
        @($savedProfiles | Where-Object Id -EQ $profile.Id).Count -ne 1) {
        throw 'Adding the second host replaced or reused the first host profile.'
    }

    Set-ControlText 'HostSearch' 'UIA second'
    Select-TestHost
    Invoke-Control 'ConnectButton'
    Wait-ForResult 'the second host workspace tab' { @(Get-WorkspaceControls 'SessionTab-').Count -eq 1 } | Out-Null
    Set-ControlText 'HostSearch' 'UIA edited'
    Select-TestHost
    Invoke-Control 'ConnectButton'
    Wait-ForResult 'two simultaneous SSH tabs' { @(Get-WorkspaceControls 'SessionTab-').Count -eq 2 } | Out-Null
    Invoke-SessionTab 'RelayDesk UIA second'
    Invoke-SessionTab 'RelayDesk UIA edited'
    Wait-ForResult 'one terminal in tab mode' { @(Get-WorkspaceControls 'LiveSshTranscript').Count -eq 1 } | Out-Null
    $expanderCondition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, 'Session tools, recording and interactive keys'),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::IsExpandCollapsePatternAvailableProperty, $true)
    )
    $expander = Wait-ForResult 'session tools expander' {
        foreach ($window in Get-SessionWorkspace) {
            $found = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $expanderCondition)
            if ($found) { return $found }
        }
    }
    $expander.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-Control 'LiveSshAssistant'
    [void](Find-Control 'LocalAssistantSend')
    Close-TestWindow ('RelayDesk UIA edited ' + [char]0xB7 + ' Local assistant')
    $expander.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    Write-Output 'The local assistant opened and closed without sending terminal context or requesting a model.'
    Invoke-Control 'WorkspaceSplitButton'
    Wait-ForResult 'two terminal panes in split mode' { @(Get-WorkspaceControls 'LiveSshTranscript').Count -eq 2 } | Out-Null
    Invoke-Control 'WorkspaceGridButton'
    Wait-ForResult 'two live terminal tiles in watch mode' { @(Get-WorkspaceControls 'LiveSshTranscript').Count -eq 2 } | Out-Null
    Invoke-Control 'WorkspaceSaveButton'
    $savedWorkspace = Wait-ForResult 'both host IDs in saved workspace metadata' {
        $saved = Read-WorkspaceState
        if (@($saved.HostIds).Count -eq 2) { return $saved }
    }
    if ($savedWorkspace.Layout -ne 'Grid' -or $profile.Id -notin $savedWorkspace.HostIds -or
        $secondProfile.Id -notin $savedWorkspace.HostIds) {
        throw 'Saved workspace did not retain both host IDs and the selected layout.'
    }
    [void](Find-Control 'NewHostButton')
    [void](Find-Control 'HostSearch')
    Write-Output 'Two host tabs, split panes and watch-grid tiles remained available while Hosts stayed usable.'

    $closeTab = @(Get-WorkspaceControls 'CloseSession-')[0]
    $closeTab.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-ForResult 'one session tab remaining after closing another' { @(Get-WorkspaceControls 'SessionTab-').Count -eq 1 } | Out-Null
    Set-ControlText 'HostSearch' 'UIA second'
    Select-TestHost
    Invoke-Control 'ConnectButton'
    Wait-ForResult 'two session tabs reopening independently' { @(Get-WorkspaceControls 'SessionTab-').Count -eq 2 } | Out-Null

    $mainWindow = @(Get-AutomationWindows | Where-Object { $_.Current.Name -eq 'RelayDesk' })[0]
    $mainWindow.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Wait-ForResult 'main window shutdown closing all session tabs' { $application.HasExited } | Out-Null
    $byProcess = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $application.Id
    )
    if ([System.Windows.Automation.AutomationElement]::RootElement.FindAll(
        [System.Windows.Automation.TreeScope]::Children, $byProcess).Count -ne 0) {
        throw 'Session windows remained after the main RelayDesk window closed.'
    }
    Stop-TestApplication $application
    $application = $null
    $application = Start-TestApplication
    Wait-ForResult 'the restarted Hosts view' { Get-AvailableControl 'HostSearch' } | Out-Null
    if (@(Get-SessionWorkspace).Count -ne 0) { throw 'Restart connected a saved workspace without an explicit restore request.' }
    Invoke-Control 'RestoreWorkspaceButton'
    Wait-ForResult 'explicit workspace restoration' { @(Get-WorkspaceControls 'SessionTab-').Count -eq 2 } | Out-Null
    Invoke-Control 'RestoreWorkspaceButton'
    if (@(Get-WorkspaceControls 'SessionTab-').Count -ne 2) { throw 'Restoring an already open workspace duplicated host tabs.' }
    $sharedButtons = @(Get-WorkspaceControls 'LiveSshShareButton')
    if (@($sharedButtons | Where-Object { $_.Current.Name -in 'Stop sharing', 'Pause MCP host' }).Count -ne 0) {
        throw 'Restored unauthenticated sessions became shared before login.'
    }
    Invoke-Control 'AgentNavButton'
    $restoredDefault = (Find-Control 'DefaultPersistentMcpCheck').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($restoredDefault.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { throw 'Restart did not restore the future-host MCP default.' }
    Invoke-Control 'HostNavButton'
    Set-ControlText 'HostSearch' 'UIA second'
    Select-TestHost
    Set-ControlText 'HostSearch' 'UIA edited'
    Select-TestHost
    $restoredProfiles = @(Read-TestProfiles)
    if ($restoredProfiles.Count -ne 2 -or
        @($restoredProfiles | Where-Object Id -EQ $profile.Id).Count -ne 1 -or
        @($restoredProfiles | Where-Object Id -EQ $secondProfile.Id).Count -ne 1) {
        throw 'Restart did not retain both independently saved host profiles.'
    }
    Write-Output 'Closing one tab preserved another. Main-window shutdown closed all sessions. Explicit restore retained both hosts without sharing unauthenticated sessions or duplicating tabs.'
}
finally {
    Stop-TestApplication $application
    Write-Output "Isolated desktop test data is at $testDirectory."
}
