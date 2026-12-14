using System.Diagnostics;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;
using static System.FormattableString;

namespace ZDMCPTerm.Core.MCP;

// Groups and terminals: list, create, open, reconnect, close, rename.
public sealed partial class MCPToolRouter
{
    private string BuildGroupsOverviewJSON()
    {
        var items = _store.Groups.Select(group =>
        {
            var members = _store.ProfilesIn(group.Id);
            var activeSessionCount = members.Sum(profile => _sessions.LiveSessions(profile.Id).Count(session => session.Status.IsActive));
            return (JSONValue)new JSONObject
            {
                ["name"] = group.Name,
                ["icon"] = group.IconName,
                ["total_terminals"] = members.Count,
                ["active_sessions"] = activeSessionCount,
                ["active_terminals"] = activeSessionCount,
                ["default_mcp_access"] = Raw(group.DefaultMCPAccess),
                ["terminals"] = ArrOf(members.Select(profile => (JSONValue)new JSONObject
                {
                    ["profile_id"] = U(profile.Id),
                    ["short_id"] = profile.ShortId,
                    ["unique_name"] = profile.UniqueName,
                    ["open_sessions"] = ArrOf(_sessions.LiveSessions(profile.Id).Select(live => (JSONValue)new JSONObject
                    {
                        ["session_id"] = U(live.Id),
                        ["short_id"] = live.ShortId,
                        ["session_index"] = live.SessionIndex,
                        ["title"] = live.Title(profile.UniqueName),
                        ["custom_title"] = live.CustomTitle,
                        ["status"] = live.Status.StatusString,
                    })),
                })),
            };
        });
        return EncodeJSON(new JSONObject { ["groups"] = ArrOf(items) });
    }

    private JSONRPCResponse HandleListTerminals(JSONRPCId? id, JSONObject args)
    {
        var groupFilter = Str(args, "group") is { } group ? SwiftText.Lower(group) : null;
        var statusFilter = Str(args, "status") is { } status ? SwiftText.Lower(status) : null;
        var kindFilter = Str(args, "kind") is { } kind ? SwiftText.Lower(kind) : null;

        var results = new List<JSONValue>();
        foreach (var profile in _store.Profiles)
        {
            var groupName = _store.GroupById(profile.GroupId)?.Name ?? "Unknown";
            if (groupFilter is not null && !SwiftText.CanonicallyEquals(SwiftText.Lower(groupName), groupFilter)) continue;
            if (kindFilter is not null && Raw(profile.Kind) != kindFilter) continue;

            var liveSessions = _sessions.LiveSessions(profile.Id);
            if (liveSessions.Count == 0)
            {
                var idle = new TerminalSessionStatus.Idle().StatusString;
                if (statusFilter is not null && idle != statusFilter) continue;
                var entry = new JSONObject
                {
                    ["terminal_id"] = U(profile.Id),
                    ["profile_id"] = U(profile.Id),
                    ["session_id"] = JSONValue.Null.Instance,
                    ["session_index"] = 0,
                    ["session_count"] = 0,
                    ["short_id"] = profile.ShortId,
                    ["unique_name"] = profile.UniqueName,
                    ["title"] = JSONValue.Null.Instance,
                    ["custom_title"] = JSONValue.Null.Instance,
                    ["group"] = groupName,
                    ["kind"] = Raw(profile.Kind),
                    ["status"] = idle,
                    ["is_open_in_tab"] = false,
                    ["cols"] = 100,
                    ["rows"] = 32,
                    ["mcp_access"] = Raw(_store.EffectiveMCPAccess(profile)),
                };
                AppendSSHFields(profile, entry);
                results.Add(entry);
                continue;
            }

            // One entry per live tab or split pane, so each has its own session_id.
            foreach (var live in liveSessions)
            {
                var liveStatus = live.Status.StatusString;
                if (statusFilter is not null && liveStatus != statusFilter) continue;
                var activity = _sessions.Activity(live.Id);
                var entry = new JSONObject
                {
                    ["terminal_id"] = U(live.Id),
                    ["session_id"] = U(live.Id),
                    ["profile_id"] = U(profile.Id),
                    ["session_index"] = live.SessionIndex,
                    ["session_count"] = liveSessions.Count,
                    ["short_id"] = live.ShortId,
                    ["unique_name"] = profile.UniqueName,
                    ["title"] = live.Title(profile.UniqueName),
                    ["custom_title"] = live.CustomTitle,
                    ["group"] = groupName,
                    ["kind"] = Raw(profile.Kind),
                    ["status"] = liveStatus,
                    ["connected"] = IsRunning(live.Status),
                    ["disconnected"] = live.Status.IsDisconnected,
                    ["exit_code"] = Opt(live.Status.ExitCode),
                    ["busy"] = Opt(activity.Busy),
                    ["foreground_process"] = activity.ForegroundProcess,
                    ["is_open_in_tab"] = live.IsOpenInTab,
                    ["cols"] = live.Cols,
                    ["rows"] = live.Rows,
                    ["mcp_access"] = Raw(_store.EffectiveMCPAccess(profile)),
                };
                AppendSSHFields(profile, entry);
                results.Add(entry);
            }
        }

        Record("list_terminals", groupFilter ?? "all", MCPActivityOutcome.Succeeded, L10n.Tr("router.list_terminals.detail", results.Count));
        return ToolSuccess(id, EncodeJSON(new JSONObject { ["terminals"] = ArrOf(results) }));
    }

