# zdmcpterm Architecture & Engineering Decisions

**English** · [한국어](ARCHITECTURE_AND_DECISIONS.ko.md)

This document records the architectural trade-offs, engine selection rationale, security invariants, and implementation details of **`zdmcpterm`** — a native macOS terminal emulator combining `libghostty` Metal GPU rendering, OpenSSH workspace management, and a human-in-the-loop Model Context Protocol (MCP) server.

---

## 1. Design Goals

1. **Shared-Glass Visibility**: Humans and AI coding agents operate on the exact same visible terminal sessions — never hidden background subprocesses.
2. **Zero-Compromise macOS Native UX**: Sub-frame Metal GPU rendering, CoreText typography, reliable CJK/Korean IME composition, and low memory overhead without Electron/WebView layers.
3. **100% Native OpenSSH Semantics**: Full compatibility with `~/.ssh/config` (`Include`), `ProxyJump`, `ssh-agent`, macOS Keychain, `ControlMaster`, and hardware MFA/FIDO2 keys.
4. **Deterministic Multi-Session Routing**: Globally unique profile names paired with strict `1:N` live `session_id` isolation across split panes and tabs.
5. **Defense-in-Depth Human Governance**: Hierarchical `Global × Group × Per-Terminal` access policies, upfront pre-approval for unattended runs, and strictly isolated RAM-only Special Keys (`1`–`3`).
6. **Reboot-Resilient Automation**: In-place session reconnection (`reconnect_terminal`) with automated polling and SSH prompt/fatal-error classification.

---

## 2. Terminal Engine & Stack Evaluation

Before building `zdmcpterm`, we evaluated open-source terminal and SSH architectures on macOS:

| Candidate | License | Desktop Stack | Terminal Engine | SSH Layer | Trade-off Summary |
| :--- | :---: | :--- | :--- | :--- | :--- |
| `Tabby` / `Electerm` | MIT | Electron + Web | `xterm.js` | `ssh2` | Rich web ecosystem, high RAM footprint, non-native macOS input feel. |
| `WaveTerm` | Apache-2.0 | Electron + Go | `xterm.js` | Go / OpenSSH | Strong widget UX, heavier runtime footprint. |
| `MobaXTauri` | MIT | Tauri v2 + Rust | `xterm.js` | `russh` | Lighter than Electron, still WebView-bound for CJK IME & rendering. |
| `SwiftTerm` | MIT | Native Swift | `SwiftTerm` (CPU) | Custom PTY | Pure Swift SPM build, CPU-bound rendering, manual theme curation. |
| **`GhosttyKit` (`libghostty`)** | **MIT** | **Native Swift + Metal** | **`libghostty` (Zig + Metal)** | **POSIX PTY + `/usr/bin/ssh`** | **Metal GPU speed, 480+ themes, headless + GPU viewport APIs (`InMemoryTerminalSession`).** |

### 2.1 Why `libghostty` (`Lakr233/libghostty-spm`)
- **Dual Rendering & Programmatic Inspection**: `InMemoryTerminalSession` ingests raw PTY bytes while exposing both Metal GPU surface rendering (`TerminalView`) and deterministic 2D viewport snapshots (`readViewportText()`) for `read_terminal_screen`.
- **Zero Zig Toolchain Requirement for Contributors**: Prebuilt `GhosttyKit.xcframework` allows contributors to build and test purely with `swift build` and `swift test`.
- **480+ Built-in Themes**: `GhosttyTheme` ships a complete catalog of community color schemes with instant live switching.

### 2.2 Why System `/usr/bin/ssh` inside a Controlling TTY
Embedded SSH libraries (`ssh2`, `russh`, `SwiftNIO SSH`) struggle to match decades of OpenSSH edge cases (`Match exec`, `ProxyCommand`, `ProxyJump`, Apple Keychain `UseKeychain`, `IdentityAgent`, Kerberos, FIDO2 security keys). By spawning `/usr/bin/ssh` inside a real POSIX Controlling TTY (`forkpty`), every user's existing `~/.ssh/config` works out of the box.

### 2.3 Why Dual Transport (Loopback Streamable HTTP + Stdio Bridge)
- `zdmcpterm.app` hosts a single authoritative MCP `2025-03-26` Streamable HTTP server (`127.0.0.1:24580/mcp`) built directly on Apple's `Network.framework` (`NWListener`) with zero third-party HTTP dependencies.
- Because stdio-only clients (such as Claude Desktop) spawn one subprocess per session, bundling a tiny stateless CLI forwarder (`zdmcpterm-mcp`) lets multiple simultaneous MCP clients talk to the same live GUI window.

