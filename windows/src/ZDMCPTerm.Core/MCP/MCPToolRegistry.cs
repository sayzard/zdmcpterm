using ZDMCPTerm.Core.Json;

namespace ZDMCPTerm.Core.MCP;

/// <summary>
/// Port of the macOS <c>MCPToolRegistry</c>: the tools, resources and resource templates the server lists. The text
/// is the macOS text (pinned by <c>Tests/Fixtures/mcp/wire-macos.json</c>) except where Windows behaves differently:
/// see <see cref="WindowsDescriptions"/>.
/// </summary>
public static class MCPToolRegistry
{
    private const string ShellDescription =
        "Optional local shell executable path or program name found in the system folders or PATH "
        + "(default: PowerShell 7 if installed, else Windows PowerShell).";

    private const string InputTextDescription =
        "UTF-8 text to write to the terminal. A line feed (\"\\n\" or \"\\r\\n\") is sent as Enter (\"\\r\"), since Windows "
        + "consoles end a line only there; use key 'lf' to send a line feed itself.";

    /// <summary>Descriptions that differ from macOS, by tool and property: what clients are told about Windows.</summary>
    public static IReadOnlyDictionary<(string Tool, string Property), string> WindowsDescriptions { get; } =
        new Dictionary<(string, string), string>
        {
            [("create_terminal", "shell")] = ShellDescription,
            [("send_input", "text")] = InputTextDescription,
        };

