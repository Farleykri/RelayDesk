# RelayDesk reference

RelayDesk keeps SSH terminals on your Windows PC and lets you choose which hosts or live sessions your AI assistant can access.

## Quickstart

1. [Download RelayDesk for Windows (ZIP)](https://github.com/Farleykri/RelayDesk/releases/latest/download/RelayDesk-Windows-x64.zip).
2. Extract the ZIP into a folder you want to keep, then open **RelayDesk.exe**. Keep **RelayDesk.exe** and **RelayDesk-mcp.exe** together.
3. Choose **+ New host**. Enter a name and hostname or IP address. Under **Credentials**, enter your SSH username and optional password, then choose **Save host**. A password is saved encrypted on this PC; entering one enables automatic sign-in, which you can uncheck.
4. Select the host and choose **Open SSH**. For a new server, choose **Verify SSH identity**, review the displayed host, key type and SHA256 fingerprint, then choose **Accept key** or **Reject**. Accepting saves the selected key and continues the connection; retyping the fingerprint is not required. If needed, sign in using the masked password field.
5. Open **Agent access → Connect Codex or Claude**, choose your client, and select **Connect**. Review and approve the settings change. Use **Test RelayDesk** to check the local helper, then reload your client's MCP connection or restart the client when convenient. Confirm that RelayDesk tools appear there.
6. After signing in, choose **Share session** to let the assistant use this connection. For ongoing access, enable **Allow persistent local MCP access to this host** in **Edit host**. You can pause access or take control at any time.

Keep RelayDesk running while your assistant uses a host. You can add more hosts and open them in tabs, split panes, or a watch grid.

**Requirements:** 64-bit Windows 10 version 1809 or newer, .NET Framework 4.8, and the Windows **OpenSSH Client** optional feature. Your AI client must support local stdio MCP servers. RelayDesk connects directly to your SSH hosts and stores passwords and settings locally; output requested by a cloud AI client is sent to that client.

## Updates

Choose **Check for updates** in the app, then **Download update**. RelayDesk verifies the official GitHub release package and both executable checksums. **Install and restart** asks for your permission before closing SSH sessions and replacing app files. Local hosts, passwords and history stay in place, and rollback copies are retained. There are no silent installs or startup update checks. Isolated `--data-dir` instances do not install updates. See [SECURITY.md](../SECURITY.md) for the release trust model and unsigned-binary limitation.

## Sessions and access

Persistent permission lets the assistant open that saved host while RelayDesk is running, without requiring a new **Share session** click after every login. The terminal becomes available after authentication under the host's command policy. Hosts without this grant require **Share session** for each connection.

**Pause MCP host** or **Take control** durably pauses a persistent host, including future agent-open requests. Use **Resume MCP** or clear the host's pause setting to resume. For manual-only sessions, **Stop sharing** revokes that session's access. Closing a session disconnects it; **Reconnect** starts a new SSH connection and does not bypass authentication or a saved pause.

Return to **Hosts** to add or open more hosts while the workspace stays open. Use **Tabs**, **Split**, or **Watch grid** to arrange their actual live terminals. Drag tabs to reorder them, and use a tab's close button to disconnect only that session. Badges distinguish private, shared, and agent-active sessions. Closing the main RelayDesk window closes all SSH sessions.

**Save workspace** keeps the open host IDs and layout locally. **Restore workspace** on the Hosts page reconnects saved hosts only when you request it. Starting the app does not automatically restore those tabs. An authorized MCP client can separately request a persistent host connection while RelayDesk is running. Persistent grants apply after successful login; restored manual-only sessions remain private until shared.

**Agent access → Allow persistent MCP access by default for hosts I add** controls the default for newly created or imported direct-SSH hosts. Existing hosts keep their saved grants until edited; a future-host default is not a retroactive grant. The same page lists host access states and provides **Pause all MCP hosts** and **Resume enabled hosts**. These controls do not enable the separate fixed diagnostic or approved-file permissions.

## App lock

App lock is optional and off by default. Open **App lock** in the sidebar, enable **Require an unlock when RelayDesk opens**, and enter a master password of at least 12 characters twice. Keep this password safe; there is no password-recovery override. Windows Hello is an optional additional unlock method, using the Windows PIN or biometric prompt when available. Confirming it uses the operating system's own dialog. The master password remains available when Hello is unavailable, and is required to change or disable the lock.

Choose an idle interval or **Never**, and optionally **Disconnect RelayDesk SSH sessions when locking**. Use **Lock now** or **Ctrl+Shift+L** to lock immediately. Windows session lock, logoff, and console/remote disconnection also lock RelayDesk. Unlocking happens locally; MCP has no unlock or password-entry tool.

While locked, RelayDesk hides its host inventory and terminal windows, closes sensitive tools, clears manually unlocked credential caches, stops managed tunnels and file transfers, and blocks saved-password use and new connections. All MCP tools that access hosts, sessions, files, or diagnostics are blocked, including the separate helper's direct diagnostic paths. MCP initialization and tool discovery still work. Pending approvals, authentication results, and command results cannot revive after a lock/unlock cycle.

By default, integrated SSH connections stay connected behind the lock. Agent sharing is revoked, and old session/request IDs are not restored. After unlocking, share a session again or let an already authorized persistent host open a fresh access request. Selecting disconnect closes the integrated transports; it cannot recall commands already sent to a remote machine. External PuTTY, Windows Terminal, and other programs are managed separately and cannot be hidden or disconnected by RelayDesk's lock.

App-lock settings are Windows-account protected. The master password is checked using a salted, deliberately slow verifier; the password itself is not stored. Incorrect attempts are throttled across restarts. Invalid or externally changed settings fail closed. This is an application access barrier for an unlocked desktop, not independent encryption of the host inventory or protection against software running as your Windows user or an administrator. Existing SSH credentials continue to use Windows account protection. See [SECURITY.md](../SECURITY.md).

## SSH identity verification

Before a direct OpenSSH tab connects, RelayDesk checks for a saved SSH identity. An unfamiliar host pauses at a visible **Verify SSH identity** banner above the terminal. Choose its verification button; the dialog scans the configured host automatically and displays the endpoint, key type and SHA256 fingerprint. **Accept key** explicitly saves the selected key in Windows OpenSSH `known_hosts` and continues the connection. **Reject** leaves it paused without saving trust. No fingerprint retyping is required. A scan alone does not authenticate the server; comparing the displayed fingerprint with a trusted source is recommended before first-use acceptance. Existing conflicting or revoked identities are never replaced. Strict host-key checking stays enabled. **Session tools → Verify host key** and **Host tools → Host identity** remain available; jump-host routes use the existing strict OpenSSH verification path and administration tools. RelayDesk saves profile details and optional identity file paths in `%LOCALAPPDATA%\RelayDesk\profiles.json`. Passwords remain local.

If OpenSSH reports `no matching host key type found` and the server only offers `ssh-rsa`, open **Edit host** and enable **Allow legacy ssh-rsa host key for SSH and SFTP tabs**. This appends RSA/SHA-1 as a fallback for that profile's interactive OpenSSH tabs. OpenSSH still verifies the server fingerprint. Switch Engine 32.5 and newer can use an RSA/SHA-2 host key algorithm.

## Host policy and local control

Under **Edit host → Advanced SSH and sharing**, choose a device type, sharing duration, and command mode:

| Mode | Agent input |
| --- | --- |
| `full` | Commands and interactive input on the explicitly shared session. |
| `approve` | Input requires an expiring, one-time local approval. Recognized pager continuation and interruption remain available. |
| `diagnostics` | Only the supported device-specific diagnostic command forms, with limited pager and interruption controls. General interactive typing is blocked. |
| `blocked` | The terminal cannot be shared for agent input. |

A sharing duration of `0` lasts until you stop sharing; a positive duration expires automatically and pauses a persistent grant. Changing a saved host's endpoint or command policy invalidates its existing share. Persistent permission and pause are rechecked before agent input, so an old session ID does not bypass revocation. Device command filters are convenience restrictions, not a general read-only security boundary for arbitrary shells. Use the remote account's actual privileges when read-only enforcement is required.

The colored terminal supports cursor addressing, alternate screens, scrolling regions, and 16/256/truecolor output. Select text to copy it, and use **Ctrl+mouse wheel** to change the font size. The expandable **Session tools, recording and interactive keys** panel provides takeover, reconnect, history, files, snapshots, snippets, and named terminal keys. Password-field entry remains local; MCP input tools refuse recognized password prompts.

**Ctrl+F** opens terminal search. Search retained scrollback, move to the next or previous match, and optionally match case. Matches are highlighted and brought into view; search stays local and sends no input to the device. Output that has already fallen out of retained scrollback cannot be searched. The terminal context menu also provides search.

**Serial / COM console** in the sidebar opens a local console without connecting. Choose the COM port, baud rate, data bits, parity, stop bits and flow control, then connect explicitly. DTR and RTS start disabled. Each console has its own connection and can be disconnected or closed independently; app lock closes serial consoles and releases their ports. These consoles are controlled locally and are not shared with MCP agents. Output recording uses the saved new-session default and can be toggled in the console; typed input is not separately logged. Recorded output is available through History and replay, and may include anything the connected device echoes.

**Local terminal** opens a shell chooser for Windows PowerShell, installed PowerShell 7, or Command Prompt. These are integrated tabs in the same split/grid workspace. Saved workspaces retain shell types and counts; restoring starts fresh processes and does not replay commands. PowerShell starts without profiles and Command Prompt disables AutoRun. Local tabs support search, history and optional output recording. They have no MCP access. Closing a tab or locking RelayDesk stops its shell process tree; unlocking does not restart it.

The SSH command field suggests matching commands from that host's local history and snippets. Use arrows to select and Tab or a click to fill the field; sending remains a separate action. Suggestions are hidden during password entry and pending agent input. **Live Linux metrics** is off by default. When enabled, CPU, memory and network rates refresh every 10 seconds through a separate strict SSH connection. It requires Linux `/proc` counters and working key or ssh-agent authentication. Password-only, PuTTY and jump-host sessions are not supported by this sampler; failed or unavailable sampling stops with a visible message. Sampling stops on lock, reconnect or host identity changes.

## Local toolkit

**File transfers** opens two disconnected panes. Each can browse the local PC or a saved direct SSH host; choose a location and refresh explicitly. Select one regular file and copy left or right. Existing destinations require confirmation, and changes detected after confirmation stop the copy. Progress and cancellation are available. Copies are limited to 1 GiB per file; recursive folders, links and network/device paths are not supported. Host-to-host copies stage through a private temporary directory on this PC, which is removed when the operation finishes. Cancellation cannot undo a copy that has already committed. The existing host Files editor remains available.

**Remote desktop** launches Windows Remote Desktop (`mstsc.exe`) for RDP or an installed TigerVNC `vncviewer.exe` for VNC. Enter a hostname/IP address and port, then connect. Authentication and certificate checks remain in the native viewer; no password is passed on its command line. These are separate application windows, outside RelayDesk's lock and disconnect controls.

**Databases** supports existing SQLite files directly through Windows' SQLite engine. PostgreSQL and MySQL require their matching 64-bit Unicode ODBC drivers; the window links to the official installers and does not install them automatically. Server connections require TLS certificate and hostname verification. An optional CA file supports private certificate authorities. Connection details and passwords are not saved.

Choose **Browse schema** to list tables/views or **Run SQL** to execute one statement. Queries default to read-only mode. Server queries use read-only transactions; SQLite also opens its file read-only and checks the prepared statement. Database permissions remain the security boundary: functions on a privileged server can have side effects even in a read-only transaction. **Allow changes** requires confirmation of the exact SQL each time; successful changes commit automatically. Transaction/session control, comments, dollar quotes and backslash escapes are not supported by this single-statement editor. Use doubled apostrophes inside SQL strings.

Results are capped at 1,000 rows, 128 columns, 4 KiB per cell and four million result characters; binary cells are shown as placeholders. Login timeout is 15 seconds and query timeout is 30 seconds, subject to the ODBC driver's support. Cancel requests stop output processing and request driver cancellation; closing/locking clears the window and cancels pending work. Cancellation can race with a committed change, so inspect the database before retrying. Database, local shell and remote desktop features are local-only and expose no new MCP tools.

## AI client setup and tool reference

Open **Agent access → Connect Codex or Claude** for guided setup with **Codex** or **Claude Desktop**. **Check status** reads the selected client's saved registration. **Connect** or **Update connection** asks for your approval before saving, keeps a backup of an existing settings file, and preserves other settings and MCP entries. Host permissions and automatic password sign-in remain separate choices. Client setup is disabled for isolated `--data-dir` instances; configure clients from RelayDesk's normal workspace.

**Test RelayDesk** initializes the bundled helper and lists its tools without sending SSH commands. A saved registration and a passing local test are separate from the client loading RelayDesk: reload the client's MCP connection or restart it when convenient, then confirm its RelayDesk tools appear. The wizard leaves that restart to you.

For manual setup, expand **Advanced: manual setup** in the wizard and choose **Copy configuration snippet**. Merge the Codex TOML snippet into `config.toml`, or the Claude Desktop JSON snippet into `claude_desktop_config.json`, while keeping the other settings and MCP entries. **Advanced: manual MCP configuration** on the Agent access page remains available for other clients; follow their instructions for the accepted format and paste location. The stdio server command is the absolute path to **RelayDesk-mcp.exe** in your extracted folder, with no arguments for the normal store.

MCP clients use different configuration formats; choose stdio transport and leave server arguments empty for the normal store. If you run the desktop with `--data-dir`, pass the same `--data-dir` and absolute path to the MCP helper. The MCP server exposes 17 tools. The RelayDesk desktop app must remain running for approved-host discovery and terminal access; there is no hosted relay or always-on cloud broker.

| Tool | Purpose |
| --- | --- |
| `list_mcp_hosts` | Discover saved hosts with persistent MCP permission and their connection states. Does not open a connection. |
| `open_mcp_host` | Open or reuse one approved saved host, returning its state and a session ID when ready. |
| `list_shared_ssh_sessions` | Discover current manually shared or persistent-authorized terminal session IDs. |
| `get_shared_ssh_state` | Inspect the rendered screen, prompt, policy, expiry, and active request. |
| `read_shared_ssh_output` | Read bounded incremental ANSI output using a character cursor. |
| `start_shared_ssh_command` | Start one command and return its request ID after any required approval. |
| `get_shared_ssh_command` | Poll that request's state and captured output. |
| `send_shared_ssh_key` | Send a named key, including Enter, Tab, arrows, Escape, Ctrl+C, and pager quit. |
| `send_shared_ssh_text` | Type printable text, optionally followed by Enter. |
| `cancel_shared_ssh_command` | Request Ctrl+C and end the current agent capture. |
| `run_shared_ssh_command` | Run a command using the bounded synchronous compatibility workflow. |
| `continue_shared_ssh_output` | Send exactly one Space at a recognized pager and capture the next page. |
| `list_hosts` | List saved hosts separately enabled for fixed diagnostics. |
| `check_ssh_port` | Test one enabled host's configured TCP port. |
| `linux_health` | Read fixed numeric Linux health metrics using verified key authentication. |
| `read_text_file` | Request local approval for one exact remote UTF-8 file read. |
| `write_text_file` | Request local approval for one exact remote UTF-8 file write. |

For a persistent host, first call `list_mcp_hosts`, then `open_mcp_host` using the returned host ID. States include `connecting`, `login_required`, `ready`, `paused`, `authentication_failed`, and `unavailable`. A `login_required` response means authentication must be completed locally, not by sending credentials through MCP. Repeated open requests reuse an eligible existing terminal rather than opening duplicate tabs. A paused host stays paused until the user resumes it.

For long commands, inspect the ready session, call `start_shared_ssh_command` once, and poll its `requestId` and output cursor. Inspect the current screen before responding to a pager or confirmation. Use the same `sessionId` throughout; pausing one host leaves others available. Cancellation interrupts input processing but does not undo remote changes.

`run_shared_ssh_command` waits up to 25 seconds. If it returns a still-running request ID, continue polling rather than repeating the command. Captures are bounded to 256 Ki characters; incremental output reads report history truncation. Command tools accept one printable ASCII line up to 512 characters, and interactive text accepts up to 1024. Completion means the recognized prompt returned, not that a switch command supplied a POSIX exit status.

Use an MCP call timeout of at least 40 seconds for terminal operations and 75 seconds for approved file requests. In Codex, `tool_timeout_sec = 90` can be set in the existing `[mcp_servers.relaydesk]` block. After replacing the executables, restart RelayDesk and reload the MCP connection so the client discovers the updated tool catalog. A disconnect or timeout can leave the remote outcome unknown; inspect before retrying.

## Host checks and file requests

In **Edit host**, enable **Allow local MCP checks for this host** to allow the existing TCP and fixed Linux health checks. Agent file access is separate and uses strict OpenSSH host-key verification and public-key authentication. These settings are independent of sharing a live SSH session.


1. On a direct OpenSSH profile with an SSH username, open **Edit host**, enable **Allow file read and write requests**, and save.
2. Ask the agent to read or write a specific absolute file path. A prompt on your Windows desktop identifies the operation, target, and path. For writes, review the full proposed text and its byte count in the prompt.
3. Approve once or deny. Closing the prompt or letting it expire denies that request. A new file operation requires a new approval.

File requests use SFTP with UTF-8 text up to 64 KiB. Supply an absolute, canonical Linux path to a regular file. RelayDesk checks path components for symbolic links. Atomic creation uses the OpenSSH hard-link extension and atomic replacement uses the OpenSSH POSIX rename extension. File writes use the authenticated account's existing filesystem permissions. Replacement preserves basic Unix permissions, owner, and group. Extended attributes, ACLs, and existing hard links may differ after replacement.

The desktop **Files** browser is a separate user-driven workflow. It lists directories, downloads or uploads binary files up to 1 GiB, and edits UTF-8 files up to 4 MiB. Text saves show a diff, check for remote changes, keep an encrypted local backup, and verify the replacement. Symbolic links are shown but not followed. These operations use verified host keys and an OpenSSH key or SSH-agent authentication. Password-only hosts can use **Open interactive SFTP** and authenticate locally; the integrated browser does not reuse a password from the live terminal.

## History, replay, snippets, and configuration snapshots

Open **History** from Hosts or **History & replay** inside a session to search local audit records, inspect command results and approvals, and manage snippets and snapshots. Commands saved as snippets are placed in the command field for review; selecting one does not run it.

Select a command or result in **Audit**, then choose **Replay selected command** (or double-click it) to jump to its recorded output. New commands, approvals, output and results share a request ID. Earlier terminal output appears as context; commands with no recorded output are labeled accordingly. Older records use an explicitly approximate timestamp association. **Full session** restores the complete retained timeline.

**Export session report** saves a readable plaintext report of the selected session's retained commands, timestamps, approvals, results, recording changes and recorded output. Export does not run any commands. Terminal control sequences are removed; review the report for secrets before sharing. Recording gaps and missing history cannot be reconstructed. A `dispatching` event precedes the SSH write; `sent` confirms the local write, and `complete` means the recognized prompt returned, not that the remote command supplied a successful exit status. Sessions larger than 50,000 retained events or 32 MiB of text are refused rather than silently exported incompletely.

Output recording is off by default. In **History > Settings**, enable **Record new sessions automatically** and choose **Save settings** to record each new SSH session, or disable it to start new sessions without recording. Changing the default leaves open sessions unchanged. **Record output locally** turns recording on or off for an individual session, and that choice is preserved when reconnecting within the same tab. Replay uses the colored terminal renderer and a timeline. Password-field input is excluded, but secrets printed by the remote device can still appear in output. Configure redaction rules under history settings. Audit JSONL records are readable local files after redaction; snippets, configuration snapshots, credentials, and redaction settings use Windows account protection through DPAPI.

**Require working recording for agent input** is a separate opt-in setting under **History > Settings**. Each agent input checks the current setting, requires the session's recording toggle to be on, and writes its audit event before sending input. A recording failure or dropped incoming output pauses further agent input. After fixing the problem, choose **Retry recording** in the terminal to verify storage and resume; no command is retried automatically. Inspection and local control remain available. Already-sent remote commands cannot be undone by this setting. Direct agent file tools and the separate Linux diagnostic tool are unavailable while required recording is enabled because they do not have a recorded terminal session.

**Config snapshot** runs a command you choose on a shared terminal and collects its paged output. Incomplete or truncated captures are not saved as complete snapshots. Compare retained snapshots from History before and after a change. Snapshots are observations and comparisons; they do not automatically change or restore the remote configuration.

To automate that comparison, open **Edit host > Advanced**, enable **Capture configuration before and after approved agent commands**, and set the host's read-only configuration command. Every complete agent command then asks for one local approval showing the before command, requested command and after command. RelayDesk captures and saves the complete baseline before sending the requested command, waits for its prompt, captures again, and opens a local comparison. The saved pair remains in **History > Snapshots**. The option is off by default and preserves the host's diagnostic restrictions.

An incomplete before capture prevents the requested command. A failed after capture preserves the command's result and reports an incomplete comparison. Captures are bounded to 25 seconds per capture, 1,000 pages and 2 MiB; the requested command must still be sent before its approval expires. If it pauses for confirmation or paging, RelayDesk reports the comparison as incomplete and sends no after command into that prompt. Take control locally to finish it. General interactive agent input and direct agent file writes are disabled on snapshot-enabled hosts; pager continuation and cancellation remain available. Manual **Config snapshot** remains a single capture.

History retention is configurable. **Apply retention now** requires confirmation and removes eligible old audit files; merely saving a retention setting does not delete existing history. Snapshots and snippets are retained separately.

## Keys, credentials, jump hosts, and tunnels

**Keys & tunnels** on Hosts, or **Host tools** in a session, provides encrypted OpenSSH key generation and selection, fingerprints, SSH-agent unlock/lock controls, a local DPAPI credential vault, and saved tunnel controls. Manual vault unlock is explicit. A saved password can be filled into the masked terminal field locally. Copying an unlocked value explicitly places it on the Windows clipboard.

For optional automatic password sign-in, enter a successful SSH login password locally with **Remember this SSH password locally and use it for future sign-ins** checked. The password is linked to that host and saved with Windows account protection only after a recognized successful login. Alternatively, link a password in Host tools and explicitly enable its automatic-sign-in option. This opt-in is separate from persistent MCP permission: allowing an agent to open a host does not authorize saving or using a password. Automatic sign-in is attempted only for a recognized initial SSH password prompt, not sudo, OTP, passphrase, or other application prompts. MCP tools do not expose the local password vault or password-entry fields. Disable the host's automatic-sign-in setting to stop future automatic use.

**New host** and **Edit host** also provide a **Credentials** section with a username and optional masked password. Entering a password enables automatic sign-in; uncheck that option to store it for manual use only. The password is encrypted locally only when you save a valid host. A blank password keeps an existing linked credential and its setting, and saved passwords are never filled back into the editor. Changing the server, port, username or jump host clears the old credential link and persistent access grant; you may enter a new password for the edited identity.

Save a **ProxyJump** host and local, remote, or dynamic forwarding rules in the host's advanced settings. Tunnels start only through the tunnel controls and use verified host keys and key or SSH-agent authentication. Local (`L`) and dynamic (`D`) listeners bind to loopback. Remote (`R`) rules request a loopback listener on the SSH server, but that server's `GatewayPorts` policy controls the actual binding and may expose it to other machines. Review the remote-forward confirmation before starting one. A started process is not by itself proof that a remote service or forwarding route is healthy; refresh its status and check the intended service.

**Import SSH** previews literal OpenSSH host entries before saving them with agent checks disabled. Unsupported command-bearing configuration is refused rather than executed. PuTTY import remains available; live shared terminals require direct OpenSSH profiles.

## Optional local assistant and data location

**Local assistant** can explain selected output, summarize a session, or suggest a diagnostic command. Start an OpenAI-compatible model service on this PC, enter its loopback `/v1` URL, select a loaded model, review the context, and choose **Send context locally**. The app accepts loopback endpoints only, disables proxy use and redirects, and sends no terminal text merely by opening the window or listing models. Context is limited to 32768 characters. Suggestions are displayed for review and are never executed automatically.

RelayDesk opens SSH connections directly from this PC. Policy checks, credentials, workspace metadata, history, and the named-pipe MCP endpoint stay on the PC. Application data lives under `%LOCALAPPDATA%\RelayDesk`; `--data-dir <absolute path>` selects an isolated store for testing. DPAPI data belongs to its Windows account and store context, so copying an encrypted store is not a portable credential export.

Using RelayDesk through ChatGPT still sends the requested tool output to ChatGPT. The optional loopback model provides a local-inference workflow, subject to the model service's own configuration. RelayDesk does not require a hosted relay, cloud account, or cloud synchronization service.

## Developers

### Build from source

Use 64-bit Windows PowerShell 5.1 with .NET Framework 4.8. Clone or download the source repository, open PowerShell in its folder, then build and start the desktop. No Node.js, Python, browser runtime, or package restore is required.

```powershell
.\Build.ps1
.\release\RelayDesk.exe
```

The build uses the inbox .NET Framework C# compiler with C# 5 and warnings treated as errors, and writes both executables into `release`. Generated binaries and local application data are not part of the source checkout. If PowerShell blocks a downloaded script, review the file and your local execution policy before running it. Building does not connect to any SSH hosts.

### Test

The application source is in `src`; `tests` contains isolated terminal, desktop, MCP, session-control, SSH-tool, history, assistant, updater, and file-workflow checks. Building to a separate folder avoids replacing a running application:

```powershell
$build = Join-Path $env:TEMP ('RelayDesk-build-' + [Guid]::NewGuid().ToString('N'))
.\Build.ps1 -OutputDirectory $build
.\tests\Test-TerminalScreen.ps1
.\tests\Test-PersistentHostAccess.ps1
.\tests\Test-ProfileCredentials.ps1
.\tests\Test-HostIdentityPreflight.ps1
.\tests\Test-Mcp.ps1 -Executable (Join-Path $build 'RelayDesk-mcp.exe')
```

Tests create isolated stores under the system temporary directory. Set `RELAYDESK_TEST_ROOT` to an absolute directory to put their per-run folders elsewhere, for example on a dedicated scratch drive. They do not use your normal RelayDesk profiles or saved passwords. Some fixtures retain their isolated files and print their location for inspection. Tests that accept `-Executable` default to the checkout's `release` folder; build first or pass the binary you intend to check. Run `Test-Desktop.ps1 -Executable (Join-Path $build 'RelayDesk.exe')` separately in an interactive desktop: it opens and operates test windows. `Test-AgentFiles.ps1 -Approval` is an optional manual approval exercise; the normal automated invocation omits that switch.

Isolated fixtures do not establish authentication or compatibility with every real switch, SFTP server, tunnel destination, or local model. Keep existing profiles and backups when upgrading. Restarting the app closes its live SSH sessions. Persistent grants survive restart, but connections still require host-key verification and successful authentication; manual-only sessions must be shared again.

### Package a release

Run `.\Package.ps1` after building both binaries. It creates `artifacts\RelayDesk-Windows-x64.zip` and `artifacts\RelayDesk-update.json`; attach both to a stable GitHub release tagged with the matching `vMAJOR.MINOR.PATCH` version. Packaging includes only the two binaries, README and MIT license. Existing artifacts are never overwritten.

## License

[MIT](../LICENSE). You may use, modify and redistribute RelayDesk, including commercially, while retaining the license notice. The software is provided without warranty.
