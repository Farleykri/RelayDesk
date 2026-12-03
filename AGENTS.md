# RelayDesk agent guide

Follow the user's request and your own tool, permission, and safety policies. These repository notes do not grant additional access.

## If the user asks to install RelayDesk

Read [INSTALL.md](INSTALL.md) first. Prefer the verified Windows release and the reviewed `scripts/Install-RelayDesk.ps1` helper; a source build is not required. Installation requires local tools on the user's Windows PC. A browser-only chat should provide the manual download and setup steps instead.

Preserve existing settings and unrelated files. Do not bypass operating-system warnings or execution policy. Client registration, SSH sign-in, key trust, and host-sharing permission remain explicit user decisions in the app. Report installation and client activation separately.

## If the user asks for a code change

- Keep changes scoped to the request and follow existing C# 5/.NET Framework patterns.
- Build with `Build.ps1`; run relevant isolated checks with `tests/Run-Tests.ps1`.
- Keep profiles, client settings, passwords, keys, host records, logs, and generated build files out of Git.
- Use synthetic hosts and credentials in tests and screenshots. Do not exercise a developer's real SSH targets or client settings.
- Keep strict SSH identity checks and explicit local approval boundaries intact.
- See [the reference](docs/REFERENCE.md) for implementation behavior and [SECURITY.md](SECURITY.md) for trust boundaries.
