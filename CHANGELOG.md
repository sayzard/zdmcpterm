# Changelog

All notable changes to `zdmcpterm` are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.5.0] - 2026-12-14

### Added

- `run_command` knows when a command ends and how it ended. Local zsh, bash and sh on the Mac, and PowerShell, cmd and Git Bash on Windows, now mark their prompts and commands with OSC 133 (no startup file of yours is changed; fish 4 does this on its own). The result has `completed` (`true`, `false`, or `null` when that cannot be known, as for an SSH host whose shell sends no marks) and `command_exit_code`. cmd does not report an exit code, so it stays `null` there. `exit_code` is still the session's own, after a disconnect.
- `run_command`: `wait_for`, a regular expression, returns as soon as the command's output matches it, for a server that keeps running or a slow command over SSH. `wait_for_matched` says whether it did.
- `run_command`: `truncated` is `true` when the start of a very long output was lost, as in `read_terminal_output`.
- `list_terminals` shows `busy` and `foreground_process` for each live session.
- `open_terminal`: `wait_until_connected` and `timeout_seconds`, as in `reconnect_terminal`. The result has `requires_interaction` and `interaction_prompt` when the host asks for a password, a host key confirmation or an OTP.
- Mac: file paths in a local terminal are links. Point at a full path, a `~/` path or a path relative to the program's or the shell's current folder and it is underlined if the file or folder exists; click it for a menu that shows it in Finder or copies its path. Names with spaces, Korean names, paths that wrap onto the next line and paths followed by `:12:5` work. Dragging still selects text, and SSH sessions are left out because their paths are on another machine.
- Windows: programs that track the mouse get clicks, drags, motion and the wheel as mouse reports, in whatever format they ask for (SGR, X10, URxvt and others). For example, you can click an option in Claude Code's prompts when its fullscreen renderer is on (`"tui": "fullscreen"`), and scroll in Vim or htop. The Mac app already did this through Ghostty.

### Changed

- `run_command` waits until the command ends or `timeout_seconds` (default 5, at most 60) passes, instead of returning at the first pause in its output. Over SSH without OSC 133 marks it still returns at a pause, with `completed: null`.
- `run_command` fails with `TERMINAL_BUSY` and types nothing when another program is running in the terminal. Pass `allow_busy: true` to type into it, for example into a Python prompt. `send_input` and `broadcast_to_group` are unchanged.
- `run_command` and `reconnect_terminal` leave out `screen_tail`, which could show earlier work such as the contents of an `.env` file. Pass `include_screen_tail: true` to get it.
- The MCP server reports version 1.5.0 on both platforms.
- `open_terminal` waits until an SSH session is connected, asks for input or fails (30 seconds by default). Pass `wait_until_connected: false` to return at once as before.

### Fixed

- Mac: with live keystroke broadcast on, mouse and focus reports from one terminal are no longer sent as input to the other terminals. A click in Claude Code or Vim used to type the report's escape sequence into the other sessions.
- Mac: with the Korean input source on, Option+letter reaches the program as Alt+letter. Option+M in the Antigravity CLI (`agy`), which sends a queued prompt right away, used to type `m`. A syllable still being composed is entered first. Option+₩ still types a backtick, and Option on other input sources is unchanged.

## [1.4.0] - 2026-12-10

### Added

- Drop files from Finder on an SSH terminal to choose between uploading them to the remote host and pasting their local paths. The upload dialog starts in the remote shell's current folder when the shell reports it with OSC 7, otherwise in the folder used last for that terminal or `~/zdmcpterm-uploads`. It copies each file or folder with `scp`, never overwrites a remote file (`notes.txt` becomes `notes-1.txt`), and then types the remote paths at the prompt, copies them, or both, so a remote Claude Code can read local files. An image dragged from a browser uploads the same way.
- The upload dialog can also leave the remote paths alone when it is done ("Nothing").
- Windows: drop files from Explorer on a terminal. A local terminal gets the paths quoted for its shell (cmd, PowerShell, or a POSIX shell such as Git Bash), and an SSH terminal offers the same upload and paste choices as the Mac app. Windows' OpenSSH has no `ControlMaster`, so uploads log in on their own in batch mode with a key or ssh-agent; for a host that only takes a password, add your key with `zd-copy-id`. The remote shell's current folder (OSC 7) passes through ConPTY, so the dialog starts there as on the Mac.

### Changed

- The MCP server reports version 1.4.0 on both platforms.
- SSH sessions now start as an OpenSSH connection master on a private per-session socket (`ControlMaster=yes`), which uploads reuse, so a host that asked for a password or OTP does not ask again. Each session keeps its own connection. Add `-o ControlMaster=no` to a profile's extra arguments to turn this off; uploads then log in on their own in batch mode, which needs a key or ssh-agent.

### Fixed

- ⌘K (Terminal ▸ Clear Screen) clears the way iTerm2 and Terminal.app do: the scrollback and the lines above the cursor go, and the line you are typing on stays at the top. It no longer sends Ctrl+L to the program, so `cat`, a REPL or a remote session never receives a stray character, and a full-screen program such as Vim keeps its display. ⌘K also works while a Korean or other non-Latin input source is active.

## [1.3.0] - 2026-12-09

### Added

