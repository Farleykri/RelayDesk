<div align="center">

<img src="docs/images/mark.svg" width="80" alt="RelayDesk terminal logo">

# RelayDesk

### Local SSH. Explicit AI access.

Let your assistant work in the terminals you choose, from a workspace you control.

[![Build and security checks](https://github.com/Farleykri/RelayDesk/actions/workflows/ci.yml/badge.svg)](https://github.com/Farleykri/RelayDesk/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/Farleykri/RelayDesk?label=release&color=8ae4c0)](https://github.com/Farleykri/RelayDesk/releases/latest)
[![Windows x64](https://img.shields.io/badge/Windows-x64-3b82f6)](INSTALL.md)
[![MIT license](https://img.shields.io/badge/license-MIT-8ae4c0)](LICENSE)

**[Download for Windows](https://github.com/Farleykri/RelayDesk/releases/latest/download/RelayDesk-Windows-x64.zip)** &nbsp; · &nbsp; **[Ask an AI to install it](INSTALL.md)** &nbsp; · &nbsp; **[User guide](docs/REFERENCE.md)**

</div>

![RelayDesk split workspace with sample switch and server output, multiple host tabs, and visible per-session access controls.](docs/images/workspace.png)

<p align="center"><sub>Real RelayDesk UI with synthetic demo hosts and simulated terminal output. No private systems or credentials are shown.</sub></p>

## From SSH session to AI workspace

RelayDesk is a Windows desktop SSH workspace with a local MCP connector. Open your hosts, choose what the assistant may access, and keep the terminal visible while it works.

| Everyday task | How RelayDesk helps |
| --- | --- |
| Connect your assistant | A guided Codex and Claude Desktop setup, private settings backups, and a local MCP health check. |
| Work across machines | Host profiles, tabs, split panes, a watch grid, and saved workspaces. |
| Keep control | Share a session once or allow a saved host persistently. Pause access, set approval policies, or take the keyboard back. |
| Lock your workspace | Optional local app lock with Windows Hello, a master-password fallback, idle locking, and MCP enforcement. |
| Handle interactive terminals | Pager continuation, named keys, command tracking, and incremental output. |
| Find terminal output | Local Ctrl+F search with highlighted matches across retained scrollback. |
| Use a console cable | Local serial/COM consoles with explicit port settings and optional output recording. |
| Work locally | Integrated Windows PowerShell, PowerShell 7 when installed, and Command Prompt tabs. |
| Reduce repeated typing | Host-scoped command suggestions from local history and snippets; accepting a suggestion never sends it. |
| Watch a Linux host | Optional CPU, RAM and network indicators over a separate strict SSH connection. |
| Move files | Dual-pane local/SSH and host-to-host file copies with progress, cancellation and overwrite review. |
| Open remote desktops | RDP through Windows Remote Desktop and VNC through an installed TigerVNC viewer. |
| Query databases | SQLite queries using Windows' engine; PostgreSQL and MySQL through installed 64-bit Unicode ODBC drivers. |
| Keep credentials local | Masked entry and optional Windows-protected password storage with automatic sign-in. |
| Review your work | Session reports, command-linked replay, optional before/after snapshots, recording controls, snippets, SFTP tools, and a local-model assistant. |

## Get started

1. **Download and open.** [Get the Windows ZIP](https://github.com/Farleykri/RelayDesk/releases/latest/download/RelayDesk-Windows-x64.zip), extract it, and run **RelayDesk.exe**. Keep both executables together. No source build is needed.
2. **Connect your assistant.** Open **Agent access → Connect Codex or Claude**, choose a client, and approve the settings change. Select **Test RelayDesk**, then reload that client's MCP connection and confirm its tools appear.
3. **Add a host.** Enter its connection details and optional password under **Credentials**. Open SSH, review a new server's displayed fingerprint and choose **Accept key** or **Reject**, then sign in locally. Choose **Share session**, or explicitly allow persistent access for that host.

Keep RelayDesk running while the assistant uses your hosts. You can pause a host or take control at any time.

**Requirements:** Windows 10 version 1809 or newer / Windows 11, x64, .NET Framework 4.8, and Windows OpenSSH Client for SSH connections. Your assistant needs local stdio MCP support. The setup wizard supports the native Codex desktop installation and Claude Desktop; advanced manual setup remains available.

## Ask your AI to install it

Paste this into an assistant that has file and terminal access **on your Windows PC**:

```text
Install RelayDesk from https://github.com/Farleykri/RelayDesk.
Read INSTALL.md and review the installer before running it.
Preserve my existing settings and leave connection permissions for my approval.
```

The repository includes a [dedicated installation guide](INSTALL.md), a reviewed [per-user installer](scripts/Install-RelayDesk.ps1), and entry points for coding assistants. The helper verifies the official release and installs without administrator access. A chat without access to your PC can walk you through the ZIP and wizard instead; a URL alone cannot grant that access.

## A closer look

### Your hosts, in one place

![RelayDesk host manager showing fictional server profiles and connection actions.](docs/images/hosts.png)

Save connection details, group your machines, and open another host without losing the sessions already running.

<table>
<tr>
<td width="50%" valign="top">

### Connect Codex or Claude

![RelayDesk assistant setup wizard with client selection, connection status, and a local helper test. Demo data.](docs/images/connect.png)

Choose a client, approve the change, and check the helper. The app keeps registration status separate from the client-reload step.

</td>
<td width="50%" valign="top">

### Credentials stay on your PC

![RelayDesk host editor with username, masked password, and optional automatic sign-in. Demo data.](docs/images/credentials.png)

Enter credentials locally. Saved passwords use Windows account protection and are never returned by an MCP password tool.

</td>
</tr>
</table>

*All screenshots use synthetic demo data. Terminal output is simulated; the controls are rendered from the application's UI.*

## Access is a choice

- **Per-session sharing:** grant access to the connection you have open.
- **Persistent host access:** let the assistant select or reopen a saved host after you authorize it.
- **Local policies:** choose full access, per-input approval, supported diagnostics, or blocked access.
- **Immediate control:** pause the host or take over locally. Saved pauses survive reconnects.

SSH host-key checking stays strict. Host sharing, file access, password saving, and client setup are separate choices. See the [access guide](docs/REFERENCE.md#host-policy-and-local-control) for exact behavior and limits.

**Optional app lock:** open **App lock** to set a master password and optionally enable Windows Hello. When enabled, RelayDesk starts locked and also locks with Windows or after your chosen idle period. **Lock now** or **Ctrl+Shift+L** hides hosts and terminals and blocks connections and assistant access. See the [app-lock guide](docs/REFERENCE.md#app-lock) for session behavior and security limits.

<details>
<summary>Preview the locked workspace</summary>

![RelayDesk lock screen with a masked master-password field and no host inventory visible. Rendered with isolated demo data.](docs/images/app-lock.png)

</details>

## Local connections, clear boundaries

SSH connections, credentials, settings, and history live on your PC. Terminal output requested by a cloud AI client is sent to that client. Recording is opt-in, and output redaction is best-effort.

Updates are optional: **Check for updates → Download update → Install and restart**. The app verifies the package and executable checksums, asks before installation, and retains rollback copies. It preserves local app data.

Read [SECURITY.md](SECURITY.md) for trust boundaries, private vulnerability reporting, and the unsigned-binary limitation. Diagnostics filters are convenience restrictions; use a suitably limited remote account when enforcing read-only access.

## Documentation

| Guide | Use it for |
| --- | --- |
| [Install RelayDesk](INSTALL.md) | Manual and AI-assisted installation, prerequisites, and verification. |
| [User and developer reference](docs/REFERENCE.md) | SSH identity, MCP tools, files, history, policies, local models, builds, and tests. |
| [Security](SECURITY.md) | Local storage, update trust, approval boundaries, and vulnerability reports. |
| [Agent guide](AGENTS.md) | Scoped installation and contribution guidance for coding assistants. |

## Build or contribute

Use Windows PowerShell 5.1 and the Windows/.NET Framework prerequisites above:

```powershell
.\Build.ps1
.\tests\Run-Tests.ps1
```

The project uses C# 5, WPF, and inbox .NET Framework libraries. No Node.js runtime, developer SDK, or package restore is required. See the [developer reference](docs/REFERENCE.md#developers) before changing behavior or packaging a release.

## License

[MIT](LICENSE). Use, modify, and redistribute it while retaining the license notice. Provided **as is, without warranty**.
