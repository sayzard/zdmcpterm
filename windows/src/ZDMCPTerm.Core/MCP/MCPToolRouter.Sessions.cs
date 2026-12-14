using System.Text;
using System.Text.RegularExpressions;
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
            var activity = _sessions.Activity(target.Session.Id);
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
                ["busy"] = Opt(activity.Busy),
                ["foreground_process"] = activity.ForegroundProcess,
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
            var activity = _sessions.Activity(sessionId);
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
                ["busy"] = Opt(activity.Busy),
                ["foreground_process"] = activity.ForegroundProcess,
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
        if (text is not null) payload.AddRange(Encoding.UTF8.GetBytes(ForConsole(text)));
        if (key is not null)
        {
            if (TerminalControlKey.Encode(key) is not { } encoded) return ToolError(id, new TerminalSessionError.InvalidControlKey(key).Message);
            payload.AddRange(encoded);
        }

        var normalizedKey = key is null ? null : SwiftText.Lower(SwiftText.Trim(key));
        var combinedLine = TypedLine(target.Session.Id) + (text ?? "");
        var lineLeft = EndsTypedLine(normalizedKey) ? "" : AfterLastLineEnd(combinedLine);
        if (lineLeft.Length > MaxTypedLineLength)
        {
            return ToolError(id, Invariant(
                $"send_input would leave a line of more than {MaxTypedLineLength} characters unfinished; end it with key 'enter' or discard it with key 'ctrl+c' first."));
        }
        var keyText = key is null ? null : $"<{key}>";
        var preview = string.Join(" ", new[] { text, keyText }.OfType<string>());
        var evaluationText = string.Join(" ", new[] { combinedLine.Length == 0 ? null : combinedLine, keyText }.OfType<string>());

        if (await CheckSecurityGateAsync(
                "send_input", evaluationText, target.Profile,
                targetName: target.Label, targetGroup: _store.GroupById(target.Profile.GroupId)?.Name, targetKind: target.Profile.Kind) is { } denial)
        {
            // Nothing was sent, so the shell still holds the line typed so far.
            return ToolError(id, denial);
        }

        SetTypedLine(target.Session.Id, lineLeft);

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

    private async Task<JSONRPCResponse> HandleRunCommandAsync(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveLiveSession(args, out var target, out var error)) return ToolError(id, error);
        if (target.Session.Status is TerminalSessionStatus.Disconnected disconnected)
        {
            return ToolError(id, new TerminalSessionError.Disconnected(target.Label, disconnected.Code).Message);
        }
        if (Str(args, "command") is not { } command) return ToolError(id, "run_command requires 'command'.");
        var waitFor = Str(args, "wait_for") is { Length: > 0 } pattern ? pattern : null;
        if (waitFor is not null && !IsRegularExpression(waitFor))
        {
            return ToolError(id, "run_command: 'wait_for' is not a valid regular expression.");
        }
        var request = new CommandRunRequest(ForConsole(command))
        {
            TimeoutSeconds = Dbl(args, "timeout_seconds") ?? 5.0,
            WaitForPattern = waitFor,
            AllowBusy = Bool(args, "allow_busy") ?? false,
            IncludeScreenTail = Bool(args, "include_screen_tail") ?? false,
        };
        // Checked again when the command is sent; this spares the user an approval for a command that cannot run.
        if (!request.AllowBusy && _sessions.Activity(target.Session.Id) is { Busy: true } activity)
        {
            var busy = new TerminalSessionError.Busy(target.Label, activity.ForegroundProcess).Message;
            Record("run_command", target.Label, MCPActivityOutcome.Failed, busy, command);
            return ToolError(id, busy);
        }

        // The shell runs the line typed so far with the command appended, so that whole line is checked and shown.
        if (await CheckSecurityGateAsync(
                "run_command", TypedLine(target.Session.Id) + command, target.Profile,
                targetName: target.Label, targetGroup: _store.GroupById(target.Profile.GroupId)?.Name, targetKind: target.Profile.Kind) is { } denial)
        {
            return ToolError(id, denial);
        }

        try
        {
            var result = await _sessions.RunCommandAsync(target.Session.Id, request);
            SetTypedLine(target.Session.Id, "");
            var exitText = result.ExitCode is { } code ? Invariant($"{code}") : null;
            Record("run_command", target.Label, MCPActivityOutcome.Succeeded, RunDetail(result), command);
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
                ["completed"] = Opt(result.Completed),
                ["command_exit_code"] = Opt(result.CommandExitCode),
                ["output"] = _specialKeys.RedactSecrets(result.Output),
                ["truncated"] = result.Truncated,
                ["next_seq"] = (long)result.NextSeq,
                ["timed_out"] = result.TimedOut,
            };
            if (result.WaitForMatched is { } matched) response["wait_for_matched"] = matched;
            if (result.ScreenTail is { } screenTail) response["screen_tail"] = _specialKeys.RedactSecrets(screenTail);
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

    private static bool IsRegularExpression(string pattern)
    {
        try
        {
            _ = new Regex(pattern);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string RunDetail(CommandRunResult result)
    {
        if (result.Disconnected) return L10n.Tr("router.run.disconnected", result.ExitCode is { } code ? Invariant($"{code}") : "?");
        if (result.WaitForMatched == true) return L10n.Tr("router.run.matched");
        if (result.TimedOut) return L10n.Tr("router.run.timed_out");
        if (result.Completed != true) return L10n.Tr("router.run.settled");
        return result.CommandExitCode is { } commandCode
            ? L10n.Tr("router.run.completed_code", Invariant($"{commandCode}"))
            : L10n.Tr("router.run.completed");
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
        // Each shell runs its line typed so far with the command appended; every such line is checked.
        var linesRun = writableTargets.Select(target => TypedLine(target.Session.Id) + command).Distinct(StringComparer.Ordinal).ToList();
        if (await CheckSecurityGateAsync(
                "broadcast_to_group", string.Join("\n", linesRun), profile: null,
                targetName: Invariant($"Group: {group.Name} ({writableTargets.Count} sessions)"), targetGroup: group.Name,
                targetKind: hasSSH ? TerminalKind.Ssh : TerminalKind.Local, isBroadcast: true) is { } denial)
        {
            return ToolError(id, denial);
        }

        var perSessionResults = new List<JSONValue>();
        var payload = Encoding.UTF8.GetBytes(ForConsole(command) + "\r");
        foreach (var target in writableTargets)
        {
            try
            {
                _sessions.SendInput(target.Session.Id, payload);
                SetTypedLine(target.Session.Id, "");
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