- zdmcpterm for Windows, built with C# and WPF and distributed as MSI installers for x64 and ARM64. It has the same terminal groups, split panes, SSH profiles, approval governance and MCP server as the Mac app, with the terminal engine from libghostty-vt and ConPTY for local shells. It also handles Korean IME input. It was tested on Windows 11 ARM64 only, and the installers are not code-signed, so Windows SmartScreen may warn on first run.
- The Windows installer puts `zd-copy-id` on the system `PATH`. It copies your public key to a server's `authorized_keys` like `ssh-copy-id`, and also works when the server is Windows OpenSSH, where `ssh-copy-id` does not.
- The Windows installer includes a Korean guide for connecting MCP clients, in the Start menu.

### Changed

- The MCP server reports version 1.3.0 on both platforms. The Mac app itself has no behavior changes in this release.

## [1.2.0] - 2026-12-07

### Added

- Press ⌘F to search a terminal's screen and scrollback. The find bar highlights the matches and shows the count; Return or ⌘G moves to the next match, Shift-Return to the previous one, and Esc closes the bar.
- Paste an image with ⌘V in a local terminal, such as a screenshot copied to the clipboard. zdmcpterm writes it to a temporary file readable only by you and pastes the file's path, which Claude Code attaches as an image (`[Image #1]`). Pasting the same image again reuses its file, and the files are deleted when zdmcpterm quits or next launches. Text and copied files paste as before. SSH sessions are unchanged, because the file exists only on this Mac.
- Right-click a tab to open its terminal again in a new tab or a right/down split, rename the tab, or copy its session ID. These actions use the focused session of the tab. The name is shown in the split-pane header; leave it empty to restore the default name.
- `list_terminals` and the groups overview report each live session's tab `title` and `custom_title`, and ambiguous-target errors name each pane by its title.
- `read_focused_terminal` reads the active pane of the selected tab, with its working directory for local sessions. The MCP server now exposes 21 tools and 3 resources.
- Voice and AI tools such as PedalVoice can get the focused terminal as context through `zdmcpterm-mcp focus-context`, which the app declares with the `FocusContextCommand` key in its `Info.plist`. See `docs/FOCUS_CONTEXT.md`.

### Changed

- The terminal cursor is a blinking block instead of a blinking bar. Programs that set their own cursor shape, such as an editor in insert mode, still change it.

### Fixed

- Dragging a terminal within a group can now place it at the very bottom. Dropping on the lower half of a row inserts the terminal after that row, and the drop indicator shows the matching edge.

## [1.1.0] - 2026-11-30

### Added

- Export terminal groups and profiles to JSON or named snapshots. Import them by merging or replacing the existing inventory, and optionally save a recovery snapshot when resetting to defaults.
- Manage inventory from MCP with `list_terminal_snapshots`, `export_terminals`, `import_terminals`, and `reset_terminals`.
- Review MCP and Special Key approval requests through macOS notifications and Dock badges, with an in-app banner when notifications are unavailable.

### Changed

- Choose the duration of timed grants from the approval cards.
- Add localized macOS Local Network permission descriptions for terminal and SSH connections.

## [1.0.0] - 2026-11-27

### Added
- **Native Ghostty Metal Terminal**: macOS SwiftUI + AppKit workspace powered by `libghostty` (`GhosttyTerminal` + 480+ `GhosttyTheme` color schemes), custom POSIX `forkpty` helper (`CPTYHelper`), and native `/usr/bin/ssh` execution.
- **Per-Group Isolated Workspaces**: Sidebar groups with custom icons, accent colors, drag-and-drop reordering, `~/.ssh/config` (`Include`) importer, binary split-pane trees (`⌘D` / `⌘⇧D`), and Group Broadcast Bar (`⌘⇧B`) with live keystroke sync.
- **Built-in MCP `2025-03-26` Server & Stdio Bridge**: Loopback Streamable HTTP server (`127.0.0.1:24580/mcp`) with Bearer token authentication plus bundled `zdmcpterm-mcp` stdio helper, exposing 16 tools and 3 resources with strict `1:N` `session_id` split-pane isolation.
- **Three-Layer Security Governance & Advance Pre-Approval**: Global modes (`Strict`, `Smart`, `Auto-Approve`), group defaults, per-terminal overrides (`Inherit`, `Always Allow`, `Always Ask`, `Read-Only`), square permission badges with 200ms hover tooltips, live MCP Activity Log (`⌘⇧M`), and upfront `request_terminal_approval` / `request_special_key_approval` tools.
- **Ephemeral In-Memory Special Keys (`1`–`3`)**: Toolbar secret slots (`⌘⌥1`–`3`) stored strictly in RAM, isolated `SpecialKeyApprovalManager` (`Once`, `Timed`, `Until Quit`), and `list_special_keys` / `send_special_key` MCP tools for zero-knowledge `sudo`/token automation.
- **Reboot-Resilient In-Place Reconnect**: `reconnect_terminal` with backoff polling across remote reboots, `SSHConnectionStateDetector` interactive prompt & fatal error detection, and UI Auto-Reconnect banner (`⌘R`).
- **Internationalization (`i18n`)**: English (`en`) default and Korean (`ko`) localization with live in-app language switching (`⌘⌥T`).
