<div align="center">

  <img src="docs/assets/icon.png" alt="zdmcpterm icon" width="108" height="108">

  # zdmcpterm

  **A native Ghostty-based terminal for macOS and Windows, built for multi-host OpenSSH operations and human-in-the-loop MCP automation.**

  <p>
    <img src="https://img.shields.io/badge/Platform-macOS%2014%2B%20%7C%20Windows%2011-000000?style=flat-square" alt="macOS 14+ and Windows 11">
    <img src="https://img.shields.io/badge/Swift-6.2-F05138?style=flat-square&logo=swift&logoColor=white" alt="Swift 6.2">
    <img src="https://img.shields.io/badge/Engine-libghostty-10B981?style=flat-square" alt="libghostty">
    <img src="https://img.shields.io/badge/MCP-2025--03--26-3B82F6?style=flat-square" alt="MCP 2025-03-26">
    <img src="https://img.shields.io/badge/i18n-EN%20%7C%20KO-8B5CF6?style=flat-square" alt="English and Korean">
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-22C55E?style=flat-square" alt="MIT License"></a>
  </p>

  <p>
    <strong>English</strong> ·
    <a href="README.ko.md">한국어</a> ·
    <a href="docs/ARCHITECTURE_AND_DECISIONS.md">Architecture</a> ·
    <a href="SECURITY.md">Security</a> ·
    <a href="CONTRIBUTING.md">Contributing</a>
  </p>

</div>

https://github.com/user-attachments/assets/4148493d-8aa5-4fad-a7f0-cfde61388139

---

## Why zdmcpterm?

Modern infrastructure and AI-assisted operations suffer from a split brain:

- **Traditional GPU terminals** (`Ghostty`, `iTerm2`, `WezTerm`) give humans fast rendering, tabs, and splits — but AI coding agents cannot inspect or orchestrate live remote sessions without manual copy-paste.
- **Headless SSH / shell MCP servers** execute commands invisibly in the background — leaving you blind to what the agent is running, hanging silently on interactive prompts (`sudo`, host-key verification, 2FA/OTP), losing session state across reboots, and forcing plaintext passwords into `.env` files or the LLM context window.

**`zdmcpterm` puts humans and AI agents on the same glass.** Every MCP tool call operates on a real, visible `libghostty` terminal tab or split pane — governed by hierarchical Global / Group / Per-Terminal approval policies and zero-knowledge, in-memory Special Keys.

| Capability | Traditional Terminals (`iTerm2`, `Ghostty`) | Headless SSH MCP Servers | **zdmcpterm** |
| :--- | :---: | :---: | :---: |
| `libghostty` terminal engine (Metal GPU on macOS) & 480+ themes | ✅ | ❌ | **✅** |
| Shared live screen between human & AI agent | ❌ | ❌ (Invisible) | **✅** |
| Multi-terminal & `1:N` split-pane MCP addressing | ❌ | ⚠️ Limited | **✅ (`session_id` / `#short_id`)** |
| Hierarchical approval (`Global` × `Group` × `Terminal`) | N/A | ⚠️ Static rules | **✅ Live in-app approval + Read-Only lock** |
| Zero-knowledge password/token injection (`sudo`, hashes) | Manual typing | ❌ Plaintext / `.env` | **✅ 3 Ephemeral RAM-only Special Keys** |
| Reboot-resilient in-place reconnect (`reconnect_terminal`) | Manual | ❌ Drops session | **✅ Auto-polling + same `session_id`** |
| OpenSSH native (`~/.ssh/config`, `ProxyJump`, Keychain, 2FA) | ✅ | ⚠️ Custom SSH libs | **✅ Real system `ssh` in a native PTY** |

---

## Key Features