    private static void AppendSSHFields(TerminalProfile profile, JSONObject entry)
    {
        if (profile.Ssh is not { } ssh) return;
        entry["ssh_host"] = ssh.Host;
        entry["ssh_port"] = ssh.Port;
        if (ssh.Username is { } user) entry["ssh_user"] = user;
    }

    private async Task<JSONRPCResponse> HandleCreateTerminalAsync(JSONRPCId? id, JSONObject args)
    {
        if (Str(args, "unique_name") is not { } uniqueName
            || Str(args, "group") is not { } groupName
            || Str(args, "kind") is not { } kindRaw
            || !StrictEnumConverter<TerminalKind>.TryFromRawValue(kindRaw, out var kind))
        {
            return ToolError(id, "create_terminal requires 'unique_name', 'group', and 'kind' ('local'|'ssh').");
        }

        var openNow = Bool(args, "open_now") ?? true;
        var focusTab = Bool(args, "focus") ?? false;
        var startupCommand = Str(args, "startup_command");
        var trimmedStartup = startupCommand is null ? null : SwiftText.Trim(startupCommand);
        var hasStartup = trimmedStartup is { Length: > 0 };
        var shellArg = TrimmedStr(args, "shell");
        if (shellArg is not null && SwiftText.ContainsControl(shellArg))
        {
            return ToolError(id, "INVALID_SHELL: 'shell' must not contain control characters.");
        }
        var isCustomShell = kind == TerminalKind.Local && !SSHCommandBuilder.IsStandardTrustedShell(shellArg);

        var sshHost = Str(args, "ssh_host");
        if (kind == TerminalKind.Ssh && (sshHost is null || SwiftText.TrimWhitespaces(sshHost).Length == 0))
        {
            return ToolError(id, "When kind is 'ssh', 'ssh_host' is required.");
        }

        var sshConfig = kind == TerminalKind.Ssh
            ? new SSHConfig
            {
                Host = sshHost!,
                // A port beyond 32 bits becomes 0, which validation refuses as macOS refuses it.
                Port = Int(args, "ssh_port") is { } port ? (port is >= int.MinValue and <= int.MaxValue ? (int)port : 0) : 22,
                Username = Str(args, "ssh_user"),
                IdentityFile = Str(args, "ssh_identity_file"),
                ProxyJump = Str(args, "ssh_proxy_jump"),
                UseSSHConfigAlias = Bool(args, "use_ssh_config_alias") ?? false,
            }
            : null;

        if (sshConfig is not null && SSHCommandBuilder.ValidateSSHConfig(sshConfig) is { } validationError)
        {
            Record("create_terminal", uniqueName, MCPActivityOutcome.Blocked, validationError, sshConfig.Host);
            return ToolError(id, validationError);
        }

        var existingGroup = _store.GroupNamed(groupName);
        var groupAccess = existingGroup?.DefaultMCPAccess ?? MCPAccessLevel.InheritPolicy;

        var previewParts = new List<string>();
        if (sshConfig is not null) previewParts.Add($"ssh {sshConfig.DisplayEndpoint}");
        else if (shellArg is { Length: > 0 }) previewParts.Add(shellArg);
        else previewParts.Add("local shell");
        if (hasStartup) previewParts.Add($"&& {trimmedStartup}");
        string[] extraReasons = isCustomShell ? [L10n.Tr("risk.custom_shell", shellArg ?? "")] : [];

        var needsGate = openNow
            || hasStartup
            || isCustomShell
            || groupAccess is MCPAccessLevel.ReadOnly or MCPAccessLevel.AlwaysAsk
            || _store.SecurityPolicy.Mode == MCPSecurityMode.Strict;
        if (needsGate
            && await CheckSecurityGateAsync(
                "create_terminal", string.Join(" ", previewParts), profile: null,
                targetName: uniqueName, targetGroup: existingGroup?.Name ?? groupName, targetKind: kind,
                effectiveAccessOverride: groupAccess, extraRiskReasons: extraReasons) is { } denial)
        {
            return ToolError(id, denial);
        }

        try
        {
            var group = _store.FindOrCreateGroup(groupName);
            var profile = _store.CreateProfile(
                uniqueName,
                group.Id,
                kind,
                localShell: shellArg,
                workingDirectory: Str(args, "working_dir"),
                startupCommand: startupCommand,
                ssh: sshConfig);

            Guid? openedSessionId = null;
            if (openNow)
            {
                try
                {
                    openedSessionId = _sessions.OpenSession(profile, focusTab, forceNew: true);
                }
                catch (TerminalSessionException)
                {
                    // Not on macOS: a terminal whose program cannot start is not kept, so the client can create it
                    // again with other settings (MCP has no tool to change a saved terminal's shell or folder).
                    _store.DeleteProfile(profile.Id);
                    throw;
                }
            }
            var effectiveId = openedSessionId ?? profile.Id;
            var effectiveShort = TerminalSessionText.ShortId(effectiveId);

            Record("create_terminal", $"{profile.UniqueName} [#{effectiveShort}] ({group.Name})", MCPActivityOutcome.Succeeded,
                openNow ? L10n.Tr("router.create.opened_detail") : L10n.Tr("router.create.saved_detail"));
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["created"] = true,
                ["terminal_id"] = U(effectiveId),
                ["session_id"] = openedSessionId is { } sessionId ? U(sessionId) : null,
                ["profile_id"] = U(profile.Id),
                ["short_id"] = effectiveShort,
                ["unique_name"] = profile.UniqueName,
                ["group"] = group.Name,
                ["kind"] = Raw(profile.Kind),
                ["opened"] = openNow,
            }));
        }
        catch (Exception e)
        {
            Record("create_terminal", uniqueName, MCPActivityOutcome.Failed, e.Message);
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleOpenTerminalAsync(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveProfile(args, out var profile, out var error)) return ToolError(id, error);
        var focusTab = Bool(args, "focus") ?? false;
        var forceNew = Bool(args, "new_session") ?? false;
        var waitUntilConnected = Bool(args, "wait_until_connected") ?? true;
        var waitSeconds = Math.Clamp(Dbl(args, "timeout_seconds") ?? 30, 1, 600);

        if (profile.Kind == TerminalKind.Ssh && profile.Ssh is { } ssh && SSHCommandBuilder.ValidateSSHConfig(ssh) is { } validationError)
        {
            return ToolError(id, validationError);
        }

        var willSpawnProcess = forceNew || _sessions.LiveSessions(profile.Id).Count == 0;
        if (willSpawnProcess)
        {
            var trimmedStartup = profile.StartupCommand is { } startup ? SwiftText.Trim(startup) : null;
            var hasStartup = trimmedStartup is { Length: > 0 };
            var isCustomShell = profile.Kind == TerminalKind.Local && !SSHCommandBuilder.IsStandardTrustedShell(profile.LocalShell);
            var effectiveAccess = _store.EffectiveMCPAccess(profile);

            if (effectiveAccess == MCPAccessLevel.ReadOnly && (hasStartup || isCustomShell))
            {
                var reason = L10n.Tr("risk.read_only");
                Record("open_terminal", profile.UniqueName, MCPActivityOutcome.Blocked, reason, trimmedStartup ?? profile.LocalShell);
                return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
            }

            if ((hasStartup || isCustomShell || profile.Kind == TerminalKind.Ssh
                    || _store.SecurityPolicy.Mode == MCPSecurityMode.Strict || effectiveAccess == MCPAccessLevel.AlwaysAsk)
                && effectiveAccess != MCPAccessLevel.ReadOnly)
            {
                var previewParts = new List<string>
                {
                    profile.Kind == TerminalKind.Ssh
                        ? $"ssh {profile.Ssh?.DisplayEndpoint ?? profile.UniqueName}"
                        : profile.LocalShell ?? "local shell",
                };
                if (hasStartup) previewParts.Add($"&& {trimmedStartup}");
                string[] extraReasons = isCustomShell ? [L10n.Tr("risk.custom_shell", profile.LocalShell ?? "")] : [];
                if (await CheckSecurityGateAsync(
                        "open_terminal", string.Join(" ", previewParts), profile,
                        targetName: profile.UniqueName, targetGroup: _store.GroupById(profile.GroupId)?.Name, targetKind: profile.Kind,
                        extraRiskReasons: extraReasons) is { } denial)
                {
                    return ToolError(id, denial);
                }
            }
        }

        try
        {
            // The output of an earlier connection in the same session says nothing about this one.
            var previousSeqs = _sessions.LiveSessions(profile.Id)
                .Where(session => !session.Status.IsActive)
                .ToDictionary(session => session.Id, session => _sessions.ReadOutput(session.Id, ulong.MaxValue, stripANSI: false).NextSeq);
            var sessionId = _sessions.OpenSession(profile, focusTab, forceNew);
            var connection = waitUntilConnected
                ? await WaitForConnectionAsync(sessionId, previousSeqs.GetValueOrDefault(sessionId), TimeSpan.FromSeconds(waitSeconds))
                : new ConnectionWait();
            var live = _sessions.LiveSession(sessionId);
            var shortId = live?.ShortId ?? TerminalSessionText.ShortId(sessionId);

            Record("open_terminal", $"{profile.UniqueName} [#{shortId}]", MCPActivityOutcome.Succeeded,
                forceNew ? L10n.Tr("router.open.new_detail") : L10n.Tr("router.open.existing_detail"));
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["opened"] = true,
                ["terminal_id"] = U(sessionId),
                ["session_id"] = U(sessionId),
                ["profile_id"] = U(profile.Id),
                ["session_index"] = live?.SessionIndex ?? 1,
                ["short_id"] = shortId,
                ["unique_name"] = profile.UniqueName,
                ["status"] = live?.Status.StatusString ?? "idle",
                ["connected"] = live is not null && IsRunning(live.Status),
                ["disconnected"] = live?.Status.IsDisconnected ?? false,
                ["exit_code"] = Opt(live?.Status.ExitCode),
                ["timed_out"] = connection.TimedOut,
                ["requires_interaction"] = connection.Prompt is not null,
                ["interaction_prompt"] = connection.Prompt?.RawValue,
                ["fatal_error"] = connection.FatalError?.RawValue,
            }));
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }
    }

    private readonly record struct ConnectionWait(
        bool TimedOut = false, SSHInteractivePromptKind? Prompt = null, SSHFatalErrorKind? FatalError = null);

    /// <summary>
    /// Waits while an SSH session connects: until its remote shell answers, <c>ssh</c> asks for something such as a
    /// password, the connection fails, or the time is up. Unlike <c>reconnect_terminal</c> it does not try again.
    /// </summary>
    private async Task<ConnectionWait> WaitForConnectionAsync(Guid sessionId, ulong sinceSeq, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        var lastSeq = sinceSeq;
        var lastOutputAt = clock.Elapsed;
        while (_sessions.LiveSession(sessionId)?.Status is { } status
               && (status is TerminalSessionStatus.Connecting || status.IsDisconnected))
        {
            var output = _sessions.ReadOutput(sessionId, sinceSeq, stripANSI: true);
            if (status.IsDisconnected) return new ConnectionWait(FatalError: SSHConnectionStateDetector.DetectFatalError(output.Text));
            if (output.NextSeq != lastSeq)
            {
                lastSeq = output.NextSeq;
                lastOutputAt = clock.Elapsed;
            }
            else if (clock.Elapsed - lastOutputAt >= TimeSpan.FromSeconds(0.45)
                     && SSHConnectionStateDetector.DetectInteractivePrompt(output.Text) is { } prompt)
            {
                return new ConnectionWait(Prompt: prompt);
            }
            if (clock.Elapsed >= timeout) return new ConnectionWait(TimedOut: true);
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        return new ConnectionWait();
    }

    private async Task<JSONRPCResponse> HandleReconnectTerminalAsync(JSONRPCId? id, JSONObject args)
    {
        Guid? targetSessionId = null;
        TerminalProfile profile;

        // 1. An exact session id or a prefix of one picks that session.
        if (ExtractIdArg(args) is { } idText)
        {
            if (ParseUuid(idText) is { } uuid && _sessions.LiveSession(uuid) is { } live && _store.ProfileById(live.ProfileId) is { } owner)
            {
                targetSessionId = live.Id;
                profile = owner;
            }
            else
            {
                var lowered = SwiftText.Lower(idText);
                var livePrefixMatches = _sessions.AllLiveSessions().Where(session => IdHasPrefix(session.Id, lowered)).ToList();
                if (livePrefixMatches.Count == 1 && _store.ProfileById(livePrefixMatches[0].ProfileId) is { } prefixOwner)
                {
                    targetSessionId = livePrefixMatches[0].Id;
                    profile = prefixOwner;
                }
                else if (livePrefixMatches.Count > 1)
                {
                    var description = string.Join(", ", livePrefixMatches.Select(session => $"#{session.ShortId} ({U(session.Id)})"));
                    return ToolError(id, $"Ambiguous session_id prefix '{idText}': {description}. Provide full session_id.");
                }
                else if (!TryResolveProfile(args, out profile, out var error))
                {
                    return ToolError(id, error);
                }
            }
        }
        else if (!TryResolveProfile(args, out profile, out var error))
        {
            return ToolError(id, error);
        }

        // 2. With only a profile, prefer its one disconnected session; refuse to guess between several.
        if (targetSessionId is null)
        {
            var sessions = _sessions.LiveSessions(profile.Id);
            var disconnected = sessions.Where(session => session.Status.IsDisconnected).ToList();
            if (disconnected.Count == 1)
            {
                targetSessionId = disconnected[0].Id;
            }
            else if (disconnected.Count > 1)
            {
                var choices = string.Join("; ", disconnected.Select(session => PaneChoiceDescription(session, profile, $"#{session.ShortId}")));
                return ToolError(id, $"Multiple disconnected sessions exist for '{profile.UniqueName}'. Specify 'session_id': [{choices}]");
            }
            else if (sessions.Count == 1)
            {
                targetSessionId = sessions[0].Id;
            }
            else if (sessions.Count > 1)
            {
                var choices = string.Join("; ", sessions.Select(session =>
                    PaneChoiceDescription(session, profile, $"#{session.ShortId}, {session.Status.StatusString}")));
                return ToolError(id, $"Multiple live split sessions are open for '{profile.UniqueName}'. Specify 'session_id': [{choices}]");
            }
        }

        var waitUntilConnected = Bool(args, "wait_until_connected") ?? true;
        var timeoutSeconds = Dbl(args, "timeout_seconds") ?? 120.0;
        var retryIntervalSeconds = Dbl(args, "retry_interval_seconds") ?? 3.0;
        var initialDelaySeconds = Dbl(args, "initial_delay_seconds") ?? 0.0;
        var force = Bool(args, "force") ?? false;
        var focusTab = Bool(args, "focus") ?? false;

        if (profile.Kind == TerminalKind.Ssh && profile.Ssh is { } ssh && SSHCommandBuilder.ValidateSSHConfig(ssh) is { } validationError)
        {
            return ToolError(id, validationError);
        }

        var hasStartup = profile.StartupCommand is { } startup && SwiftText.Trim(startup).Length > 0;
        if (_store.EffectiveMCPAccess(profile) == MCPAccessLevel.ReadOnly && (force || hasStartup))
        {
            var reason = L10n.Tr("risk.read_only");
            Record("reconnect_terminal", profile.UniqueName, MCPActivityOutcome.Blocked, reason);
            return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
        }

        try
        {
            var result = await _sessions.ReconnectSessionAsync(
                targetSessionId, profile, focusTab, force, waitUntilConnected, initialDelaySeconds, timeoutSeconds, retryIntervalSeconds);
            var shortId = TerminalSessionText.ShortId(result.SessionId);
            string detail;
            if (result.AlreadyConnected) detail = L10n.Tr("router.reconnect.already");
            else if (result.Connected) detail = L10n.Tr("router.reconnect.ok", result.Attempts, result.ElapsedSeconds);
            else if (result.RequiresInteraction && result.InteractionPrompt is { } prompt) detail = L10n.Tr("router.reconnect.prompt", prompt.RawValue);
            else if (result.FatalError is { } fatal) detail = L10n.Tr("router.reconnect.fatal", fatal.RawValue);
            else if (result.TimedOut) detail = L10n.Tr("router.reconnect.timeout", result.Attempts);
            else detail = L10n.Tr("router.reconnect.started", result.Status.StatusString);

            Record("reconnect_terminal", $"{profile.UniqueName} [#{shortId}]",
                result.Connected || !waitUntilConnected || result.RequiresInteraction ? MCPActivityOutcome.Succeeded : MCPActivityOutcome.Failed,
                detail);

            var payload = new JSONObject
            {
                ["reconnected"] = result.Reconnected,
                ["connected"] = result.Connected,
                ["already_connected"] = result.AlreadyConnected,
                ["terminal_id"] = U(result.SessionId),
                ["session_id"] = U(result.SessionId),
                ["profile_id"] = U(result.ProfileId),
                ["session_index"] = result.SessionIndex,
                ["short_id"] = shortId,
                ["unique_name"] = profile.UniqueName,
                ["status"] = result.Status.StatusString,
                ["disconnected"] = result.Status.IsDisconnected,
                ["exit_code"] = Opt(result.Status.ExitCode),
                ["attempts"] = result.Attempts,
                ["elapsed_seconds"] = Math.Round(result.ElapsedSeconds * 10, MidpointRounding.AwayFromZero) / 10,
                ["timed_out"] = result.TimedOut,
                ["requires_interaction"] = result.RequiresInteraction,
                ["interaction_prompt"] = result.InteractionPrompt?.RawValue,
                ["fatal_error"] = result.FatalError?.RawValue,
                ["output"] = _specialKeys.RedactSecrets(result.Output),
                ["next_seq"] = (long)result.NextSeq,
            };
            if (Bool(args, "include_screen_tail") ?? false) payload["screen_tail"] = _specialKeys.RedactSecrets(result.ScreenTail);
            if (result.Message is { } message) payload["message"] = message;
            return ToolSuccess(id, EncodeJSON(payload));
        }
        catch (Exception e)
        {
            Record("reconnect_terminal", profile.UniqueName, MCPActivityOutcome.Failed, e.Message);
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleCloseTerminalAsync(JSONRPCId? id, JSONObject args)
    {
        var deleteProfile = Bool(args, "delete_profile") ?? false;

        // An exact session id (or a unique prefix) without delete_profile closes only that pane.
        if (!deleteProfile && ExtractIdArg(args) is { } idText)
        {
            LiveSessionSummary? exactLive;
            if (ParseUuid(idText) is { } uuid)
            {
                exactLive = _sessions.LiveSession(uuid);
            }
            else
            {
                var lowered = SwiftText.Lower(idText);
                var matches = _sessions.AllLiveSessions().Where(session => IdHasPrefix(session.Id, lowered)).ToList();
                exactLive = matches.Count == 1 ? matches[0] : null;
            }
            if (exactLive is { } live && _store.ProfileById(live.ProfileId) is { } owner)
            {
                var target = $"{owner.UniqueName} [#{live.ShortId}]";
                if (await CheckSecurityGateAsync(
                        "close_terminal", $"close session '{owner.UniqueName}' [#{live.ShortId}]", owner,
                        targetName: target, targetGroup: _store.GroupById(owner.GroupId)?.Name, targetKind: owner.Kind) is { } liveDenial)
                {
                    return ToolError(id, liveDenial);
                }
                _sessions.CloseSession(live.Id);
                Record("close_terminal", target, MCPActivityOutcome.Succeeded, L10n.Tr("router.close.single"));
                return ToolSuccess(id, EncodeJSON(new JSONObject
                {
                    ["closed"] = true,
                    ["terminal_id"] = U(live.Id),
                    ["session_id"] = U(live.Id),
                    ["profile_id"] = U(owner.Id),
                    ["short_id"] = live.ShortId,
                    ["unique_name"] = owner.UniqueName,
                    ["deleted_profile"] = false,
                }));
            }
        }

        if (!TryResolveProfile(args, out var profile, out var error)) return ToolError(id, error);

        if (await CheckSecurityGateAsync(
                "close_terminal",
                deleteProfile ? $"close & delete profile '{profile.UniqueName}'" : $"close all sessions of '{profile.UniqueName}'",
                profile,
                targetName: profile.UniqueName, targetGroup: _store.GroupById(profile.GroupId)?.Name, targetKind: profile.Kind) is { } denial)
        {
            return ToolError(id, denial);
        }

        _sessions.CloseSessions(profile.Id);
        if (deleteProfile) _store.DeleteProfile(profile.Id);
        Record("close_terminal", $"{profile.UniqueName} [#{profile.ShortId}]", MCPActivityOutcome.Succeeded,
            deleteProfile ? L10n.Tr("router.close.deleted") : L10n.Tr("router.close.all"));
        return ToolSuccess(id, EncodeJSON(new JSONObject
        {
            ["closed"] = true,
            ["terminal_id"] = U(profile.Id),
            ["profile_id"] = U(profile.Id),
            ["short_id"] = profile.ShortId,
            ["unique_name"] = profile.UniqueName,
            ["deleted_profile"] = deleteProfile,
        }));
    }

    private async Task<JSONRPCResponse> HandleRenameTerminalAsync(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveProfile(args, out var profile, out var error)) return ToolError(id, error);

        var currentAccess = _store.EffectiveMCPAccess(profile);
        if (currentAccess == MCPAccessLevel.ReadOnly)
        {
            var reason = L10n.Tr("risk.read_only");
            Record("rename_terminal", profile.UniqueName, MCPActivityOutcome.Blocked, reason);
            return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
        }

        var requestedGroupName = TrimmedStr(args, "new_group");
        var existingTargetGroup = requestedGroupName is null ? null : _store.GroupNamed(requestedGroupName);
        var elevatesToAutoApprove = profile.McpAccess == MCPAccessLevel.InheritPolicy
            && existingTargetGroup?.DefaultMCPAccess == MCPAccessLevel.AutoApprove
            && currentAccess != MCPAccessLevel.AutoApprove;

        if (elevatesToAutoApprove || _store.SecurityPolicy.Mode == MCPSecurityMode.Strict || currentAccess == MCPAccessLevel.AlwaysAsk)
        {
            string[] extra = elevatesToAutoApprove ? [L10n.Tr("risk.privilege_change")] : [];
            var currentGroupName = _store.GroupById(profile.GroupId)?.Name;
            var movePreview =
                $"rename/move '{profile.UniqueName}' -> name='{Str(args, "new_unique_name") ?? profile.UniqueName}', group='{requestedGroupName ?? currentGroupName ?? ""}'";
            if (await CheckSecurityGateAsync(
                    "rename_terminal", movePreview, profile,
                    targetName: profile.UniqueName, targetGroup: currentGroupName, targetKind: profile.Kind,
                    extraRiskReasons: extra) is { } denial)
            {
                return ToolError(id, denial);
            }
        }

        try
        {
            Guid? targetGroupId = Str(args, "new_group") is { } newGroupName ? _store.FindOrCreateGroup(newGroupName).Id : null;
            var updated = _store.RenameProfile(profile.Id, Str(args, "new_unique_name"), targetGroupId);
            var groupName = _store.GroupById(updated.GroupId)?.Name ?? "";
            Record("rename_terminal", $"{profile.UniqueName} -> {updated.UniqueName} [#{updated.ShortId}]", MCPActivityOutcome.Succeeded,
                L10n.Tr("router.rename.detail", groupName));
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["terminal_id"] = U(updated.Id),
                ["profile_id"] = U(updated.Id),
                ["short_id"] = updated.ShortId,
                ["unique_name"] = updated.UniqueName,
                ["group"] = groupName,
            }));
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }
    }
}
