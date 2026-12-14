import Foundation

public enum MCPToolRegistry {
    public static func allTools() -> [JSONValue] {
        [
            tool(
                name: "list_groups",
                description: "List all terminal groups in zdmcpterm along with terminal counts and member unique names.",
                properties: [:],
                required: []
            ),
            tool(
                name: "list_terminals",
                description: "List terminals managed by zdmcpterm. Each live session includes 'title' (the name shown on its tab in the app) and 'custom_title' (the name the user gave the tab, or null), 'busy' (whether a program is running in it; null when that cannot be known, as for most SSH sessions) and 'foreground_process' (that program's name, for local sessions). Filter optionally by group name, running status, or kind (local/ssh).",
                properties: [
                    "group": strProp("Optional group name to filter by (case-insensitive)."),
                    "status": enumProp("Optional status filter.", ["idle", "connecting", "running", "awaiting_approval", "disconnected"]),
                    "kind": enumProp("Optional terminal kind filter.", ["local", "ssh"]),
                ],
                required: []
            ),
            tool(
                name: "create_terminal",
                description: "Create a new local or SSH terminal profile with a globally unique name inside a group.",
                properties: [
                    "unique_name": strProp("Globally unique name for the terminal (e.g., 'prod-api-1', 'local-dev')."),
                    "group": strProp("Target group name. Created automatically if it does not exist."),
                    "kind": enumProp("Terminal type: 'local' or 'ssh'.", ["local", "ssh"]),
                    "shell": strProp("Optional local shell executable path (default: /bin/zsh)."),
                    "working_dir": strProp("Optional initial working directory path."),
                    "startup_command": strProp("Optional command to run immediately after connecting."),
                    "ssh_host": strProp("SSH host or ~/.ssh/config Host alias (required when kind is 'ssh')."),
                    "ssh_port": intProp("SSH port (default: 22)."),
                    "ssh_user": strProp("Optional SSH username."),
                    "ssh_identity_file": strProp("Optional path to SSH private key file."),
                    "ssh_proxy_jump": strProp("Optional SSH ProxyJump bastion host."),
                    "use_ssh_config_alias": boolProp("If true, invoke 'ssh <ssh_host>' directly to inherit ~/.ssh/config options."),
                    "open_now": boolProp("If true (default), open a tab and start the session immediately."),
                    "focus": boolProp("If true, switch UI focus to this tab (default: false to avoid interrupting user)."),
                ],
                required: ["unique_name", "group", "kind"]
            ),
            tool(
                name: "open_terminal",
                description: "Open and connect an existing saved terminal profile by terminal_id or unique_name. Set new_session=true to open an additional independent session/split for the same host. Waits until an SSH session is connected, asks for input (requires_interaction, interaction_prompt) or fails. Returns session_id/terminal_id.",
                properties: [
                    "terminal_id": strProp("Saved profile UUID or 8-char short_id."),
                    "unique_name": strProp("Unique name of the terminal profile to open."),
                    "new_session": boolProp("If true, always spawn a brand-new independent SSH/local session even if one is already running (default: false)."),
                    "wait_until_connected": boolProp("If true (default), wait until the remote shell is connected or an interactive prompt/error occurs. If false, return at once, possibly with status 'connecting'."),
                    "timeout_seconds": numProp("Maximum wait time in seconds when wait_until_connected is true (default: 30, min: 1, max: 600)."),
                    "focus": boolProp("If true, switch UI focus to this tab (default: false)."),
                ],
                required: []
            ),
            tool(
                name: "reconnect_terminal",
                description: "Reconnect a disconnected (or active) terminal session in-place while preserving its session_id, tab, and split pane. Supports automatic retry polling until SSH finishes booting/reconnecting — ideal for automating remote Linux reboots and full system installations.",
                properties: [
                    "session_id": strProp("Exact live/disconnected session UUID or 8-char short_id to reconnect in-place (preferred)."),
                    "terminal_id": strProp("Alias for session_id (or saved profile UUID)."),
                    "unique_name": strProp("Unique name of the terminal profile (used if session_id/terminal_id is omitted)."),
                    "wait_until_connected": boolProp("If true (default), wait and automatically retry transient SSH errors until the remote shell is connected (or an interactive prompt/fatal error occurs)."),
                    "timeout_seconds": numProp("Total retry/wait timeout in seconds when wait_until_connected is true (default: 120, min: 2, max: 600)."),
                    "retry_interval_seconds": numProp("Seconds to wait between reconnect attempts after a failed attempt (default: 3, min: 0.5, max: 30)."),
                    "initial_delay_seconds": numProp("Optional seconds to wait before the first reconnect attempt, e.g. 5s right after issuing 'reboot' (default: 0, max: 60)."),
                    "include_screen_tail": boolProp("If true, also return 'screen_tail', the last 40 lines of the screen. They can show earlier work, including secrets (default: false)."),
                    "force": boolProp("If true, force-restart even if the session is currently running (default: false)."),
                    "focus": boolProp("If true, switch UI focus to this tab (default: false)."),
                ],
                required: []
            ),
            tool(
                name: "close_terminal",
                description: "Disconnect and close a specific live session (by session_id/terminal_id) or all sessions of a profile (by unique_name).",
                properties: [
                    "session_id": strProp("Exact live session UUID or 8-char short_id to close only that pane/tab."),
                    "terminal_id": strProp("Alias for session_id (or profile UUID to close all sessions of that profile)."),
                    "unique_name": strProp("Unique name of the terminal profile (used if session_id/terminal_id is omitted)."),
                    "delete_profile": boolProp("If true, also remove the saved profile from the sidebar (default: false)."),
                ],
                required: []
            ),
            tool(
                name: "rename_terminal",
                description: "Rename a terminal profile's unique name (globally unique) and/or move it to another group.",
                properties: [
                    "terminal_id": strProp("Profile or live session UUID or 8-char short_id."),
                    "unique_name": strProp("Current unique name of the terminal (used if terminal_id is omitted)."),
                    "new_unique_name": strProp("Optional new globally unique name."),
                    "new_group": strProp("Optional target group name to move the terminal into."),
                ],
                required: []
            ),
            tool(
                name: "read_terminal_screen",
                description: "Read the current rendered screen (Ghostty viewport) and scrollback of a specific live session by session_id/terminal_id (required when multiple splits exist for the same host) or unique_name.",
                properties: [
                    "session_id": strProp("Exact live session UUID or 8-char short_id (preferred)."),
                    "terminal_id": strProp("Alias for session_id (or profile UUID)."),
                    "unique_name": strProp("Unique name of the terminal (used if only 1 session is open)."),
                    "lines": intProp("Maximum number of lines to return (default: 100)."),
                    "include_ansi": boolProp("Include raw ANSI escape sequences (default: false)."),
                ],
                required: []
            ),
            tool(
                name: "read_focused_terminal",
                description: "Read the live session the user is looking at: the focused pane of the selected tab. Returns its screen and scrollback, tab title, group, and, for local sessions, the shell's current working directory. Returns focused=false when no tab is open.",
                properties: [
                    "lines": intProp("Maximum number of lines to return (default: 200)."),
                ],
                required: []
            ),
            tool(
                name: "read_terminal_output",
                description: "Read incremental terminal output since a monotonic sequence number (since_seq) of a specific live session.",
                properties: [
                    "session_id": strProp("Exact live session UUID or 8-char short_id (preferred)."),
                    "terminal_id": strProp("Alias for session_id (or profile UUID)."),
                    "unique_name": strProp("Unique name of the terminal (used if only 1 session is open)."),
                    "since_seq": intProp("Last sequence number previously received (0 to read entire ring buffer)."),
                    "strip_ansi": boolProp("Strip ANSI escape codes (default: true)."),
                ],
                required: []
            ),
            tool(
                name: "send_input",
                description: "Send raw text and/or a control key to a specific live session by session_id/terminal_id (strictly prevents mixing split panes) or unique_name. Returns SESSION_DISCONNECTED error if the connection dropped (use reconnect_terminal to recover).",
                properties: [
                    "session_id": strProp("Exact live session UUID or 8-char short_id (preferred so split panes never mix)."),
                    "terminal_id": strProp("Alias for session_id (or profile UUID)."),
                    "unique_name": strProp("Unique name of the terminal (fails if multiple sessions are open for that profile)."),
                    "text": strProp("Raw UTF-8 text to write to the terminal PTY."),
                    "key": strProp("Optional special key name (enter, tab, escape, backspace, ctrl+c, ctrl+d, up, down, left, right)."),
                ],
                required: []
            ),
            tool(
                name: "run_command",
                description: "Run a shell command in a specific live session identified by session_id/terminal_id (preferred) or unique_name, wait until it ends (or timeout_seconds passes), and return its output. 'completed' is true when the command ended, false when it is still running, and null when that cannot be known: an SSH session whose remote shell does not send OSC 133 marks returns once its output pauses for a moment, so use wait_for there for slow commands. 'command_exit_code' is the command's own exit code (null when the shell did not report it); 'exit_code' is the session's, after a disconnect. 'truncated' is true when the start of a very long output was lost. Fails with TERMINAL_BUSY, sending nothing, when another program is running in the terminal. If the command causes a disconnect (e.g., reboot), call reconnect_terminal to wait for the host to come back online.",
                properties: [
                    "session_id": strProp("Exact live session UUID or 8-char short_id (preferred so split panes never mix)."),
                    "terminal_id": strProp("Alias for session_id (or profile UUID)."),
                    "unique_name": strProp("Unique name of the terminal (fails if multiple sessions are open for that profile)."),
                    "command": strProp("Command string to execute."),
                    "timeout_seconds": numProp("Maximum wait time in seconds (default: 5, max: 60). A command that is still running then keeps running; read the rest with read_terminal_output since next_seq."),
                    "wait_for": strProp("Optional regular expression. Return as soon as the command's output matches it, e.g. 'listening on port \\d+' for a server that keeps running. 'wait_for_matched' says whether it did."),
                    "allow_busy": boolProp("If true, type the command even while another program is running, e.g. into a Python prompt or an ssh session started inside this terminal (default: false)."),
                    "include_screen_tail": boolProp("If true, also return 'screen_tail', the last 40 lines of the screen. They can show earlier work, including secrets (default: false)."),
                ],
                required: ["command"]
            ),
            tool(
                name: "broadcast_to_group",
                description: "Send a command simultaneously to all active (running) terminals in a target group.",
                properties: [
                    "group": strProp("Target group name."),
                    "command": strProp("Command string to broadcast."),
                    "exclude": .object([
                        "type": .string("array"),
                        "items": .object(["type": .string("string")]),
                        "description": .string("Optional list of terminal unique names to exclude."),
                    ]),
                ],
                required: ["group", "command"]
            ),
            tool(
                name: "list_special_keys",
                description: "List the 3 ephemeral (in-memory only) special key slots (1, 2, 3) configured in zdmcpterm with their labels, configured state, and current MCP authorization status. Secret values are never exposed.",
                properties: [:],
                required: []
            ),
            tool(
                name: "send_special_key",
                description: "Inject the in-memory value of special key slot 1, 2, or 3 (such as a sudo/root password, hash secret, or special phrase registered in zdmcpterm's toolbar) directly into a live terminal session. Secret values are never returned to MCP. The first time MCP requests a special key slot (or after expiration), an approval dialog asks the user how long MCP may use that key.",
                properties: [
                    "slot": intProp("Special key slot number (1, 2, or 3)."),
                    "session_id": strProp("Exact live session UUID or 8-char short_id (preferred so split panes never mix)."),
                    "terminal_id": strProp("Alias for session_id (or profile UUID)."),
                    "unique_name": strProp("Unique name of the terminal (fails if multiple sessions are open for that profile)."),
                    "press_enter": boolProp("Optional override for whether to send Enter (CR) after the special key value. Defaults to the slot's configured setting."),
                ],
                required: ["slot"]
            ),
            tool(
                name: "request_terminal_approval",
                description: "Request advance MCP control approval for a terminal before starting a multi-step automation task (such as SSH package installation or reboots), without executing any command yet. Returns immediately if already approved. Does not authorize special keys (use request_special_key_approval separately).",
                properties: [
                    "session_id": strProp("Optional live session UUID or 8-char short_id."),
                    "terminal_id": strProp("Optional profile or session UUID or 8-char short_id."),
                    "unique_name": strProp("Optional unique name of the terminal profile."),
                    "reason": strProp("Optional human-readable summary of the planned work to display in the approval dialog."),
                    "duration_minutes": intProp("Optional suggested temporary approval duration in minutes (1-480). Defaults to the app's configured temporary approval duration."),
                ],
                required: []
            ),
            tool(
                name: "request_special_key_approval",
                description: "Request advance user authorization for MCP to use ephemeral special key slot 1, 2, or 3 without typing the secret into any terminal yet. Completely independent from general terminal MCP approval. Returns immediately if the slot already has an active grant.",
                properties: [
                    "slot": intProp("Special key slot number (1, 2, or 3)."),
                    "reason": strProp("Optional human-readable explanation of why this special key will be needed."),
                    "duration_minutes": intProp("Optional suggested authorization duration in minutes (1-480, default: 60)."),
                    "session_id": strProp("Optional target live session UUID or 8-char short_id for display context."),
                    "terminal_id": strProp("Optional target profile or session UUID or 8-char short_id for display context."),
                    "unique_name": strProp("Optional target terminal unique name for display context."),
                ],
                required: ["slot"]
            ),
            tool(
                name: "list_terminal_snapshots",
                description: "List saved group & terminal inventory snapshots stored in zdmcpterm (name, path, updated_at, group_count, terminal_count).",
                properties: [:],
                required: []
            ),
            tool(
                name: "export_terminals",
                description: "Save/export registered terminal groups and terminal profiles to a named snapshot, an external JSON file, and/or return the portable JSON payload.",
                properties: [
                    "snapshot_name": strProp("Optional snapshot name to save inside zdmcpterm's snapshots folder (e.g., 'prod-servers', 'backup-2026')."),
                    "file_path": strProp("Optional file path to save the exported JSON file (supports '~/' expansion)."),
                    "groups": .object([
                        "type": .string("array"),
                        "items": .object(["type": .string("string")]),
                        "description": .string("Optional list of group names to export. Exports all groups when omitted."),
                    ]),
                    "include_json": boolProp("Whether to include the full exported JSON object in the tool response (defaults to true when neither snapshot_name nor file_path is set)."),
                ],
                required: []
            ),
            tool(
                name: "import_terminals",
                description: "Load/import terminal groups and terminal profiles from a saved snapshot_name, a JSON file_path, or an inline JSON string. Supports 'merge_update' (default), 'merge_skip', or 'replace'.",
                properties: [
                    "snapshot_name": strProp("Optional saved snapshot name to load (see list_terminal_snapshots)."),
                    "file_path": strProp("Optional path to an exported JSON file (or workspace.json backup) to load."),
                    "json": strProp("Optional inline JSON string in zdmcpterm-inventory format."),
                    "mode": enumProp("Import strategy: 'merge_update' (update matching names & add new), 'merge_skip' (only add new), or 'replace' (replace entire list).", ["merge_update", "merge_skip", "replace"]),
                ],
                required: []
            ),
            tool(
                name: "reset_terminals",
                description: "Reset registered terminal groups and terminal profiles back to the initial default state ('Local' group with 'local-main', and an empty 'SSH' group). Automatically saves a recovery snapshot before resetting unless save_backup is false.",
                properties: [
                    "save_backup": boolProp("Whether to save an automatic recovery snapshot before resetting (default: true)."),
                ],
                required: []
            ),
        ]
    }