---

## 3. Module Topology

`Package.swift` uses `swift-tools-version: 6.2` under **Swift 6 strict concurrency** (`swiftLanguageModes: [.v6]`):

| Target | Kind | Dependencies | Responsibility |
| :--- | :--- | :--- | :--- |
| `CPTYHelper` | C Library | Darwin (`util.h`, `sys/ioctl.h`) | Wraps `forkpty()`, `TIOCSWINSZ`, `killpg`/signals, and `waitpid` safely outside Swift's `fork()` restriction. |
| `ZDMCPTermCore` | Swift Library | `CPTYHelper`, `Network`, `Security` | Domain models, `WorkspaceStore`, `~/.ssh/config` parser, `POSIXPTYProcess`, `OutputRingBuffer`, `CommandRiskClassifier`, `MCPApprovalManager`, `SpecialKeyStore`, `SpecialKeyApprovalManager`, `MCPToolRouter`, `MCPHTTPServer`, and `L10n` `.lproj` resources. |
| `ZDMCPTermApp` | macOS App (`zdmcpterm`) | `ZDMCPTermCore`, `GhosttyTerminal`, `GhosttyTheme` | SwiftUI + AppKit native window, sidebar groups, `SplitPaneView`, `GhosttySessionController`, approval overlays, and live localization. |
| `zdmcpterm-mcp` | CLI Executable | `ZDMCPTermCore` | Stateless NDJSON `stdio` ↔ loopback Streamable HTTP bridge. |
| `ZDMCPTermCoreTests` | Swift Testing Suite | `ZDMCPTermCore` | Unit, real PTY, security policy, Special Key isolation, localization parity, and end-to-end HTTP/stdio MCP integration tests. |

Decoupling `ZDMCPTermCore` via `TerminalSessionManaging` (`HeadlessPTYSessionManager` in tests vs `SessionManager` in the GUI app) allows `swift test` to exercise real `/bin/sh` PTYs and HTTP/stdio MCP flows headlessly in CI in ~1 second.

---

## 4. Core Subsystem Design

### 4.1 POSIX PTY Pipeline & Split-Pane View Ownership
1. `zdmcpterm_spawn_pty` calls `forkpty()`, configures `TERM=xterm-256color`, `COLORTERM=truecolor`, `TERM_PROGRAM=zdmcpterm`, and `execvp`s the shell or `/usr/bin/ssh`.
2. `POSIXPTYProcess` reads master FD output asynchronously via `DispatchSourceRead` on a dedicated `.userInteractive` queue, feeding bytes into both:
   - `OutputRingBuffer` (monotonic 64-bit sequence counter for `read_terminal_output(since_seq:)`), and
   - `InMemoryTerminalSession.receive(_:)` (updating the `libghostty` terminal grid and Metal surface).
3. `SessionManager` owns long-lived `GhosttySessionController` instances keyed by `sessionId: UUID`. Switching groups or resizing binary `SplitNode` trees detaches/reattaches the underlying AppKit `ZDMCPTermTerminalView` without dropping the SSH socket or scrollback.
4. `ZDMCPTermTerminalView` intercepts physical ANSI keycodes for `⌘C`, `⌘V`, and `⌘A` in `performKeyEquivalent(with:)` so clipboard shortcuts remain reliable regardless of active CJK/Korean IME layout.

### 4.2 `1:N` Session Addressing (`unique_name` vs `session_id`)
- A single `TerminalProfile` (e.g., `prod-db-1`) can have **multiple concurrent live sessions** (`open_terminal(new_session: true)` or UI `Split Right` / `Split Down`), indexed `#1`, `#2`, etc., each with its own `session_id` UUID and 8-character `#short_id`.
- When >1 live sessions exist for a profile, targeting `run_command`, `send_input`, or `send_special_key` by `unique_name` alone returns a structured ambiguity error listing every active `session_id` — guaranteeing an agent never types into the wrong split pane.

### 4.3 Three-Layer Security Governance (`Global × Group × Terminal`)
`CommandRiskClassifier` evaluates every state-changing MCP call in strict precedence order:
1. **Hard Blocks**: Per-terminal or group `Read-Only` access immediately denies `send_input`, `run_command`, `send_special_key`, and excludes the session from `broadcast_to_group`. User-configured `blockedPatterns` reject matching commands in **all** modes (including `Auto-Approve`).
2. **Per-Terminal / Group Overrides**:
   - `Always Ask` forces interactive confirmation even in global `Auto-Approve` mode.
   - `Always Allow` (or an active timed grant on that profile) permits execution unless matched by `blockedPatterns`.