### 1. Multi-Terminal & `1:N` Split-Pane MCP Orchestration
- **Built-in MCP `2025-03-26` Server**: Loopback-only Streamable HTTP server (`127.0.0.1:24580/mcp`) secured by a 256-bit Bearer token, plus a bundled lightweight `zdmcpterm-mcp` stdio bridge for clients like Claude Desktop.
- **Deterministic Addressing**: Every terminal profile enforces a case-insensitive globally unique name (`prod-api-1`, `k8s-worker-02`). When multiple tabs or split panes (`⌘D` / `⌘⇧D`) are open for the same host, `zdmcpterm` assigns each live PTY a distinct `session_id` (UUID and `#short_id`) and rejects ambiguous writes so panes never cross-contaminate. Right-click a tab to open the same terminal again in a new tab or split, rename it, or copy its `session_id`; MCP clients see the new name as the session `title`.
- **Dual Terminal Inspection**:
  - `read_terminal_screen` reads the rendered 2D `libghostty` viewport — ideal for full-screen TUIs (`htop`, `vim`, `kubectl`, `nmtui`, OS installers).
  - `read_terminal_output` tails incremental output from a lock-protected ring buffer using monotonic `since_seq` cursors without missing or duplicating bytes.
- **Cluster-Wide Broadcast**: Fan out commands to every active terminal in a group via `broadcast_to_group` (MCP) or the interactive Broadcast Bar (`⌘⇧B`, including optional live keystroke synchronization), automatically skipping `Read-Only` nodes.

### 2. Flexible Group Workspaces & Zero-Friction OpenSSH
- **Per-Group Isolated Workspaces**: Organize local shells and SSH fleets into custom groups with icons, accent colors, search filtering, and drag-and-drop ordering (`⌘⌥↑` / `⌘⌥↓`). Switching groups swaps the active tab/split workspace cleanly while keeping background sessions alive.
- **One-Click `~/.ssh/config` Importer**: Recursively parses `~/.ssh/config` and `Include` directives (filtering out wildcards) to onboard existing hosts in seconds.
- **100% Native OpenSSH**: Spawns the system `ssh` inside a real pseudo-terminal (macOS `/usr/bin/ssh` through `forkpty`, the Windows OpenSSH client through ConPTY), preserving full compatibility with `ProxyJump`, `ssh-agent`, macOS Keychain passphrases, `ControlMaster`, hardware FIDO2/YubiKey keys, and interactive MFA prompts.

### 3. Three Ephemeral In-Memory Special Keys for Fleet Provisioning
Automating bare-metal setups, OS upgrades, or `sudo` package rollouts across dozens of servers usually stalls at password prompts — or forces operators to hand raw root passwords to an LLM.

- **Toolbar Slots `1`–`3` (`⌘⌥1`–`3`)**: Register up to three session-only secrets (e.g., `sudo`/root password, deployment token, key passphrase) with optional auto-`Enter`.
- **Strictly RAM-Only & Zero-Knowledge**:
  - Never persisted to disk (`workspace.json` stores zero Special Key data; everything is wiped on quit).
  - Never exposed in `list_special_keys` responses, MCP error payloads, or the MCP Activity Log.
  - Agents inject secrets blindly via `send_special_key(slot: 1)` without the secret ever entering the model context window.
- **Isolated Authorization Gate**: Special Keys use a dedicated `SpecialKeyApprovalManager` that is **strictly separated from general MCP Auto-Approve**. Even on an `Always Allow` terminal, Special Key usage requires explicit per-slot authorization (**Once**, **Timed `5m`–`8h`**, or **Until Quit**). Modifying a slot's value immediately revokes any active grant.

### 4. Three-Layer Approval Governance (`Global` × `Group` × `Terminal`) & Pre-Approval
Control exactly what AI agents can execute across local dev shells, staging clusters, and production databases:

- **Global Security Modes**:
  - **Strict**: Prompts before every state-changing MCP action.
  - **Smart *(Default)***: Allows read-only inspection and safe local commands automatically; prompts before SSH writes, group broadcasts, 12+ built-in destructive patterns (`rm -rf`, `sudo`, `mkfs`, `dd`, `shutdown`/`reboot`, `git push --force`, `DROP/TRUNCATE`, etc.), and custom regex rules.
  - **Auto-Approve**: Allows commands automatically except user-defined blocked regex patterns.
