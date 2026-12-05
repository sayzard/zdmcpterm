# Focus Context for Voice and AI Tools

A voice or AI tool often needs to know what you are working on when you press its key. Screen reading sees
only the visible rows. zdmcpterm gives such a tool the terminal you are looking at: its title, group,
working directory, Git branch, and recent output, including scrollback that is no longer on screen.

zdmcpterm implements the provider side of the Focus Context protocol, version 1. PedalVoice is one client.

## How a client finds zdmcpterm

The app's `Info.plist` declares the command with the `FocusContextCommand` key. The first item is relative
to the bundle's `Contents` folder:

```xml
<key>FocusContextCommand</key>
<array>
    <string>Helpers/zdmcpterm-mcp</string>
    <string>focus-context</string>
</array>
```

When zdmcpterm is the frontmost app, the client runs that command. It needs no plugin and no settings. The
command uses the same port and token as the stdio bridge (`~/Library/Application Support/zdmcpterm/mcp-auth.json`),
so the MCP server must be on.

## Request

The client writes one JSON object to standard input. zdmcpterm reads only `maxCharacters` (default 6000,
limited to 500–50000) and ignores the other fields.

```json
{
  "protocol": "focus-context",
  "version": 1,
  "purpose": "dictation",
  "app": { "bundleIdentifier": "dev.zdmcpterm.app", "pid": 4242 },
  "maxCharacters": 6000,
  "client": { "name": "PedalVoice", "version": "0.2.0" }
}
```

## Response

The command prints one JSON object to standard output and exits with status 0:

```json
{
  "ok": true,
  "result": {
    "version": 1,
    "title": "dev server — api",
    "sections": [
      {
        "kind": "project",
        "title": "zdmcpterm",
        "text": "Terminal: dev server (group Work)\nWorking directory: /Users/me/src/api\nGit branch: fix/login"
      },
      { "kind": "terminal", "title": "dev server", "text": "$ swift test\n...\nTest run with 49 tests passed." }
    ]
  }
}
```

- The `terminal` section has the newest lines last. It starts at a line boundary and fits in
  `maxCharacters` together with the `project` section.
- For an SSH session, the project section names the host (`SSH deploy@db.example.com`) and has no
  working directory, because the shell runs on the remote host.
- The branch comes from `.git/HEAD`, including the `gitdir:` file of a linked worktree. zdmcpterm does not
  run `git`, which on a Mac without the developer tools asks to install them.

When there is nothing to give, the command prints an error. The client continues without context:

| Code | Meaning |
| --- | --- |
| `no_focus` | No terminal tab is open. |
| `not_running` | The app is not running, its MCP server is off, or the token is wrong. |
| `unsupported` | The running app is older and has no `read_focused_terminal` tool. |

## The MCP tool behind it

`zdmcpterm-mcp focus-context` calls the `read_focused_terminal` MCP tool. Other MCP clients can call it
too. It reads the active pane of the selected tab: the pane that last had keyboard focus, also while the
sidebar or a sheet has it. It returns `{"focused": false}` when no tab is open, or that session with `session_id`,
`title`, `group`, `kind`, `working_directory` (local sessions only), and `screen` (the newest `lines` rows,
default 200). Like `read_terminal_screen`, it needs no approval and masks Special Key values.

## Try it

```bash
echo '{"maxCharacters": 2000}' | /Applications/zdmcpterm.app/Contents/Helpers/zdmcpterm-mcp focus-context
```

Run it from a terminal pane of zdmcpterm, so that a pane has focus.