3. **Global Mode Evaluation**:
   - `Strict`: Every write tool prompts.
   - `Smart`: Reads and benign local commands pass; SSH writes, group broadcasts, 12+ built-in high-risk patterns (`rm -rf`, `sudo`/`su`/`doas`, `mkfs`, `dd`, `chmod 777`, `curl|sh`, `shutdown`/`reboot`, `git push --force`, `git reset --hard`, SQL `DROP/TRUNCATE`, `kubectl delete`), and `customConfirmPatterns` suspend the HTTP request via `CheckedContinuation` and raise an in-app approval card (**Approve Once**, **Allow for Duration**, **Always Allow**, or **Reject**).

### 4.4 Ephemeral In-Memory Special Keys & Strict Gate Separation
To support unattended `sudo` provisioning and secret injection without leaking credentials to disk or LLMs:
- `SpecialKeyStore` holds slots `1`, `2`, and `3` exclusively in RAM (`@Observable`, never `Codable`, never written to `workspace.json`).
- `SpecialKeyApprovalManager` is **architecturally separate** from `MCPApprovalManager`:
  - Setting global MCP mode to `Auto-Approve` or terminal access to `Always Allow` **never** grants Special Key access.
  - Revoking temporary MCP command grants does not accidentally clobber active Special Key grants, while editing or clearing a Special Key slot immediately revokes its own grant.
  - Supports **Single-Use** (`.singleUse`, consumed atomically on first `send_special_key`), **Time-Bounded** (`.until(Date)`), and **Until Quit** (`.untilAppExit`).
- Advance pre-approval tools (`request_terminal_approval` and `request_special_key_approval`) allow agents to request scoped grants upfront with a human-readable `reason` before starting long unattended tasks.

### 4.5 Reboot-Resilient In-Place Reconnect & SSH State Detection
- When a remote host reboots (`exit 255`), `GhosttySessionController` transitions the session to `.disconnected(exitCode: 255)` while keeping its `sessionId`, tab, and split-pane slot intact.
- `reconnect_terminal` respawns `/usr/bin/ssh` inside the **existing controller** and polls until `SSHConnectionStateDetector` observes shell output beyond OpenSSH handshake banners:
  - **Interactive Prompt Early Exit**: Immediately returns `awaiting_interactive_input` (`host_key_verification`, `password`, `passphrase`, `otp`) instead of timing out blindly.
  - **Fatal Error Early Exit**: Immediately aborts retries on `host_key_changed`, `permission_denied`, or `could_not_resolve_hostname`.

### 4.6 Command Completion & Shell Integration
- `run_command` learns that a command ended, and with which exit code, from OSC 133 marks (`C` at its start, `D;<code>` at its end). `ShellIntegration` makes local shells send them without changing the user's startup files: zsh through a `ZDOTDIR` whose `.zshenv` restores the user's own, bash and sh through `PROMPT_COMMAND` and `PS0`. Windows uses PowerShell's line reader, cmd's `PROMPT` and Git Bash's `PROMPT_COMMAND`/`PS0`.
- `ShellActivityTracker` follows the marks in the raw output, and `CommandRunner` (shared by the app's sessions and the headless ones) decides when to return. Without marks, a local Mac session falls back to the terminal's foreground process group (`tcgetpgrp`).
- **What is not known is reported as such**: over SSH nothing is injected into the remote shell, so a host whose shell sends no marks gives `completed: null` and the call returns when the output pauses. `wait_for` is the way to wait there.
- **Busy sessions are refused by default** (`TERMINAL_BUSY`), because a command typed into a running program is input to that program. `allow_busy` is the explicit way in.
- **`screen_tail` is opt-in**, because the screen shows earlier work that the caller did not ask for and that may hold secrets.

### 4.7 Live Localization (`L10n`)
- `ZDMCPTermCore` bundles standard `en.lproj/Localizable.strings` (base fallback) and `ko.lproj/Localizable.strings` inside `zdmcpterm_ZDMCPTermCore.bundle`.
- `L10n` resolves `Bundle.main.resourceURL` (`.app/Contents/Resources/`) first, then `Bundle.module` for `swift test`, and increments `@Observable LocalizationObserver.shared.revision` so SwiftUI views switch between System Default, English, and Korean live without tearing down active Metal terminal views.
- `LocalizationTests` enforces 100% key and printf positional format-specifier parity (`%1$@`, `%2$d`) across `en` and `ko` on every test run.