- **Group Defaults & Per-Terminal Overrides**: Override global policy at the group or individual terminal level with `Default (Global Policy)`, `Always Allow`, `Always Ask`, or **`Read-Only`** (hard-blocks all input and command execution at the router layer while permitting safe log/screen reading).
- **Upfront Pre-Approval for Unattended Runs**: Before starting a multi-step provisioning or reboot workflow, agents can call `request_terminal_approval` and `request_special_key_approval` with a human-readable reason and duration (`10m`–`8h`) — letting you review and approve once upfront instead of clicking through repeated popups.
- **Instant Visual Telemetry**: Distinct status LEDs (blinking green while SSH handshakes, solid green once shell is established) paired with square MCP permission badges (with 200ms hover tooltips) and a real-time **MCP Activity Log** drawer (`⌘⇧M`).

### 5. Reboot-Resilient In-Place Reconnect
Kernel upgrades, driver installations, and bare-metal provisioning routinely reboot remote hosts mid-task.

- **`reconnect_terminal` (In-Place Recovery)**: Reconnects a disconnected session inside the **exact same `session_id`, tab, and split-pane slot** so multi-step agent workflows never lose their handle.
- **Automated Backoff Polling**: Supports `initial_delay_seconds`, `retry_interval_seconds`, and `timeout_seconds` (`wait_until_connected: true`) to poll through SSH downtime until the remote shell is back online — mirrored in the UI with a one-click **Auto-Reconnect** banner (`⌘R`).
- **Smart Handshake & Prompt Detection**: `SSHConnectionStateDetector` distinguishes OpenSSH banners from an established shell, surfaces interactive prompts (`host_key_verification`, `password`, `passphrase`, `otp`) immediately so agents/operators can respond via `send_input`, and aborts retries early on non-recoverable errors (`host_key_changed`, `permission_denied`, `could_not_resolve_hostname`).

### 6. Native macOS & Windows Apps & Live Bilingual UI
- **Windows 11 App**: A WPF app with the same groups, split panes, approval governance and MCP server. It uses `libghostty-vt` for the terminal engine and ConPTY for local shells, accepts Korean IME input, and ships `zd-copy-id`, an `ssh-copy-id` for Windows.
- **Ghostty (`libghostty`) Metal Engine**: GPU-accelerated rendering, crisp CoreText typography (`⌘+` / `⌘-` / `⌘0`), full CJK/Korean IME composition, screen and scrollback search with highlighted matches (`⌘F`), and 480+ built-in Ghostty color themes with live preview.
- **Image Paste for AI CLIs**: Press `⌘V` with an image on the clipboard, such as a screenshot, in a local terminal. zdmcpterm saves it to a private temporary file, deleted when the app quits, and pastes the path, which Claude Code attaches as `[Image #N]`.
- **Clickable File Paths (Mac)**: Full and relative paths of existing files in a local terminal are underlined under the pointer. Click one to show it in Finder or copy its path.
- **Drop Local Files on a Remote Session**: Drag files from Finder onto an SSH terminal and choose **Upload to Remote Host** or **Paste Local Path**. The upload copies them with `scp` into the remote shell's current folder (when the shell reports it with OSC 7) or `~/zdmcpterm-uploads`, renames instead of overwriting, and types the remote paths at the prompt or copies them, so a remote Claude Code can read your local files. It reuses the terminal's own login through a per-session OpenSSH `ControlMaster` socket, so password and OTP hosts need no second login; add `-o ControlMaster=no` to a profile's extra arguments to turn that off. Local terminals still paste the path. On Windows, drop files from Explorer the same way: local terminals get the path quoted for their shell, and uploads log in on their own with a key or ssh-agent, because Windows' OpenSSH has no `ControlMaster` (use `zd-copy-id` for a password-only host).
- **Live English & Korean Localization**: English by default with full Korean localization; switch languages instantly inside **Appearance & Language (`⌘⌥T`)** without restarting or dropping live SSH connections.

---

## Example Workflow: Unattended Multi-Server Upgrade & Reboot

Here is how an MCP agent upgrades packages with `sudo`, reboots a remote host, and verifies recovery without ever seeing your password or losing its session ID:

