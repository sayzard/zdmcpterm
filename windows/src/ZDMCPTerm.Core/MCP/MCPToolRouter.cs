using System.Globalization;
using System.Text;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;
using static System.FormattableString;

namespace ZDMCPTerm.Core.MCP;

/// <summary>
/// Port of the macOS <c>MCPToolRouter</c>: answers MCP requests (tools, resources) against the workspace, the live
/// sessions and the approval managers. Tool results are pretty-printed JSON with sorted keys, as on macOS.
/// </summary>
/// <remarks>
/// Calls may overlap: on macOS they interleave on the main actor while one awaits an approval. Risk evaluation runs
/// on the thread pool (one pattern can take up to <see cref="CommandRiskClassifier.MatchTimeout"/>), so a host can
/// run the router on its UI thread.
/// </remarks>
public sealed partial class MCPToolRouter
{
    private readonly WorkspaceStore _store;
    private readonly ITerminalSessionManager _sessions;
    private readonly MCPApprovalManager _approvals;
    private readonly SpecialKeyStore _specialKeys;
    private readonly SpecialKeyApprovalManager _specialKeyApprovals;
    private readonly TimeProvider _time;
    private readonly Lock _pendingInputGate = new();
    private readonly Dictionary<Guid, string> _pendingInputBySession = [];