    public static func allResources() -> [JSONValue] {
        [
            .object([
                "uri": .string("zdmcpterm://groups"),
                "name": .string("Terminal Groups & Profiles"),
                "description": .string("JSON overview of all terminal groups, saved profiles, and live statuses."),
                "mimeType": .string("application/json"),
            ]),
        ]
    }

    public static func allResourceTemplates() -> [JSONValue] {
        [
            .object([
                "uriTemplate": .string("zdmcpterm://terminals/{unique_name}/screen"),
                "name": .string("Terminal Live Screen"),
                "description": .string("Current rendered screen snapshot of the named terminal."),
                "mimeType": .string("text/plain"),
            ]),
            .object([
                "uriTemplate": .string("zdmcpterm://terminals/{unique_name}/log"),
                "name": .string("Terminal Output Log"),
                "description": .string("Recent ANSI-stripped output ring buffer of the named terminal."),
                "mimeType": .string("text/plain"),
            ]),
        ]
    }

    private static func tool(
        name: String,
        description: String,
        properties: [String: JSONValue],
        required: [String]
    ) -> JSONValue {
        .object([
            "name": .string(name),
            "description": .string(description),
            "inputSchema": .object([
                "type": .string("object"),
                "properties": .object(properties),
                "required": .array(required.map { .string($0) }),
            ]),
        ])
    }

    private static func strProp(_ description: String) -> JSONValue {
        .object(["type": .string("string"), "description": .string(description)])
    }

    private static func intProp(_ description: String) -> JSONValue {
        .object(["type": .string("integer"), "description": .string(description)])
    }

    private static func numProp(_ description: String) -> JSONValue {
        .object(["type": .string("number"), "description": .string(description)])
    }

    private static func boolProp(_ description: String) -> JSONValue {
        .object(["type": .string("boolean"), "description": .string(description)])
    }

    private static func enumProp(_ description: String, _ values: [String]) -> JSONValue {
        .object([
            "type": .string("string"),
            "description": .string(description),
            "enum": .array(values.map { .string($0) }),
        ])
    }
}
