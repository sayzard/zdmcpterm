using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;
using static System.FormattableString;

namespace ZDMCPTerm.Core.MCP;

// Live sessions: read the screen or output, send input, run a command, broadcast to a group.
public sealed partial class MCPToolRouter
{
    private JSONRPCResponse HandleReadScreen(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveLiveSession(args, out var target, out var error)) return ToolError(id, error);
        var maxLines = Clamp(Int(args, "lines") ?? 100, 1, 2000);
        var includeANSI = Bool(args, "include_ansi") ?? false;

        try
        {
            var snapshot = _sessions.ReadScreen(target.Session.Id, maxLines, includeANSI);
            Record("read_terminal_screen", target.Label, MCPActivityOutcome.Succeeded,
                L10n.Tr("router.read_screen.detail", snapshot.Cols, snapshot.Rows, snapshot.NextSeq));
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["terminal_id"] = U(target.Session.Id),
                ["session_id"] = U(target.Session.Id),
                ["profile_id"] = U(target.Profile.Id),
                ["session_index"] = target.Session.SessionIndex,
                ["short_id"] = target.Session.ShortId,
                ["unique_name"] = target.Profile.UniqueName,
                ["status"] = snapshot.Status.StatusString,
                ["connected"] = IsRunning(snapshot.Status),
                ["disconnected"] = snapshot.Status.IsDisconnected,
                ["exit_code"] = Opt(snapshot.Status.ExitCode),
                ["cols"] = snapshot.Cols,
                ["rows"] = snapshot.Rows,
                ["next_seq"] = (long)snapshot.NextSeq,
                ["screen"] = _specialKeys.RedactSecrets(snapshot.Text),
            }));
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }
    }

    /// <summary>
    /// The session the user is looking at: its screen, tab title and, for a local session, the working directory
    /// when known. Reading needs no approval, as for <c>read_terminal_screen</c>.
    /// </summary>
    private JSONRPCResponse HandleReadFocused(JSONRPCId? id, JSONObject args)
    {
        if (_sessions.FocusedSessionId is not { } sessionId
            || _sessions.LiveSession(sessionId) is not { } session
            || _store.ProfileById(session.ProfileId) is not { } profile)
        {
            return ToolSuccess(id, EncodeJSON(new JSONObject { ["focused"] = false }));
        }
        var maxLines = Clamp(Int(args, "lines") ?? 200, 1, 2000);
        var target = new ResolvedLiveSession(profile, session);

        try
        {
            var snapshot = _sessions.ReadScreen(sessionId, maxLines, includeANSI: false);
            var directory = profile.Kind == TerminalKind.Local ? _sessions.WorkingDirectory(sessionId) : null;
            Record("read_focused_terminal", target.Label, MCPActivityOutcome.Succeeded,
                L10n.Tr("router.read_screen.detail", snapshot.Cols, snapshot.Rows, snapshot.NextSeq));
            var entry = new JSONObject
            {
                ["focused"] = true,
                ["terminal_id"] = U(sessionId),
                ["session_id"] = U(sessionId),
                ["profile_id"] = U(profile.Id),
                ["session_index"] = session.SessionIndex,
                ["short_id"] = session.ShortId,
                ["unique_name"] = profile.UniqueName,
                ["title"] = session.Title(profile.UniqueName),
                ["custom_title"] = session.CustomTitle,
                ["group"] = _store.GroupById(profile.GroupId)?.Name ?? "Unknown",
                ["kind"] = Raw(profile.Kind),
                ["status"] = snapshot.Status.StatusString,
                ["working_directory"] = directory,
                ["cols"] = snapshot.Cols,
                ["rows"] = snapshot.Rows,
                ["next_seq"] = (long)snapshot.NextSeq,
                ["screen"] = _specialKeys.RedactSecrets(snapshot.Text),
            };
            AppendSSHFields(profile, entry);
            return ToolSuccess(id, EncodeJSON(entry));
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }
    }

    private JSONRPCResponse HandleReadOutput(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveLiveSession(args, out var target, out var error)) return ToolError(id, error);
        var sinceSeq = (ulong)Math.Max(0, Int(args, "since_seq") ?? 0);
        var stripANSI = Bool(args, "strip_ansi") ?? true;

        try
        {
            var output = _sessions.ReadOutput(target.Session.Id, sinceSeq, stripANSI);
            var liveStatus = _sessions.LiveSession(target.Session.Id)?.Status ?? target.Session.Status;
            Record("read_terminal_output", target.Label, MCPActivityOutcome.Succeeded, Invariant($"since_seq={sinceSeq} -> next_seq={output.NextSeq}"));
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["terminal_id"] = U(target.Session.Id),
                ["session_id"] = U(target.Session.Id),
                ["profile_id"] = U(target.Profile.Id),
                ["session_index"] = target.Session.SessionIndex,
                ["short_id"] = target.Session.ShortId,
                ["unique_name"] = target.Profile.UniqueName,
                ["status"] = liveStatus.StatusString,
                ["connected"] = IsRunning(liveStatus),
                ["disconnected"] = liveStatus.IsDisconnected,
                ["exit_code"] = Opt(liveStatus.ExitCode),
                ["output"] = _specialKeys.RedactSecrets(output.Text),
                ["next_seq"] = (long)output.NextSeq,
                ["truncated"] = output.Truncated,
            }));
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleSendInputAsync(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveLiveSession(args, out var target, out var error)) return ToolError(id, error);
        if (target.Session.Status is TerminalSessionStatus.Disconnected disconnected)
        {
            return ToolError(id, new TerminalSessionError.Disconnected(target.Label, disconnected.Code).Message);
        }

        var text = Str(args, "text");
        var key = Str(args, "key");
        if (text is null && key is null) return ToolError(id, "send_input requires 'text' or 'key'.");

        var payload = new List<byte>();
        if (text is not null) payload.AddRange(Encoding.UTF8.GetBytes(LineFeedsAsEnter ? EnterForLineFeeds(text) : text));
        if (key is not null)
        {
            if (TerminalControlKey.Encode(key) is not { } encoded) return ToolError(id, new TerminalSessionError.InvalidControlKey(key).Message);
            payload.AddRange(encoded);
        }

        var normalizedKey = key is null ? null : SwiftText.Lower(SwiftText.Trim(key));
        string priorBuffered;
        lock (_pendingInputGate) priorBuffered = _pendingInputBySession.GetValueOrDefault(target.Session.Id) ?? "";
        var combinedLine = priorBuffered + (text ?? "");
        var keyText = key is null ? null : $"<{key}>";
        var preview = string.Join(" ", new[] { text, keyText }.OfType<string>());
        var evaluationText = string.Join(" ", new[] { combinedLine.Length == 0 ? null : combinedLine, keyText }.OfType<string>());

        if (await CheckSecurityGateAsync(
                "send_input", evaluationText, target.Profile,
                targetName: target.Label, targetGroup: _store.GroupById(target.Profile.GroupId)?.Name, targetKind: target.Profile.Kind) is { } denial)
        {
            lock (_pendingInputGate) _pendingInputBySession.Remove(target.Session.Id);
            return ToolError(id, denial);
        }

        // As on macOS, a line break is a character of its own: "\r\n" is one character, so text that ends a line
        // with it does not count as submitting the line.
        var submitsOrInterrupts = (text is not null && SwiftText.Characters(text).Any(character => character is "\r" or "\n"))
            || normalizedKey is "enter" or "return" or "ctrl+c" or "ctrl+d" or "ctrl+u";
        lock (_pendingInputGate)
        {
            if (submitsOrInterrupts) _pendingInputBySession.Remove(target.Session.Id);
            else if (combinedLine.Length > 0) _pendingInputBySession[target.Session.Id] = SwiftText.Suffix(combinedLine, 2048);
        }

        try
        {
            _sessions.SendInput(target.Session.Id, [.. payload]);
            var liveStatus = _sessions.LiveSession(target.Session.Id)?.Status ?? target.Session.Status;
            Record("send_input", target.Label, MCPActivityOutcome.Succeeded, L10n.Tr("router.send_input.detail", payload.Count), preview);
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["sent"] = true,
                ["terminal_id"] = U(target.Session.Id),
                ["session_id"] = U(target.Session.Id),
                ["profile_id"] = U(target.Profile.Id),
                ["session_index"] = target.Session.SessionIndex,
                ["short_id"] = target.Session.ShortId,
                ["unique_name"] = target.Profile.UniqueName,
                ["status"] = liveStatus.StatusString,
                ["bytes"] = payload.Count,
            }));
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }
    }

    /// <summary>Text with each "\r\n" and each lone "\n" turned into "\r", as a terminal pastes text into a console.</summary>
    internal static string EnterForLineFeeds(string text) =>
        text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');

    private async Task<JSONRPCResponse> HandleRunCommandAsync(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveLiveSession(args, out var target, out var error)) return ToolError(id, error);
        if (target.Session.Status is TerminalSessionStatus.Disconnected disconnected)
        {
            return ToolError(id, new TerminalSessionError.Disconnected(target.Label, disconnected.Code).Message);
        }
        if (Str(args, "command") is not { } command) return ToolError(id, "run_command requires 'command'.");
        var timeout = Dbl(args, "timeout_seconds") ?? 5.0;

        if (await CheckSecurityGateAsync(
                "run_command", command, target.Profile,
                targetName: target.Label, targetGroup: _store.GroupById(target.Profile.GroupId)?.Name, targetKind: target.Profile.Kind) is { } denial)
        {
            return ToolError(id, denial);
        }

        try
        {
            var result = await _sessions.RunCommandAsync(target.Session.Id, command, timeout, idleWaitMilliseconds: 350);
            var exitText = result.ExitCode is { } code ? Invariant($"{code}") : null;
            Record("run_command", target.Label, MCPActivityOutcome.Succeeded,
                result.Disconnected
                    ? L10n.Tr("router.run.disconnected", exitText ?? "?")
                    : result.TimedOut ? L10n.Tr("router.run.timed_out") : L10n.Tr("router.run.completed"),
                command);
            var response = new JSONObject
            {
                ["terminal_id"] = U(target.Session.Id),
                ["session_id"] = U(target.Session.Id),
                ["profile_id"] = U(target.Profile.Id),
                ["session_index"] = target.Session.SessionIndex,
                ["short_id"] = target.Session.ShortId,
                ["unique_name"] = target.Profile.UniqueName,
                ["command"] = _specialKeys.RedactSecrets(command),
                ["status"] = result.Status.StatusString,
                ["connected"] = IsRunning(result.Status),
                ["disconnected"] = result.Disconnected,
                ["exit_code"] = Opt(result.ExitCode),
                ["output"] = _specialKeys.RedactSecrets(result.Output),
                ["screen_tail"] = _specialKeys.RedactSecrets(result.ScreenTail),
                ["next_seq"] = (long)result.NextSeq,
                ["timed_out"] = result.TimedOut,
            };
            if (result.Disconnected)
            {
                response["hint"] =
                    $"Session disconnected during command execution (exit_code={exitText ?? "unknown"}). If the host is rebooting, call reconnect_terminal with session_id='{U(target.Session.Id)}' (e.g., initial_delay_seconds=5, timeout_seconds=180) to automatically wait and reconnect.";
            }
            return ToolSuccess(id, EncodeJSON(response));
        }
        catch (Exception e)
        {
            Record("run_command", target.Label, MCPActivityOutcome.Failed, e.Message, command);
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleBroadcastAsync(JSONRPCId? id, JSONObject args)
    {
        if (Str(args, "group") is not { } groupName || _store.GroupNamed(groupName) is not { } group || Str(args, "command") is not { } command)
        {
            return ToolError(id, "broadcast_to_group requires valid 'group' and 'command'.");
        }

        var excluded = (args.GetValueOrDefault("exclude")?.ArrayValue ?? [])
            .Select(value => value.StringValue)
            .OfType<string>()
            .Select(SwiftText.Lower)
            .ToHashSet(SwiftText.Canonical);
        var writableTargets = new List<ResolvedLiveSession>();
        var anyActive = false;

        foreach (var profile in _store.ProfilesIn(group.Id))
        {
            foreach (var live in _sessions.LiveSessions(profile.Id).Where(session => session.Status.IsActive))
            {
                if (excluded.Contains(SwiftText.Lower(profile.UniqueName))
                    || excluded.Contains(SwiftText.Lower(U(live.Id)))
                    || excluded.Contains(SwiftText.Lower(live.ShortId)))
                {
                    continue;
                }
                anyActive = true;
                if (_store.EffectiveMCPAccess(profile) != MCPAccessLevel.ReadOnly) writableTargets.Add(new ResolvedLiveSession(profile, live));
            }
        }

        if (!anyActive) return ToolError(id, L10n.Tr("router.broadcast.no_active", group.Name));
        if (writableTargets.Count == 0) return ToolError(id, L10n.Tr("router.broadcast.all_readonly", group.Name));

        var hasSSH = writableTargets.Any(target => target.Profile.Kind == TerminalKind.Ssh);
        if (await CheckSecurityGateAsync(
                "broadcast_to_group", command, profile: null,
                targetName: Invariant($"Group: {group.Name} ({writableTargets.Count} sessions)"), targetGroup: group.Name,
                targetKind: hasSSH ? TerminalKind.Ssh : TerminalKind.Local, isBroadcast: true) is { } denial)
        {
            return ToolError(id, denial);
        }

        var perSessionResults = new List<JSONValue>();
        var payload = Encoding.UTF8.GetBytes(command + "\r");
        foreach (var target in writableTargets)
        {
            try
            {
                _sessions.SendInput(target.Session.Id, payload);
                perSessionResults.Add(new JSONObject
                {
                    ["terminal_id"] = U(target.Session.Id),
                    ["session_id"] = U(target.Session.Id),
                    ["profile_id"] = U(target.Profile.Id),
                    ["session_index"] = target.Session.SessionIndex,
                    ["short_id"] = target.Session.ShortId,
                    ["unique_name"] = target.Profile.UniqueName,
                    ["sent"] = true,
                });
            }
            catch (Exception e)
            {
                perSessionResults.Add(new JSONObject
                {
                    ["terminal_id"] = U(target.Session.Id),
                    ["session_id"] = U(target.Session.Id),
                    ["profile_id"] = U(target.Profile.Id),
                    ["short_id"] = target.Session.ShortId,
                    ["unique_name"] = target.Profile.UniqueName,
                    ["sent"] = false,
                    ["error"] = e.Message,
                });
            }
        }

        Record("broadcast_to_group", L10n.Tr("router.broadcast.target_desc", group.Name, writableTargets.Count), MCPActivityOutcome.Succeeded,
            L10n.Tr("router.broadcast.detail"), command);
        return ToolSuccess(id, EncodeJSON(new JSONObject
        {
            ["group"] = group.Name,
            ["command"] = command,
            ["results"] = ArrOf(perSessionResults),
        }));
    }
}