    public MCPToolRouter(
        WorkspaceStore store,
        ITerminalSessionManager sessionManager,
        MCPApprovalManager approvalManager,
        SpecialKeyStore? specialKeyStore = null,
        SpecialKeyApprovalManager? specialKeyApprovalManager = null,
        TimeProvider? time = null)
    {
        _store = store;
        _sessions = sessionManager;
        _approvals = approvalManager;
        _specialKeys = specialKeyStore ?? new SpecialKeyStore();
        _specialKeyApprovals = specialKeyApprovalManager ?? new SpecialKeyApprovalManager();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Whether command text (<c>send_input</c> text, <c>run_command</c>, <c>broadcast_to_group</c>) is sent with each
    /// line feed as Enter (<see cref="ConsoleLineEnds"/>). On macOS the terminal driver ends a line at "\r" or "\n";
    /// a Windows console only at "\r", and it drops a "\n" inside a line, which would join lines the risk check saw
    /// apart. Approval previews and the risk check use the text as sent by the client. A <c>key</c> of <c>lf</c> and
    /// special key values are sent as they are.
    /// </summary>
    public bool LineFeedsAsEnter { get; init; } = OperatingSystem.IsWindows();

    /// <summary>Command text as the session should receive it (see <see cref="LineFeedsAsEnter"/>).</summary>
    private string ForConsole(string text) => LineFeedsAsEnter ? ConsoleLineEnds.EnterForLineFeeds(text) : text;

    // The line typed so far: text sent with send_input since the session's last line end. The shell runs it in
    // front of whatever comes next, so every command check sees it too. It stays when a command is refused (the
    // shell still holds it) and is dropped only at a line end or ctrl+c. Ctrl+U and ctrl+D do not count: cmd and
    // Windows PowerShell type them into the line (checked on Windows), so dropping it there would let the rest of a
    // command through unchecked. Keeping text the shell has discarded only asks for approval more often. The line is
    // kept whole (macOS keeps its last 2048 characters, so padding could push a command name out of the check);
    // input that would leave a longer line than MaxTypedLineLength is refused.

    /// <summary>The longest line typed so far that <c>send_input</c> leaves unfinished, in UTF-16 units.</summary>
    internal const int MaxTypedLineLength = 65_536;

    private string TypedLine(Guid sessionId)
    {
        lock (_pendingInputGate) return _pendingInputBySession.GetValueOrDefault(sessionId) ?? "";
    }

    private void SetTypedLine(Guid sessionId, string line)
    {
        lock (_pendingInputGate)
        {
            if (line.Length == 0) _pendingInputBySession.Remove(sessionId);
            else _pendingInputBySession[sessionId] = line;
        }
    }

    /// <summary>What is left on the line after <paramref name="text"/> is typed: the part after its last line end.</summary>
    private static string AfterLastLineEnd(string text) => text[(text.LastIndexOfAny(['\r', '\n']) + 1)..];

    /// <summary>Keys that end the line being typed (<c>ctrl+c</c> discards it in a shell).</summary>
    private static bool EndsTypedLine(string? normalizedKey) => normalizedKey is "enter" or "return" or "ctrl+c";

    /// <summary>Answers one JSON-RPC request; <c>null</c> for a notification (no id, method <c>notifications/…</c>).</summary>
    public async Task<JSONRPCResponse?> HandleAsync(JSONRPCRequest request)
    {
        if (request.Id is null && SwiftText.HasPrefix(request.Method, "notifications/")) return null;

        switch (request.Method)
        {
            case "initialize":
                return new JSONRPCResponse(request.Id, new JSONObject
                {
                    ["protocolVersion"] = MCPConstants.ProtocolVersion,
                    ["capabilities"] = new JSONObject
                    {
                        ["tools"] = new JSONObject { ["listChanged"] = true },
                        ["resources"] = new JSONObject { ["subscribe"] = false, ["listChanged"] = true },
                    },
                    ["serverInfo"] = new JSONObject
                    {
                        ["name"] = MCPConstants.ServerName,
                        ["version"] = MCPConstants.ServerVersion,
                    },
                });

            case "ping":
                return new JSONRPCResponse(request.Id, new JSONObject());

            case "tools/list":
                return new JSONRPCResponse(request.Id, new JSONObject { ["tools"] = MCPToolRegistry.AllTools().ToValueList() });

            case "resources/list":
                var resources = MCPToolRegistry.AllResources().ToList();
                foreach (var profile in _store.Profiles)
                {
                    resources.Add(new JSONObject
                    {
                        ["uri"] = $"zdmcpterm://terminals/{PercentEncodePath(profile.UniqueName)}/screen",
                        ["name"] = $"{profile.UniqueName} (Screen)",
                        ["description"] = $"Current live screen of '{profile.UniqueName}'",
                        ["mimeType"] = "text/plain",
                    });
                }
                return new JSONRPCResponse(request.Id, new JSONObject { ["resources"] = resources.ToValueList() });

            case "resources/templates/list":
                return new JSONRPCResponse(request.Id, new JSONObject
                {
                    ["resourceTemplates"] = MCPToolRegistry.AllResourceTemplates().ToValueList(),
                });

            case "resources/read":
                return HandleResourceRead(request);

            case "tools/call":
                return await HandleToolCallAsync(request);

            default:
                return new JSONRPCResponse(request.Id, new JSONRPCErrorObject(-32601, $"Method not found: {request.Method}"));
        }
    }

    // Resources

    private JSONRPCResponse HandleResourceRead(JSONRPCRequest request)
    {
        JSONRPCResponse Failure(int code, string message) => new(request.Id, new JSONRPCErrorObject(code, message));

        if (request.Params?["uri"]?.StringValue is not { } uri) return Failure(-32602, "Missing required parameter 'uri'");

        if (uri == "zdmcpterm://groups") return new JSONRPCResponse(request.Id, Contents(uri, "application/json", BuildGroupsOverviewJSON()));

        const string terminalsPrefix = "zdmcpterm://terminals/";
        if (SwiftText.HasPrefix(uri, terminalsPrefix))
        {
            var parts = SplitOnce(uri[terminalsPrefix.Length..]);
            if (parts.Length != 2 || PercentDecode(parts[0]) is not { } key) return Failure(-32002, $"Terminal resource not found: {uri}");

            var byKey = ParseUuid(key) is { } uuid && _sessions.LiveSession(uuid) is not null ? "session_id" : "unique_name";
            if (!TryResolveLiveSession(new JSONObject { [byKey] = key }, out var target, out var error)) return Failure(-32002, error);
            try
            {
                string text;
                switch (parts[1])
                {
                    case "screen":
                        text = _sessions.ReadScreen(target.Session.Id, maxLines: 150, includeANSI: false).Text;
                        break;
                    case "log":
                        text = _sessions.ReadOutput(target.Session.Id, sinceSeq: 0, stripANSI: true).Text;
                        break;
                    default:
                        return Failure(-32002, $"Unknown terminal resource suffix: {parts[1]}");
                }
                return new JSONRPCResponse(request.Id, Contents(uri, "text/plain", _specialKeys.RedactSecrets(text)));
            }
            catch (Exception e)
            {
                return Failure(-32000, e.Message);
            }
        }

        return Failure(-32002, $"Resource not found: {uri}");
    }

    private static JSONObject Contents(string uri, string mimeType, string text) => new()
    {
        ["contents"] = Arr(new JSONObject { ["uri"] = uri, ["mimeType"] = mimeType, ["text"] = text }),
    };

    // Tool dispatch

    private async Task<JSONRPCResponse> HandleToolCallAsync(JSONRPCRequest request)
    {
        if (request.Params?["name"]?.StringValue is not { } toolName)
        {
            return new JSONRPCResponse(request.Id, new JSONRPCErrorObject(-32602, "Missing tool 'name'"));
        }
        var args = request.Params?["arguments"]?.ObjectValue ?? new JSONObject();
        var id = request.Id;

        return toolName switch
        {
            "list_groups" => ToolSuccess(id, BuildGroupsOverviewJSON()),
            "list_terminals" => HandleListTerminals(id, args),
            "create_terminal" => await HandleCreateTerminalAsync(id, args),
            "open_terminal" => await HandleOpenTerminalAsync(id, args),
            "reconnect_terminal" => await HandleReconnectTerminalAsync(id, args),
            "close_terminal" => await HandleCloseTerminalAsync(id, args),
            "rename_terminal" => await HandleRenameTerminalAsync(id, args),
            "read_terminal_screen" => HandleReadScreen(id, args),
            "read_focused_terminal" => HandleReadFocused(id, args),
            "read_terminal_output" => HandleReadOutput(id, args),
            "send_input" => await HandleSendInputAsync(id, args),
            "run_command" => await HandleRunCommandAsync(id, args),
            "broadcast_to_group" => await HandleBroadcastAsync(id, args),
            "list_special_keys" => HandleListSpecialKeys(id),
            "send_special_key" => await HandleSendSpecialKeyAsync(id, args),
            "request_terminal_approval" => await HandleRequestTerminalApprovalAsync(id, args),
            "request_special_key_approval" => await HandleRequestSpecialKeyApprovalAsync(id, args),
            "list_terminal_snapshots" => HandleListTerminalSnapshots(id),
            "export_terminals" => await HandleExportTerminalsAsync(id, args),
            "import_terminals" => await HandleImportTerminalsAsync(id, args),
            "reset_terminals" => await HandleResetTerminalsAsync(id, args),
            _ => ToolError(id, $"Unknown tool: {toolName}"),
        };
    }

    // Target resolution: a session id, terminal (profile) id, a prefix of either, or a unique name

    private sealed record ResolvedLiveSession(TerminalProfile Profile, LiveSessionSummary Session)
    {
        public string Label
        {
            get
            {
                var name = Session.SessionIndex > 1 ? Invariant($"{Profile.UniqueName} · #{Session.SessionIndex}") : Profile.UniqueName;
                return Session.CustomTitle is { } title ? $"{title} ({name}) [#{Session.ShortId}]" : $"{name} [#{Session.ShortId}]";
            }
        }
    }

    private static string PaneChoiceDescription(LiveSessionSummary session, TerminalProfile profile, string detail) =>
        Invariant($"pane #{session.SessionIndex} \"{session.Title(profile.UniqueName)}\": session_id={U(session.Id)} ({detail})");

    private static string? ExtractIdArg(JSONObject args)
    {
        foreach (var key in (ReadOnlySpan<string>)["session_id", "terminal_id"])
        {
            if (Str(args, key) is { } value && SwiftText.Trim(value) is { Length: > 0 } raw)
            {
                return SwiftText.HasPrefix(raw, "#") ? raw[1..] : raw;
            }
        }
        return null;
    }

    /// <summary>A saved profile from a profile id or prefix, a session id or prefix, or <c>unique_name</c>.</summary>
    private bool TryResolveProfile(JSONObject args, out TerminalProfile profile, out string error)
    {
        profile = null!;
        error = "";
        if (ExtractIdArg(args) is { } idText)
        {
            if (ParseUuid(idText) is { } uuid)
            {
                if (_store.ProfileById(uuid) is { } exact) return Found(exact, out profile);
                if (_sessions.LiveSession(uuid) is { } live && _store.ProfileById(live.ProfileId) is { } owner) return Found(owner, out profile);
                return Fail($"Terminal not found for id: {idText}", out error);
            }
            var lowered = SwiftText.Lower(idText);
            var liveMatches = _sessions.AllLiveSessions().Where(live => IdHasPrefix(live.Id, lowered)).ToList();
            if (liveMatches.Count == 1 && _store.ProfileById(liveMatches[0].ProfileId) is { } liveOwner) return Found(liveOwner, out profile);
            var profileMatches = _store.Profiles.Where(candidate => IdHasPrefix(candidate.Id, lowered)).ToList();
            if (profileMatches.Count == 1) return Found(profileMatches[0], out profile);
            if (profileMatches.Count > 1 || liveMatches.Count > 1)
            {
                return Fail($"Ambiguous id prefix '{idText}'. Provide full UUID.", out error);
            }
            return Fail($"Terminal not found for id: {idText}", out error);
        }

        if (Str(args, "unique_name") is { } rawName && SwiftText.Trim(rawName) is { Length: > 0 } uniqueName)
        {
            return _store.ProfileNamed(uniqueName) is { } named ? Found(named, out profile) : Fail($"Terminal not found: {uniqueName}", out error);
        }
        return Fail("Either 'session_id'/'terminal_id' or 'unique_name' is required.", out error);
    }

    /// <summary>Exactly one live session, so that split panes of one host are never mixed up.</summary>
    private bool TryResolveLiveSession(JSONObject args, out ResolvedLiveSession target, out string error)
    {
        target = null!;
        error = "";
        var allLive = _sessions.AllLiveSessions();

        if (ExtractIdArg(args) is { } idText)
        {
            if (ParseUuid(idText) is { } uuid)
            {
                if (_sessions.LiveSession(uuid) is { } live && _store.ProfileById(live.ProfileId) is { } owner)
                {
                    return Found(new ResolvedLiveSession(owner, live), out target);
                }
                // A profile id is unambiguous only while the profile has at most one session.
                if (_store.ProfileById(uuid) is { } profile) return TryPickUnambiguousLiveSession(profile, out target, out error);
                return Fail($"Live session not found for id: {idText}", out error);
            }

            var lowered = SwiftText.Lower(idText);
            var livePrefixMatches = allLive.Where(live => IdHasPrefix(live.Id, lowered)).ToList();
            if (livePrefixMatches.Count == 1 && _store.ProfileById(livePrefixMatches[0].ProfileId) is { } prefixOwner)
            {
                return Found(new ResolvedLiveSession(prefixOwner, livePrefixMatches[0]), out target);
            }
            if (livePrefixMatches.Count > 1)
            {
                var description = string.Join(", ", livePrefixMatches.Select(live => $"#{live.ShortId} ({U(live.Id)})"));
                return Fail($"Ambiguous session_id prefix '{idText}': {description}. Provide full session_id.", out error);
            }

            var profilePrefixMatches = _store.Profiles.Where(candidate => IdHasPrefix(candidate.Id, lowered)).ToList();
            if (profilePrefixMatches.Count == 1) return TryPickUnambiguousLiveSession(profilePrefixMatches[0], out target, out error);
            if (profilePrefixMatches.Count > 1)
            {
                return Fail($"Ambiguous terminal_id prefix '{idText}'. Provide full session_id.", out error);
            }
            return Fail($"Live session not found for id: {idText}", out error);
        }

        if (Str(args, "unique_name") is { } rawName && SwiftText.Trim(rawName) is { Length: > 0 } uniqueName)
        {
            return _store.ProfileNamed(uniqueName) is { } named
                ? TryPickUnambiguousLiveSession(named, out target, out error)
                : Fail($"Terminal not found: {uniqueName}", out error);
        }
        return Fail("Either 'session_id'/'terminal_id' (preferred) or 'unique_name' is required.", out error);
    }

    private bool TryPickUnambiguousLiveSession(TerminalProfile profile, out ResolvedLiveSession target, out string error)
    {
        target = null!;
        error = "";
        var sessions = _sessions.LiveSessions(profile.Id);
        var active = sessions.Where(session => session.Status.IsActive).ToList();
        var candidates = active.Count == 0 ? sessions : active;

        if (candidates.Count == 0) return Fail(new TerminalSessionError.NotRunning(profile.UniqueName).Message, out error);
        if (candidates.Count == 1) return Found(new ResolvedLiveSession(profile, candidates[0]), out target);

        var choices = string.Join("; ", candidates.Select(session =>
            PaneChoiceDescription(session, profile, Invariant($"#{session.ShortId}, {session.Cols}x{session.Rows}"))));
        return Fail(
            $"Multiple live split sessions are open for '{profile.UniqueName}'. Specify 'session_id' or 'terminal_id' to avoid mixing terminals: [{choices}]",
            out error);
    }

    private static bool Found<T>(T value, out T result)
    {
        result = value;
        return true;
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }

    // Security gate

    /// <summary>
    /// Evaluates a write against the policy and, when it needs confirmation, asks the user. <c>null</c> to go ahead,
    /// otherwise the error text for the client.
    /// </summary>
    private async Task<string?> CheckSecurityGateAsync(
        string toolName,
        string? command,
        TerminalProfile? profile,
        string targetName,
        string? targetGroup,
        TerminalKind? targetKind,
        bool isBroadcast = false,
        MCPAccessLevel? effectiveAccessOverride = null,
        IReadOnlyList<string>? extraRiskReasons = null)
    {
        var access = effectiveAccessOverride ?? (profile is null ? MCPAccessLevel.InheritPolicy : _store.EffectiveMCPAccess(profile));
        var temporaryGrant = _approvals.HasActiveTemporaryGrant(profile?.Id);
        var policy = _store.SecurityPolicy;
        var evaluation = await Task.Run(() => CommandRiskClassifier.Evaluate(
            toolName, command, targetKind, isBroadcast, access, policy, temporaryGrant, extraRiskReasons ?? [])).ConfigureAwait(true);

        switch (evaluation)
        {
            case CommandRiskEvaluation.Blocked blocked:
                Record(toolName, targetName, MCPActivityOutcome.Blocked, blocked.Reason, command);
                return $"MCP_ACCESS_DENIED: {blocked.Reason}";

            case CommandRiskEvaluation.RequiresConfirmation confirmation:
                var decision = await _approvals.RequestApprovalAsync(new MCPApprovalRequest
                {
                    ToolName = toolName,
                    TargetTerminalId = profile?.Id,
                    TargetName = targetName,
                    TargetGroup = targetGroup,
                    TargetKind = targetKind,
                    CommandPreview = command ?? "(empty)",
                    Reasons = confirmation.Reasons,
                    TimeoutSeconds = policy.ApprovalTimeoutSeconds,
                });
                switch (decision)
                {
                    case MCPApprovalDecision.ApprovedOnce:
                        Record(toolName, targetName, MCPActivityOutcome.Approved, L10n.Tr("router.gate.approved_once"), command);
                        return null;
                    case MCPApprovalDecision.ApprovedForSession session:
                        Record(toolName, targetName, MCPActivityOutcome.Approved, L10n.Tr("router.gate.approved_temp", session.Minutes), command);
                        return null;
                    case MCPApprovalDecision.ApprovedAlways:
                        Record(toolName, targetName, MCPActivityOutcome.Approved, L10n.Tr("router.gate.approved_always"), command);
                        return null;
                    case MCPApprovalDecision.Rejected rejected:
                        Record(toolName, targetName, MCPActivityOutcome.Rejected, rejected.Reason, command);
                        return $"USER_REJECTED: {rejected.Reason}";
                    default:
                        Record(toolName, targetName, MCPActivityOutcome.Rejected, L10n.Tr("router.gate.timeout_detail"), command);
                        return L10n.Tr("router.gate.timeout_err", _store.SecurityPolicy.ApprovalTimeoutSeconds);
                }

            default:
                if (_approvals.TemporaryGrantExpiration(profile?.Id) is null) _approvals.ConsumeSingleUseGrantIfNeeded(profile?.Id);
                return null;
        }
    }

    // Helpers

    private void Record(string toolName, string target, MCPActivityOutcome outcome, string detail, string? commandPreview = null) =>
        _approvals.RecordActivity(new MCPActivityEntry
        {
            ToolName = toolName,
            TargetDescription = target,
            CommandPreview = commandPreview,
            Outcome = outcome,
            Detail = detail,
        });

    private static JSONRPCResponse ToolSuccess(JSONRPCId? id, string json) => new(id, ToolResult(json, isError: false));

    private static JSONRPCResponse ToolError(JSONRPCId? id, string message) => new(id, ToolResult(message, isError: true));

    private static JSONObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = Arr(new JSONObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    /// <summary>Tool results as macOS writes them: pretty-printed with sorted keys.</summary>
    private static string EncodeJSON(JSONObject value) => ((JSONValue)value).ToJson(pretty: true);

    private static JSONValue Arr(params ReadOnlySpan<JSONValue> items) => ValueList.Create(items);

    private static JSONValue ArrOf(IEnumerable<JSONValue> items) => items.ToValueList();

    private static JSONValue Opt(long? value) => value is { } number ? number : JSONValue.Null.Instance;

    private static JSONValue Opt(bool? value) => value is { } flag ? flag : JSONValue.Null.Instance;

    private static string? Str(JSONObject args, string key) => args.GetValueOrDefault(key)?.StringValue;

    private static bool? Bool(JSONObject args, string key) => args.GetValueOrDefault(key)?.BoolValue;

    private static long? Int(JSONObject args, string key) => args.GetValueOrDefault(key)?.IntValue;

    private static double? Dbl(JSONObject args, string key) => args.GetValueOrDefault(key)?.DoubleValue;

    private static string? TrimmedStr(JSONObject args, string key) => Str(args, key) is { } value ? SwiftText.Trim(value) : null;

    /// <summary>An argument as a Swift <c>Int</c> clamped into <paramref name="min"/>…<paramref name="max"/>.</summary>
    private static int Clamp(long value, int min, int max) => (int)Math.Clamp(value, min, max);

    private static string U(Guid id) => SwiftText.UuidString(id);

    private static string Raw<TEnum>(TEnum value) where TEnum : struct, Enum => StrictEnumConverter<TEnum>.RawValue(value);

    /// <summary>Foundation's <c>UUID(uuidString:)</c>: exactly the 36-character form with dashes, any case.</summary>
    private static Guid? ParseUuid(string text) => text.Length == 36 && Guid.TryParseExact(text, "D", out var id) ? id : null;

    private static bool IdHasPrefix(Guid id, string loweredPrefix) =>
        SwiftText.Lower(U(id)).StartsWith(loweredPrefix, StringComparison.Ordinal);

    /// <summary><c>ISO8601DateFormatter</c>'s default form: UTC, whole seconds.</summary>
    private static string Iso8601(DateTimeOffset date) =>
        date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Seconds left until <paramref name="date"/>, rounded up, never negative.</summary>
    private long SecondsUntil(DateTimeOffset date) => Math.Max(0, (long)Math.Ceiling((date - _time.GetUtcNow()).TotalSeconds));

    private static bool IsRunning(TerminalSessionStatus status) => status is TerminalSessionStatus.Running;

    /// <summary>
    /// Swift's <c>split(separator: "/", maxSplits: 1)</c>: empty pieces are dropped, so leading slashes are skipped
    /// and a trailing one gives a single piece.
    /// </summary>
    private static string[] SplitOnce(string text)
    {
        var rest = text.TrimStart('/');
        if (rest.Length == 0) return [];
        var slash = rest.IndexOf('/');
        if (slash < 0) return [rest];
        var tail = rest[(slash + 1)..];
        return tail.Length == 0 ? [rest[..slash]] : [rest[..slash], tail];
    }

    private const string UrlPathAllowed = "!$&'()*+,-./:;=@_~";

    /// <summary>Foundation's <c>addingPercentEncoding(withAllowedCharacters: .urlPathAllowed)</c>.</summary>
    internal static string PercentEncodePath(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || UrlPathAllowed.Contains((char)b, StringComparison.Ordinal)) builder.Append((char)b);
            else builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Foundation's <c>removingPercentEncoding</c>: <c>null</c> for a broken escape or bytes that are not UTF-8.</summary>
    internal static string? PercentDecode(string text)
    {
        var bytes = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '%')
            {
                var end = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? i + 2 : i + 1;
                bytes.AddRange(Encoding.UTF8.GetBytes(text[i..end]));
                i = end - 1;
                continue;
            }
            if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2])) return null;
            bytes.Add(byte.Parse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            i += 2;
        }
        try
        {
            return StrictUtf8.GetString([.. bytes]);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