```text
1. request_terminal_approval(unique_name: "prod-node-01", duration_minutes: 30, reason: "Kernel upgrade & reboot")
2. request_special_key_approval(slot: 1, duration_minutes: 30, reason: "sudo authentication")
   └─ Operator approves both prompts once in zdmcpterm.

3. run_command(session_id: "#a1b2c3d4", command: "sudo apt-get update && sudo apt-get full-upgrade -y", wait_for: "password for")
   └─ Returns at "[sudo] password for deploy:" with wait_for_matched: true
   └─ send_special_key(session_id: "#a1b2c3d4", slot: 1)   // Injects RAM-only password + Enter
   └─ read_terminal_output(session_id: "#a1b2c3d4", since_seq: next_seq)   // Follows the upgrade until it ends

4. run_command(session_id: "#a1b2c3d4", command: "sudo reboot")
   └─ Returns status: "disconnected", exit_code: 255

5. reconnect_terminal(session_id: "#a1b2c3d4", initial_delay_seconds: 5, wait_until_connected: true, timeout_seconds: 180)
   └─ Polls SSH in-place until host finishes booting; preserves session_id "#a1b2c3d4"

6. run_command(session_id: "#a1b2c3d4", command: "uname -r && systemctl is-system-running")
   └─ Confirms new kernel and "running" state on the live visible terminal.
```

---

## Quickstart

### Requirements
- **macOS 14.0 (Sonoma)** or later (Apple Silicon or Intel), or **Windows 11** (x64 or ARM64; tested on ARM64)
- **Swift 6.2+ / Xcode 16.3+** (when building from source)

### Install via DMG (Recommended)

