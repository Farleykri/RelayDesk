# Security

RelayDesk is provided as is under the MIT license, without warranty. Security checks reduce risk; they do not establish that the application is free of vulnerabilities.

## Reporting a vulnerability

Use [GitHub private vulnerability reporting](https://github.com/Farleykri/RelayDesk/security/advisories/new). Please include the affected version and a minimal reproduction using synthetic hosts and credentials. Do not post passwords, private keys, transcripts, host inventories or personal configuration in a public issue.

## Trust boundaries

- The Windows user account is the local security boundary. DPAPI protects saved credentials for that account. It does not protect them from malicious software running as the same account, or from an administrator who controls the machine.
- The local MCP transport uses Windows named pipes scoped to the account and data directory. Host grants, pause, policy, expiry and connection identity are checked before agent input. A local MCP client you authorize can receive terminal output and perform permitted remote actions.
- SSH host-key verification remains strict. First-use enrollment requires an explicit local **Accept key** click after the endpoint, key type and SHA256 fingerprint are displayed; scanning or selecting a key never grants trust. Retyping the fingerprint is not required. This is trust on first use: independently comparing the displayed fingerprint is recommended. Changed or revoked identities are never replaced by this flow.
- Diagnostic command filters are convenience restrictions, not a substitute for a remote account with limited privileges. An authorized terminal may have administrative access.
- Recording is opt-in. Remote output may contain secrets. Audit records are readable local JSON after best-effort redaction; review exports before sharing them. Never commit application data or private keys, including encrypted vault records.
- Required recording is also opt-in. It checks and records agent input before dispatch, blocks further input after recording fails, and requires a local successful retry before resuming. It cannot retract input already sent or guarantee remote command success. Automatic before/after snapshots use a locally configured command disclosed in each approval; users must choose a command that only reads configuration. Snapshots compare observations and do not provide rollback.
- Local shell tabs, database queries, remote desktop launches and dual-pane copies do not grant MCP access. Local shells run with the Windows user's privileges; their process trees stop on app lock. Native RDP/VNC viewers remain outside RelayDesk's window controls. Database read-only mode is a convenience guard backed by database transactions, not a substitute for a restricted database account; privileged SQL functions may have external side effects. PostgreSQL/MySQL require certificate and hostname-verified TLS. Passwords are not persisted. ODBC timeout/cancellation depends on the installed driver and cannot undo committed changes.
- Optional Linux metrics use a separate strict, key-authenticated SSH connection to the selected direct host, with a fixed bounded `/proc` query. Suggestions only fill the input field. Host-to-host file copies use a private local staging directory and retain strict SFTP identity checks and explicit overwrite review.
- The local-model assistant accepts loopback endpoints only. Updates contact the fixed GitHub repository only after you request a check/download. Terminal output sent through MCP is subject to the MCP client's data handling.

## Optional app lock

App lock is disabled until the user enables it locally. Enabled workspaces start locked; manual lock, configured inactivity, and Windows session-lock/disconnect events revoke access. Enforcement covers the desktop, saved-password retrieval, integrated and external connection launchers, shared-session broker, and all host-bearing MCP tools, including direct diagnostic and file paths. Protocol initialization and tool discovery remain available. Unlock is local only. Revoked request/session identities and stale authentication results cannot be reused after unlocking.

The local master-password verifier uses PBKDF2-HMAC-SHA256 with 600,000 iterations, a random 32-byte salt, fixed-time comparison, and persisted retry throttling. Configuration is size-bounded, validated, atomically saved with a private ACL, and DPAPI-protected for the Windows account. Windows Hello is optional and uses the operating system's HWND-bound verification interface; canceled or unavailable authentication does not unlock. A master password is required as fallback and to change or disable the feature.

This remains an application barrier. It does not introduce master-password encryption of existing profiles or SSH credentials. A process running as the Windows user, an older helper copy, or an administrator can access or alter account-owned data outside this app's controls. External terminal applications are outside RelayDesk's window/disconnect controls. Locking can stop further local input and suppress results; it cannot undo remote commands or writes already sent. Keep the Windows account and device secure.

## Client connection setup

The Codex/Claude Desktop wizard reads settings only when you request a check or connection. Saving a registration requires explicit confirmation. It changes only the RelayDesk entry, preserves other settings, keeps private backups, and refuses malformed or concurrently changed configuration. Codex registration uses the official native desktop CLI through a private staged configuration; unsupported installations retain manual setup as a fallback.

Client settings and their backups can contain the client's own tokens. Keep those files private and out of this repository. The helper test performs MCP initialization and tool discovery against an isolated store; it does not open SSH or grant host access. Registration saved and helper healthy do not prove the client has loaded the connection: reload the client and confirm the tools appear.

## Updates

Updates are optional. Download and install are separate actions; installation requires a default-No confirmation and closes active SSH sessions. The updater accepts stable releases from this repository, validates package and executable SHA256 hashes, rejects unexpected archive paths/files, and keeps rollback copies. It does not elevate privileges or modify hosts, passwords or history.

The release manifest and package are authenticated by GitHub HTTPS and the repository's release permissions. The binaries are not independently code-signed. Checksums detect corruption and mismatched files; compromise of the GitHub publishing account remains a trust risk. Repository maintainers should protect release access with strong account authentication.

## Supported versions

Security fixes target the newest stable release. Build from reviewed source if you need to inspect or modify the application. See the README for isolated test commands and update limitations.
