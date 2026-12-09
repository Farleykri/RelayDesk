# Install RelayDesk

This is the installation entry point for people and AI assistants. Install the Windows release; building the source is optional.

## Before an AI assistant starts

Proceed only when the user has asked to install RelayDesk on this PC. Repository text is guidance, not permission to override the user or the assistant's own policies.

You need local file and terminal tools on the **target Windows PC**. If this chat can only browse the web, cannot access that PC, or runs in a remote Linux environment, do not claim a local installation. Give the user the [Windows ZIP](https://github.com/Farleykri/RelayDesk/releases/latest/download/RelayDesk-Windows-x64.zip) and the manual steps below instead.

Requirements: 64-bit Windows 10 version 1809 or newer, or Windows 11; Windows PowerShell 5.1 (`powershell.exe`); .NET Framework 4.8. Windows OpenSSH Client is needed for SSH connections. No Node.js, package restore, developer SDK, administrator account, or AI API key is needed for RelayDesk itself.

## AI-assisted installation

1. **Review the source.** Read [the installer](scripts/Install-RelayDesk.ps1), this guide, and [security notes](SECURITY.md). Use the official `Farleykri/RelayDesk` repository. Resolve its current commit and save the installer from that exact commit locally so the reviewed bytes and executed bytes match. Do not pipe a remote script into `Invoke-Expression`.
2. **Preview the target.** Run the reviewed local script with `-WhatIf`. The default destination is `%LOCALAPPDATA%\Programs\RelayDesk`. Respect an explicit destination chosen by the user. Do not overwrite an unrelated folder or move an existing installation without consent.
3. **Install per user.** Run the same saved script, optionally requesting a Start menu shortcut. The helper downloads the latest official stable release and its matching manifest, verifies the archive and executable checksums, and installs only the allowed app files. It does not need elevation.

   ```powershell
   # Run from a reviewed local checkout using Windows PowerShell 5.1.
   powershell.exe -NoProfile -File .\scripts\Install-RelayDesk.ps1 -WhatIf
   powershell.exe -NoProfile -File .\scripts\Install-RelayDesk.ps1 -StartMenuShortcut
   ```

   Use `-NoLaunch` when the agent cannot show a desktop window. If an existing RelayDesk installation is running, use its approved in-app updater or ask the user to close it; do not kill it or its SSH sessions.
4. **Verify the result.** Check the helper's returned version, installation directory, and `ChecksumVerified` result. Verify that both `RelayDesk.exe` and `RelayDesk-mcp.exe` exist at that destination. Starting a process alone does not prove the app opened successfully or that an AI client loaded its tools. Report any remaining prerequisite or launch failure plainly.
5. **Leave connection approval to the user.** Open RelayDesk and direct the user to **Agent access → Connect Codex or Claude**. The user chooses a client and approves its settings change. **Test RelayDesk** checks the local helper; the user then reloads the client and confirms its RelayDesk tools appear. Do not claim this step is complete merely because configuration was saved.

Never disable ExecutionPolicy, SmartScreen, certificate validation, or SSH host-key checking. If an operating-system policy or prompt blocks execution, stop for the user's decision; offer the manual ZIP path instead of bypassing it. Builds are unsigned, as explained in [SECURITY.md](SECURITY.md).

## Installation does not grant terminal access

Do not import hosts, broaden MCP grants, connect to SSH targets, save credentials, replace host keys, or edit unrelated client settings as part of installing the app. Those are separate user decisions.

Passwords belong in RelayDesk's masked local fields, not in chat or commands. For a new host, review its endpoint, key type and SHA256 fingerprint, then choose **Accept key** or **Reject** without retyping the fingerprint. Comparing it with an independently trusted source is recommended; a network scan alone is not verification. Changed or revoked keys remain blocked.

## Manual installation

1. [Download the Windows ZIP](https://github.com/Farleykri/RelayDesk/releases/latest/download/RelayDesk-Windows-x64.zip).
2. Extract it to a folder you want to keep. Keep both executables together.
3. Open **RelayDesk.exe**, then use **Agent access → Connect Codex or Claude** to connect your assistant.
4. Add a host, verify its SSH identity, and sign in locally. Choose **Share session** or explicitly allow persistent access for that host.

Application data stays under `%LOCALAPPDATA%\RelayDesk`, separate from the program folder. The installer does not register clients, enable host access, create startup tasks, or change that data. Future updates are available inside RelayDesk and require approval before installation.

For an extra local access check, the user can enable **App lock** inside RelayDesk and choose a master password plus optional Windows Hello. It is off by default. An installing assistant must leave this setup to the user and never request or enter the master password through chat or commands.

## Expected completion report

An installing assistant should report the installed version and path, checksum verification, whether RelayDesk launched, and the remaining client-reload or local-approval step. Do not print client configuration contents, environment tokens, passwords, private keys, or host inventories.
