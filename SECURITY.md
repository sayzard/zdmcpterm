# Security Policy

`zdmcpterm` bridges live local shells, remote OpenSSH servers, and AI coding agents via the Model Context Protocol (MCP). Because terminal access is inherently security-critical, security boundaries are treated as first-class architectural invariants.

---

## Security Architecture & Built-in Guardrails

### 1. Network & Transport Isolation
- **Loopback-Only Binding**: `MCPHTTPServer` binds strictly to `127.0.0.1` (IPv4 loopback) and never listens on `0.0.0.0` or external network interfaces.
- **DNS Rebinding & Browser Cross-Origin Protection**: Every HTTP request validates `Host` (`127.0.0.1`, `localhost`, `[::1]`) and rejects non-loopback browser `Origin` headers with `403 Forbidden` — protecting local users against browser-based Simple POST and DNS-rebinding attacks even if token auth is disabled.
- **CSPRNG Bearer Authentication & `0700`/`0600` Storage**: On first launch, `MCPAuthStore` generates a 256-bit random token (`SecRandomCopyBytes`). Both `mcp-auth.json` and `workspace.json` are written atomically via `O_CREAT | O_EXCL | O_NOFOLLOW` with `0600` file permissions inside a `0700`-restricted `~/Library/Application Support/zdmcpterm/` directory.

### 2. Hierarchical Human-in-the-Loop Governance
- **Three-Layer Access Control (`Global × Group × Per-Terminal`)**:
  - **Read-Only Lock**: Terminals or groups marked `Read-Only` reject `send_input`, `run_command`, `send_special_key`, `broadcast_to_group`, `create_terminal`, and `rename_terminal` modifications unconditionally at the router layer.
  - **Privilege-Change & Custom-Shell Gating**: Moving a profile into an `Auto-Approve` group via `rename_terminal` or specifying a non-standard `shell` executable requires explicit interactive approval.
  - **OpenSSH Option-Injection Prevention**: `SSHCommandBuilder` rejects leading `-` tokens and control characters in `ssh_host`, `ssh_user`, `ssh_proxy_jump`, and `ssh_identity_file`, and always terminates OpenSSH flags with `--` before the destination argument (preventing `-oProxyCommand=...` local execution).
  - **Accumulated `send_input` Inspection**: Split-chunk `send_input` calls are buffered per session so multi-part destructive commands cannot evade `Smart` mode pattern checks.
  - **Blocked Regex Patterns**: Commands matching `blockedPatterns` are denied across all modes, including `Auto-Approve`.

### 3. Ephemeral In-Memory Special Keys (`1`–`3`) & Automatic Output Redaction
- **Zero Disk Persistence**: Special Key values exist exclusively in volatile process memory (`SpecialKeyStore`) and are erased immediately when `zdmcpterm` quits.
- **Automatic MCP Output Scrubbing**: Outgoing payloads from `read_focused_terminal`, `read_terminal_screen`, `read_terminal_output`, `run_command`, `reconnect_terminal`, and `resources/read` automatically scrub configured Special Key values (`[REDACTED_SPECIAL_KEY_#N]`), preventing exfiltration to the LLM context window even if TTY echo was active.
- **Isolated Authorization Gate**: `SpecialKeyApprovalManager` is strictly independent from general MCP `Auto-Approve` and per-terminal `Always Allow` settings. Every Special Key slot requires its own explicit user grant (`Once`, `Timed`, or `Until Quit`), and updating or clearing a slot's value immediately revokes any active grant.
- **Hardened Runtime**: Release builds sign both `zdmcpterm.app` and `zdmcpterm-mcp` with macOS Hardened Runtime (`--options runtime`) to block `DYLD_INSERT_LIBRARIES` process injection.

---

## Supported Versions

| Version | Supported |
| :--- | :---: |
| `1.0.x` (`main`) | ✅ |

---

## Reporting a Vulnerability

**Please do not open public GitHub issues for security vulnerabilities** (such as authentication bypasses, non-loopback exposure, command-approval bypasses, or Special Key disclosure).

Instead, please report vulnerabilities privately through **GitHub Private Vulnerability Reporting** (`Security` tab → **Report a vulnerability** on the repository).

When reporting, please include:
1. Affected version / commit SHA and macOS version.
2. Minimal reproduction steps or proof-of-concept JSON-RPC request.
3. Expected vs. actual security boundary behavior.

We aim to acknowledge reports within **72 hours** and coordinate a fix and advisory before public disclosure.