    public static ValueList<JSONValue> AllTools() =>
    [
        Tool(
            "list_groups",
            "List all terminal groups in zdmcpterm along with terminal counts and member unique names.",
            new JSONObject(),
            []
        ),
        Tool(
            "list_terminals",
            "List terminals managed by zdmcpterm. Each live session includes 'title' (the name shown on its tab in the app) and 'custom_title' (the name the user gave the tab, or null), 'busy' (whether a program is running in it; null when that cannot be known, as for most SSH sessions) and 'foreground_process' (that program's name, for local sessions). Filter optionally by group name, running status, or kind (local/ssh).",
            new JSONObject
            {
                ["group"] = StrProp("Optional group name to filter by (case-insensitive)."),
                ["status"] = EnumProp("Optional status filter.", ["idle", "connecting", "running", "awaiting_approval", "disconnected"]),
                ["kind"] = EnumProp("Optional terminal kind filter.", ["local", "ssh"]),
            },
            []
        ),
        Tool(
            "create_terminal",
            "Create a new local or SSH terminal profile with a globally unique name inside a group.",
            new JSONObject
            {
                ["unique_name"] = StrProp("Globally unique name for the terminal (e.g., 'prod-api-1', 'local-dev')."),
                ["group"] = StrProp("Target group name. Created automatically if it does not exist."),
                ["kind"] = EnumProp("Terminal type: 'local' or 'ssh'.", ["local", "ssh"]),
                ["shell"] = StrProp(ShellDescription),
                ["working_dir"] = StrProp("Optional initial working directory path."),
                ["startup_command"] = StrProp("Optional command to run immediately after connecting."),
                ["ssh_host"] = StrProp("SSH host or ~/.ssh/config Host alias (required when kind is 'ssh')."),
                ["ssh_port"] = IntProp("SSH port (default: 22)."),
                ["ssh_user"] = StrProp("Optional SSH username."),
                ["ssh_identity_file"] = StrProp("Optional path to SSH private key file."),
                ["ssh_proxy_jump"] = StrProp("Optional SSH ProxyJump bastion host."),
                ["use_ssh_config_alias"] = BoolProp("If true, invoke 'ssh <ssh_host>' directly to inherit ~/.ssh/config options."),
                ["open_now"] = BoolProp("If true (default), open a tab and start the session immediately."),
                ["focus"] = BoolProp("If true, switch UI focus to this tab (default: false to avoid interrupting user)."),
            },
            ["unique_name", "group", "kind"]
        ),
        Tool(
            "open_terminal",
            "Open and connect an existing saved terminal profile by terminal_id or unique_name. Set new_session=true to open an additional independent session/split for the same host. Waits until an SSH session is connected, asks for input (requires_interaction, interaction_prompt) or fails. Returns session_id/terminal_id.",
            new JSONObject
            {
                ["terminal_id"] = StrProp("Saved profile UUID or 8-char short_id."),
                ["unique_name"] = StrProp("Unique name of the terminal profile to open."),
                ["new_session"] = BoolProp("If true, always spawn a brand-new independent SSH/local session even if one is already running (default: false)."),
                ["wait_until_connected"] = BoolProp("If true (default), wait until the remote shell is connected or an interactive prompt/error occurs. If false, return at once, possibly with status 'connecting'."),
                ["timeout_seconds"] = NumProp("Maximum wait time in seconds when wait_until_connected is true (default: 30, min: 1, max: 600)."),
                ["focus"] = BoolProp("If true, switch UI focus to this tab (default: false)."),
            },
            []
        ),
        Tool(
            "reconnect_terminal",
            "Reconnect a disconnected (or active) terminal session in-place while preserving its session_id, tab, and split pane. Supports automatic retry polling until SSH finishes booting/reconnecting — ideal for automating remote Linux reboots and full system installations.",
            new JSONObject
            {
                ["session_id"] = StrProp("Exact live/disconnected session UUID or 8-char short_id to reconnect in-place (preferred)."),
                ["terminal_id"] = StrProp("Alias for session_id (or saved profile UUID)."),
                ["unique_name"] = StrProp("Unique name of the terminal profile (used if session_id/terminal_id is omitted)."),
                ["wait_until_connected"] = BoolProp("If true (default), wait and automatically retry transient SSH errors until the remote shell is connected (or an interactive prompt/fatal error occurs)."),
                ["timeout_seconds"] = NumProp("Total retry/wait timeout in seconds when wait_until_connected is true (default: 120, min: 2, max: 600)."),
                ["retry_interval_seconds"] = NumProp("Seconds to wait between reconnect attempts after a failed attempt (default: 3, min: 0.5, max: 30)."),
                ["initial_delay_seconds"] = NumProp("Optional seconds to wait before the first reconnect attempt, e.g. 5s right after issuing 'reboot' (default: 0, max: 60)."),
                ["include_screen_tail"] = BoolProp("If true, also return 'screen_tail', the last 40 lines of the screen. They can show earlier work, including secrets (default: false)."),
                ["force"] = BoolProp("If true, force-restart even if the session is currently running (default: false)."),
                ["focus"] = BoolProp("If true, switch UI focus to this tab (default: false)."),
            },
            []
        ),
        Tool(
            "close_terminal",
            "Disconnect and close a specific live session (by session_id/terminal_id) or all sessions of a profile (by unique_name).",
            new JSONObject
            {
                ["session_id"] = StrProp("Exact live session UUID or 8-char short_id to close only that pane/tab."),
                ["terminal_id"] = StrProp("Alias for session_id (or profile UUID to close all sessions of that profile)."),
                ["unique_name"] = StrProp("Unique name of the terminal profile (used if session_id/terminal_id is omitted)."),
                ["delete_profile"] = BoolProp("If true, also remove the saved profile from the sidebar (default: false)."),
            },
            []
        ),
        Tool(
            "rename_terminal",
            "Rename a terminal profile's unique name (globally unique) and/or move it to another group.",
            new JSONObject
            {
                ["terminal_id"] = StrProp("Profile or live session UUID or 8-char short_id."),
                ["unique_name"] = StrProp("Current unique name of the terminal (used if terminal_id is omitted)."),
                ["new_unique_name"] = StrProp("Optional new globally unique name."),
                ["new_group"] = StrProp("Optional target group name to move the terminal into."),
            },
            []
        ),
        Tool(
            "read_terminal_screen",
            "Read the current rendered screen (Ghostty viewport) and scrollback of a specific live session by session_id/terminal_id (required when multiple splits exist for the same host) or unique_name.",
            new JSONObject
            {
                ["session_id"] = StrProp("Exact live session UUID or 8-char short_id (preferred)."),
                ["terminal_id"] = StrProp("Alias for session_id (or profile UUID)."),
                ["unique_name"] = StrProp("Unique name of the terminal (used if only 1 session is open)."),
                ["lines"] = IntProp("Maximum number of lines to return (default: 100)."),
                ["include_ansi"] = BoolProp("Include raw ANSI escape sequences (default: false)."),
            },
            []
        ),
        Tool(
            "read_focused_terminal",
            "Read the live session the user is looking at: the focused pane of the selected tab. Returns its screen and scrollback, tab title, group, and, for local sessions, the shell's current working directory. Returns focused=false when no tab is open.",
            new JSONObject
            {
                ["lines"] = IntProp("Maximum number of lines to return (default: 200)."),
            },
            []
        ),
        Tool(
            "read_terminal_output",
            "Read incremental terminal output since a monotonic sequence number (since_seq) of a specific live session.",
            new JSONObject
            {
                ["session_id"] = StrProp("Exact live session UUID or 8-char short_id (preferred)."),
                ["terminal_id"] = StrProp("Alias for session_id (or profile UUID)."),
                ["unique_name"] = StrProp("Unique name of the terminal (used if only 1 session is open)."),
                ["since_seq"] = IntProp("Last sequence number previously received (0 to read entire ring buffer)."),
                ["strip_ansi"] = BoolProp("Strip ANSI escape codes (default: true)."),
            },
            []
        ),
        Tool(
            "send_input",
            "Send raw text and/or a control key to a specific live session by session_id/terminal_id (strictly prevents mixing split panes) or unique_name. Returns SESSION_DISCONNECTED error if the connection dropped (use reconnect_terminal to recover).",
            new JSONObject
            {
                ["session_id"] = StrProp("Exact live session UUID or 8-char short_id (preferred so split panes never mix)."),
                ["terminal_id"] = StrProp("Alias for session_id (or profile UUID)."),
                ["unique_name"] = StrProp("Unique name of the terminal (fails if multiple sessions are open for that profile)."),
                ["text"] = StrProp(InputTextDescription),
                ["key"] = StrProp("Optional special key name (enter, tab, escape, backspace, ctrl+c, ctrl+d, up, down, left, right)."),
            },
            []
        ),
        Tool(
            "run_command",
            "Run a shell command in a specific live session identified by session_id/terminal_id (preferred) or unique_name, wait until it ends (or timeout_seconds passes), and return its output. 'completed' is true when the command ended, false when it is still running, and null when that cannot be known: an SSH session whose remote shell does not send OSC 133 marks returns once its output pauses for a moment, so use wait_for there for slow commands. 'command_exit_code' is the command's own exit code (null when the shell did not report it); 'exit_code' is the session's, after a disconnect. 'truncated' is true when the start of a very long output was lost. Fails with TERMINAL_BUSY, sending nothing, when another program is running in the terminal. If the command causes a disconnect (e.g., reboot), call reconnect_terminal to wait for the host to come back online.",
            new JSONObject
            {
                ["session_id"] = StrProp("Exact live session UUID or 8-char short_id (preferred so split panes never mix)."),
                ["terminal_id"] = StrProp("Alias for session_id (or profile UUID)."),
                ["unique_name"] = StrProp("Unique name of the terminal (fails if multiple sessions are open for that profile)."),
                ["command"] = StrProp("Command string to execute."),
                ["timeout_seconds"] = NumProp("Maximum wait time in seconds (default: 5, max: 60). A command that is still running then keeps running; read the rest with read_terminal_output since next_seq."),
                ["wait_for"] = StrProp("Optional regular expression. Return as soon as the command's output matches it, e.g. 'listening on port \\d+' for a server that keeps running. 'wait_for_matched' says whether it did."),
                ["allow_busy"] = BoolProp("If true, type the command even while another program is running, e.g. into a Python prompt or an ssh session started inside this terminal (default: false)."),
                ["include_screen_tail"] = BoolProp("If true, also return 'screen_tail', the last 40 lines of the screen. They can show earlier work, including secrets (default: false)."),
            },
            ["command"]
        ),
        Tool(
            "broadcast_to_group",
            "Send a command simultaneously to all active (running) terminals in a target group.",
            new JSONObject
            {
                ["group"] = StrProp("Target group name."),
                ["command"] = StrProp("Command string to broadcast."),
                ["exclude"] = new JSONObject
                {
                    ["type"] = "array",
                    ["items"] = new JSONObject { ["type"] = "string" },
                    ["description"] = "Optional list of terminal unique names to exclude.",
                },
            },
            ["group", "command"]
        ),
        Tool(
            "list_special_keys",
            "List the 3 ephemeral (in-memory only) special key slots (1, 2, 3) configured in zdmcpterm with their labels, configured state, and current MCP authorization status. Secret values are never exposed.",
            new JSONObject(),
            []
        ),
        Tool(
            "send_special_key",
            "Inject the in-memory value of special key slot 1, 2, or 3 (such as a sudo/root password, hash secret, or special phrase registered in zdmcpterm's toolbar) directly into a live terminal session. Secret values are never returned to MCP. The first time MCP requests a special key slot (or after expiration), an approval dialog asks the user how long MCP may use that key.",
            new JSONObject
            {
                ["slot"] = IntProp("Special key slot number (1, 2, or 3)."),
                ["session_id"] = StrProp("Exact live session UUID or 8-char short_id (preferred so split panes never mix)."),
                ["terminal_id"] = StrProp("Alias for session_id (or profile UUID)."),
                ["unique_name"] = StrProp("Unique name of the terminal (fails if multiple sessions are open for that profile)."),
                ["press_enter"] = BoolProp("Optional override for whether to send Enter (CR) after the special key value. Defaults to the slot's configured setting."),
            },
            ["slot"]
        ),
        Tool(
            "request_terminal_approval",
            "Request advance MCP control approval for a terminal before starting a multi-step automation task (such as SSH package installation or reboots), without executing any command yet. Returns immediately if already approved. Does not authorize special keys (use request_special_key_approval separately).",
            new JSONObject
            {
                ["session_id"] = StrProp("Optional live session UUID or 8-char short_id."),
                ["terminal_id"] = StrProp("Optional profile or session UUID or 8-char short_id."),
                ["unique_name"] = StrProp("Optional unique name of the terminal profile."),
                ["reason"] = StrProp("Optional human-readable summary of the planned work to display in the approval dialog."),
                ["duration_minutes"] = IntProp("Optional suggested temporary approval duration in minutes (1-480). Defaults to the app's configured temporary approval duration."),
            },
            []
        ),
        Tool(
            "request_special_key_approval",
            "Request advance user authorization for MCP to use ephemeral special key slot 1, 2, or 3 without typing the secret into any terminal yet. Completely independent from general terminal MCP approval. Returns immediately if the slot already has an active grant.",
            new JSONObject
            {
                ["slot"] = IntProp("Special key slot number (1, 2, or 3)."),
                ["reason"] = StrProp("Optional human-readable explanation of why this special key will be needed."),
                ["duration_minutes"] = IntProp("Optional suggested authorization duration in minutes (1-480, default: 60)."),
                ["session_id"] = StrProp("Optional target live session UUID or 8-char short_id for display context."),
                ["terminal_id"] = StrProp("Optional target profile or session UUID or 8-char short_id for display context."),
                ["unique_name"] = StrProp("Optional target terminal unique name for display context."),
            },
            ["slot"]
        ),
        Tool(
            "list_terminal_snapshots",
            "List saved group & terminal inventory snapshots stored in zdmcpterm (name, path, updated_at, group_count, terminal_count).",
            new JSONObject(),
            []
        ),
        Tool(
            "export_terminals",
            "Save/export registered terminal groups and terminal profiles to a named snapshot, an external JSON file, and/or return the portable JSON payload.",
            new JSONObject
            {
                ["snapshot_name"] = StrProp("Optional snapshot name to save inside zdmcpterm's snapshots folder (e.g., 'prod-servers', 'backup-2026')."),
                ["file_path"] = StrProp("Optional file path to save the exported JSON file (supports '~/' expansion)."),
                ["groups"] = new JSONObject
                {
                    ["type"] = "array",
                    ["items"] = new JSONObject { ["type"] = "string" },
                    ["description"] = "Optional list of group names to export. Exports all groups when omitted.",
                },
                ["include_json"] = BoolProp("Whether to include the full exported JSON object in the tool response (defaults to true when neither snapshot_name nor file_path is set)."),
            },
            []
        ),
        Tool(
            "import_terminals",
            "Load/import terminal groups and terminal profiles from a saved snapshot_name, a JSON file_path, or an inline JSON string. Supports 'merge_update' (default), 'merge_skip', or 'replace'.",
            new JSONObject
            {
                ["snapshot_name"] = StrProp("Optional saved snapshot name to load (see list_terminal_snapshots)."),
                ["file_path"] = StrProp("Optional path to an exported JSON file (or workspace.json backup) to load."),
                ["json"] = StrProp("Optional inline JSON string in zdmcpterm-inventory format."),
                ["mode"] = EnumProp("Import strategy: 'merge_update' (update matching names & add new), 'merge_skip' (only add new), or 'replace' (replace entire list).", ["merge_update", "merge_skip", "replace"]),
            },
            []
        ),
        Tool(
            "reset_terminals",
            "Reset registered terminal groups and terminal profiles back to the initial default state ('Local' group with 'local-main', and an empty 'SSH' group). Automatically saves a recovery snapshot before resetting unless save_backup is false.",
            new JSONObject
            {
                ["save_backup"] = BoolProp("Whether to save an automatic recovery snapshot before resetting (default: true)."),
            },
            []
        ),
    ];