Download the latest Apple-notarized Universal (`arm64` + `x86_64`) `.dmg` from [GitHub Releases](https://github.com/sayzard/zdmcpterm/releases), open it, and drag **`zdmcpterm.app`** into **`Applications`**.

### Install on Windows

Download `zdmcpterm-<version>-win-x64.msi` or `zdmcpterm-<version>-win-arm64.msi` from [GitHub Releases](https://github.com/sayzard/zdmcpterm/releases) and run it. The installers are not code-signed, so Windows SmartScreen may ask for confirmation. The installer also adds `zd-copy-id`, an `ssh-copy-id` for Windows, to `PATH`.

### Build & Run from Source

```bash
git clone https://github.com/sayzard/zdmcpterm.git
cd zdmcpterm

# Run the test suite (unit, PTY, security, localization, and live MCP integration tests)
swift build --product zdmcpterm-mcp && swift test

# Package release zdmcpterm.app bundle (includes zdmcpterm-mcp helper & Ghostty resources)
./scripts/build-app.sh

# Optional: build a Universal (arm64 + x86_64) signed & notarized macOS .dmg installer
NOTARY_PROFILE=<keychain-profile> ./scripts/build-dmg.sh

# Launch or move to /Applications
cp -R build/zdmcpterm.app /Applications/
open /Applications/zdmcpterm.app
```

---

## Connecting AI Clients (MCP)

Click the **`MCP :24580`** status pill in the top toolbar of `zdmcpterm` to copy ready-to-paste client JSON with your auto-generated Bearer token.

### Streamable HTTP (Cursor, Windsurf, Claude Code, Antigravity)

```json
{
  "mcpServers": {
    "zdmcpterm": {
      "url": "http://127.0.0.1:24580/mcp",
      "headers": {
        "Authorization": "Bearer <copy-from-zdmcpterm-mcp-settings>"
      }
    }
  }
}
```

Or via Claude Code CLI:

```bash
claude mcp add --transport http zdmcpterm http://127.0.0.1:24580/mcp \
  --header "Authorization: Bearer <copy-from-zdmcpterm-mcp-settings>"
```

### Stdio Bridge (Claude Desktop & Stdio-Only Clients)

`zdmcpterm-mcp` automatically reads the local port and `0600`-protected token from `~/Library/Application Support/zdmcpterm/mcp-auth.json`:

```json
{
  "mcpServers": {
    "zdmcpterm": {
      "command": "/Applications/zdmcpterm.app/Contents/Helpers/zdmcpterm-mcp"
    }
  }
}
```

### Focus Context for Voice and AI Tools

Voice and AI tools such as PedalVoice can ask zdmcpterm which terminal you are looking at. When zdmcpterm is
the frontmost app, they run `zdmcpterm-mcp focus-context`, which the app declares in its `Info.plist`. It
returns the focused pane's title, group, working directory, Git branch, and recent output, so the tool can
use them as context even after the screen was cleared. It needs no plugin; the MCP server must be on.
See [docs/FOCUS_CONTEXT.md](docs/FOCUS_CONTEXT.md).

---

## MCP Reference (21 Tools & 3 Resources)

| Category | Tool / Resource | Description |
| :--- | :--- | :--- |
| **Inventory & Lifecycle** | `list_groups` | List all sidebar groups, terminal counts, and member unique names. |
| | `list_terminals` | List saved profiles and live sessions (`session_id`, `#short_id`, tab `title`, status, exit code, `busy` and the running program). Filter by `group`, `status`, or `kind`. |
| | `create_terminal` | Create a local or SSH profile with a globally unique name and optionally open it immediately. |
| | `open_terminal` | Open a saved profile, or pass `new_session: true` to spawn an additional independent session/split for the same host. Waits until SSH is connected or asks for input. |
| | `reconnect_terminal` | Reconnect a disconnected session **in-place** (preserving `session_id` and pane) with automatic retry polling across reboots. |
| | `close_terminal` | Close a specific live session (`session_id`) or all sessions of a profile, optionally deleting the profile. |
| | `rename_terminal` | Rename a terminal's `unique_name` and/or move it to another group. |
| **Backup & Portability** | `list_terminal_snapshots` | List saved group & terminal inventory snapshots stored in `zdmcpterm`. |
| | `export_terminals` | Export registered groups and terminal profiles to a named snapshot, an external JSON file, and/or inline JSON. |
| | `import_terminals` | Import groups and terminal profiles from a snapshot, JSON file, or inline JSON (`merge_update`, `merge_skip`, or `replace`). |
| | `reset_terminals` | Reset groups and terminals back to the initial default state (`Local`/`local-main` + `SSH`), with automatic snapshot backup. |
| **Inspection** | `read_focused_terminal` | Read the active pane of the selected tab: title, group, working directory, and recent output. Returns `focused: false` when no tab is open. |
| | `read_terminal_screen` | Read the rendered 2D Ghostty viewport and scrollback of a session (ANSI stripped by default). |
| | `read_terminal_output` | Read incremental PTY output since a monotonic sequence cursor (`since_seq`). |
| **Execution & Broadcast** | `send_input` | Write raw UTF-8 text and/or control keys (`enter`, `ctrl+c`, `ctrl+d`, arrows, `esc`, `tab`) to a specific session. |
| | `run_command` | Execute a command, wait until it ends, times out or its output matches `wait_for`, and return its output, `completed`, and `command_exit_code`. Refuses with `TERMINAL_BUSY` while another program is running. |
| | `broadcast_to_group` | Broadcast a command simultaneously across all active writable sessions in a group (with optional `exclude` list). |
| **Ephemeral Special Keys** | `list_special_keys` | List metadata (`slot` 1–3, `label`, `configured`, `mcp_grant`) without ever exposing secret values. |
| | `send_special_key` | Inject in-memory Special Key `1`, `2`, or `3` directly into a target PTY (governed by `SpecialKeyApprovalManager`). |
| **Advance Pre-Approval** | `request_terminal_approval` | Request upfront user authorization (`Once`, `Timed`, or `Always Allow`) for a terminal before starting multi-step work. |
| | `request_special_key_approval` | Request upfront user authorization (`Once`, `Timed`, or `Until Quit`) for a Special Key slot without injecting it yet. |
| **Resources** | `zdmcpterm://groups` | JSON snapshot of all groups, profiles, and live statuses. |
| | `zdmcpterm://terminals/{unique_name}/screen` | Live rendered viewport text of a terminal. |
| | `zdmcpterm://terminals/{unique_name}/log` | Recent ANSI-stripped output ring buffer of a terminal. |

---

## Keyboard Shortcuts

| Action | Shortcut | Action | Shortcut |
| :--- | :--- | :--- | :--- |
| **New Terminal Profile** | `⌘T` | **Reconnect Session** | `⌘R` |
| **Quick New Local Tab** | `⌘⇧T` | **Send Special Key 1 / 2 / 3** | `⌘⌥1` / `⌘⌥2` / `⌘⌥3` |
| **New Group** | `⌘⇧G` | **Configure Special Keys** | `⌘⌥K` |
| **Move Group Up / Down** | `⌘⌥↑` / `⌘⌥↓` | **Toggle Group Broadcast Bar** | `⌘⇧B` |
| **Export / Import Terminals** | `⌘⇧E` / `⌘⇧O` | **Appearance, Theme & Language** | `⌘⌥T` |
| **Import `~/.ssh/config`** | `⌘⇧I` | **MCP Server & Security Settings** | `⌘⌥,` |
| **Split Right / Split Down** | `⌘D` / `⌘⇧D` | **Find in Terminal** | `⌘F` |
| **Next / Previous Pane** | `⌘]` / `⌘[` | **Toggle MCP Activity Log** | `⌘⇧M` |
| **Switch Tab 1–9** | `⌘1`–`⌘9` | **Zoom In / Out / Reset Font** | `⌘+` / `⌘-` / `⌘0` |

---

## Architecture Overview

```mermaid
flowchart LR
    subgraph Clients["AI Agents & MCP Clients"]
        HTTP_CLI["Claude Code / Cursor / Antigravity<br/>(Streamable HTTP)"]
        STDIO_CLI["Claude Desktop<br/>(stdio)"]
    end

    BRIDGE["zdmcpterm-mcp<br/>(Stdio ↔ HTTP Bridge)"]

    subgraph App["zdmcpterm.app (Native Swift 6 · SwiftUI + AppKit + Metal)"]
        SERVER["MCPHTTPServer<br/>127.0.0.1:24580 + Bearer Auth"]
        ROUTER["MCPToolRouter<br/>21 Tools · 3 Resources"]
        GOV["CommandRiskClassifier +<br/>MCPApprovalManager"]
        KEYGOV["SpecialKeyStore (RAM-only) +<br/>SpecialKeyApprovalManager"]
        SESS["SessionManager +<br/>GhosttySessionController"]
        GPU["libghostty<br/>InMemoryTerminalSession + Metal View"]
        PTY["POSIXPTYProcess + CPTYHelper<br/>forkpty() · /bin/zsh · /usr/bin/ssh"]
    end

    STDIO_CLI --> BRIDGE --> SERVER
    HTTP_CLI --> SERVER
    SERVER --> ROUTER
    ROUTER --> GOV
    ROUTER --> KEYGOV
    ROUTER --> SESS
    SESS <--> GPU
    SESS <--> PTY
```

For deep-dive design rationale, engine benchmarks (`SwiftTerm` vs `libghostty`), PTY concurrency details, and security invariants, read [docs/ARCHITECTURE_AND_DECISIONS.md](docs/ARCHITECTURE_AND_DECISIONS.md).

---

## Security Model at a Glance

1. **Loopback-Only Binding**: `MCPHTTPServer` binds strictly to `127.0.0.1` (`NWParameters.tcp` localhost) and is never exposed to LAN/WAN interfaces.
2. **Bearer Token Authentication**: Auto-generated 32-byte CSPRNG token stored in `~/Library/Application Support/zdmcpterm/mcp-auth.json` with POSIX `0600` permissions.
3. **Defense-in-Depth Command Filtering**: Blocked regex patterns reject catastrophic commands even in `Auto-Approve` mode; `Read-Only` terminals reject all writes before reaching the PTY.
4. **Zero-Persistence Secrets**: Special Keys `1`–`3` exist solely in process memory, never appear in disk snapshots, logs, or MCP outputs, and require independent approval grants.

Please review [SECURITY.md](SECURITY.md) for threat model details and vulnerability reporting instructions.

---

## Contributing & License

Contributions, bug reports, and pull requests are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md) for local setup, Swift 6 concurrency conventions, and localization (`en` / `ko`) parity tests.

- **License**: Released under the [MIT License](LICENSE).
- **Acknowledgements**: Built on [Ghostty](https://github.com/ghostty-org/ghostty) via [`Lakr233/libghostty-spm`](https://github.com/Lakr233/libghostty-spm) and [`Lakr233/DisplayLink`](https://github.com/Lakr233/DisplayLink) (MIT).