    public static ValueList<JSONValue> AllResources() =>
    [
        new JSONObject
        {
            ["uri"] = "zdmcpterm://groups",
            ["name"] = "Terminal Groups & Profiles",
            ["description"] = "JSON overview of all terminal groups, saved profiles, and live statuses.",
            ["mimeType"] = "application/json",
        },
    ];

    public static ValueList<JSONValue> AllResourceTemplates() =>
    [
        new JSONObject
        {
            ["uriTemplate"] = "zdmcpterm://terminals/{unique_name}/screen",
            ["name"] = "Terminal Live Screen",
            ["description"] = "Current rendered screen snapshot of the named terminal.",
            ["mimeType"] = "text/plain",
        },
        new JSONObject
        {
            ["uriTemplate"] = "zdmcpterm://terminals/{unique_name}/log",
            ["name"] = "Terminal Output Log",
            ["description"] = "Recent ANSI-stripped output ring buffer of the named terminal.",
            ["mimeType"] = "text/plain",
        },
    ];

    private static JSONValue Tool(string name, string description, JSONObject properties, string[] required) =>
        new JSONObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JSONObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = ValueList<JSONValue>.From(required.Select(value => (JSONValue)value)),
            },
        };

    private static JSONObject StrProp(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JSONObject IntProp(string description) => new() { ["type"] = "integer", ["description"] = description };

    private static JSONObject NumProp(string description) => new() { ["type"] = "number", ["description"] = description };

    private static JSONObject BoolProp(string description) => new() { ["type"] = "boolean", ["description"] = description };

    private static JSONObject EnumProp(string description, string[] values) => new()
    {
        ["type"] = "string",
        ["description"] = description,
        ["enum"] = ValueList<JSONValue>.From(values.Select(value => (JSONValue)value)),
    };
}
