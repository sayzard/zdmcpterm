using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.MCP;

// Special keys (slots 1 to 3) and approval asked for in advance, for a terminal or for a special key.
public sealed partial class MCPToolRouter
{
    private static string FormatDurationShort(int minutes) =>
        minutes >= 60 && minutes % 60 == 0 ? L10n.Tr("common.hours_short", minutes / 60) : L10n.Tr("common.minutes_short", minutes);

    private static bool IsValidSlot(long? slot) => slot is { } number && SpecialKeyStore.ValidSlots.Contains((int)Math.Clamp(number, 0, 4));

    private JSONRPCResponse HandleListSpecialKeys(JSONRPCId? id)
    {
        var now = _time.GetUtcNow();
        _specialKeys.PruneExpiredGrants(now);

        var slots = _specialKeys.Slots;
        var items = slots.Select(slot =>
        {
            var grant = _specialKeys.ActiveGrant(slot.Slot, now);
            return (JSONValue)new JSONObject
            {
                ["slot"] = slot.Slot,
                ["configured"] = slot.IsConfigured,
                ["label"] = slot.DisplayName,
                ["append_enter"] = slot.AppendEnter,
                ["mcp_grant"] = grant?.McpGrantKind ?? "none",
                ["remaining_seconds"] = Opt(grant?.RemainingSeconds(now)),
                ["expires_at"] = grant?.ExpiresAt is { } expiry ? Iso8601(expiry) : null,
            };
        }).ToList();

        Record("list_special_keys", L10n.Tr("router.list_keys.target"), MCPActivityOutcome.Succeeded,
            L10n.Tr("router.list_keys.detail", slots.Count(slot => slot.IsConfigured)));
        return ToolSuccess(id, EncodeJSON(new JSONObject { ["special_keys"] = ArrOf(items) }));
    }

    private async Task<JSONRPCResponse> HandleSendSpecialKeyAsync(JSONRPCId? id, JSONObject args)
    {
        if (!IsValidSlot(Int(args, "slot"))) return ToolError(id, L10n.Tr("router.key.invalid_slot"));
        var slotNumber = (int)Int(args, "slot")!.Value;

        if (!TryResolveLiveSession(args, out var target, out var error)) return ToolError(id, error);
        if (target.Session.Status is TerminalSessionStatus.Disconnected disconnected)
        {
            return ToolError(id, new TerminalSessionError.Disconnected(target.Label, disconnected.Code).Message);
        }

        var slotTitle = L10n.Tr("special_keys.slot_title", slotNumber);
        if (_store.EffectiveMCPAccess(target.Profile) == MCPAccessLevel.ReadOnly)
        {
            var reason = L10n.Tr("risk.read_only");
            Record("send_special_key", target.Label, MCPActivityOutcome.Blocked, reason, slotTitle);
            return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
        }

        if (_specialKeys.Slot(slotNumber) is not { IsConfigured: true } initialSlot)
        {
            Record("send_special_key", target.Label, MCPActivityOutcome.Failed, L10n.Tr("router.key.not_configured_detail"), slotTitle);
            return ToolError(id, L10n.Tr("router.key.not_configured", slotNumber));
        }

        var pressEnterOverride = Bool(args, "press_enter");
        var maskedPreview = initialSlot.MaskedSummary(pressEnterOverride);
        var now = _time.GetUtcNow();
        _specialKeys.PruneExpiredGrants(now);

        string grantLabel;
        if (_specialKeys.ActiveGrant(slotNumber, now) is { } active)
        {
            grantLabel = active.McpGrantKind;
        }
        else
        {
            var reasons = new List<string> { L10n.Tr("router.key.reason_required", slotNumber, initialSlot.DisplayName) };
            if (target.Profile.Kind == TerminalKind.Ssh) reasons.Add(L10n.Tr("router.key.reason_ssh"));

            var decision = await _specialKeyApprovals.RequestApprovalAsync(new SpecialKeyApprovalRequest
            {
                Slot = slotNumber,
                KeyLabel = initialSlot.DisplayName,
                MaskedPreview = maskedPreview,
                TargetTerminalId = target.Profile.Id,
                TargetName = target.Label,
                TargetGroup = _store.GroupById(target.Profile.GroupId)?.Name,
                TargetKind = target.Profile.Kind,
                Reasons = reasons.ToValueList(),
                TimeoutSeconds = _store.SecurityPolicy.ApprovalTimeoutSeconds,
            });
            switch (decision)
            {
                case SpecialKeyApprovalDecision.ApprovedOnce:
                    grantLabel = "once";
                    Record("send_special_key", target.Label, MCPActivityOutcome.Approved, L10n.Tr("router.key.approved_once", slotNumber), maskedPreview);
                    break;
                case SpecialKeyApprovalDecision.ApprovedForDuration duration:
                    _specialKeys.GrantMCPAccess(slotNumber, duration.Minutes);
                    grantLabel = "temporary";
                    Record("send_special_key", target.Label, MCPActivityOutcome.Approved,
                        L10n.Tr("router.key.approved_duration", slotNumber, FormatDurationShort(duration.Minutes)), maskedPreview);
                    break;
                case SpecialKeyApprovalDecision.ApprovedUntilAppExit:
                    _specialKeys.GrantMCPAccessUntilExit(slotNumber);
                    grantLabel = "until_exit";
                    Record("send_special_key", target.Label, MCPActivityOutcome.Approved, L10n.Tr("router.key.approved_until_quit", slotNumber), maskedPreview);
                    break;
                case SpecialKeyApprovalDecision.Rejected rejected:
                    Record("send_special_key", target.Label, MCPActivityOutcome.Rejected, rejected.Reason, maskedPreview);
                    return ToolError(id, $"USER_REJECTED: {rejected.Reason}");
                default:
                    Record("send_special_key", target.Label, MCPActivityOutcome.Rejected, L10n.Tr("router.key.timeout_detail"), maskedPreview);
                    return ToolError(id, L10n.Tr("router.key.timeout_err", slotNumber, _store.SecurityPolicy.ApprovalTimeoutSeconds));
            }
        }

        // The slot or the session may have changed while the approval was pending.
        if (_specialKeys.Slot(slotNumber) is not { IsConfigured: true } liveSlot
            || _specialKeys.PayloadData(slotNumber, pressEnterOverride) is not { } payload)
        {
            return ToolError(id, L10n.Tr("router.key.cleared_during_approval", slotNumber));
        }
        if (_sessions.LiveSession(target.Session.Id) is { Status: TerminalSessionStatus.Disconnected nowDisconnected })
        {
            return ToolError(id, new TerminalSessionError.Disconnected(target.Label, nowDisconnected.Code).Message);
        }

        try
        {
            _sessions.SendInput(target.Session.Id, payload);
            _specialKeys.ConsumeSingleUseGrantIfNeeded(slotNumber);
            var enterSent = pressEnterOverride ?? liveSlot.AppendEnter;
            var liveStatus = _sessions.LiveSession(target.Session.Id)?.Status ?? target.Session.Status;
            var grantAfter = _specialKeys.ActiveGrant(slotNumber);

            Record("send_special_key", target.Label, MCPActivityOutcome.Succeeded,
                L10n.Tr("router.key.sent_detail", slotNumber, payload.Length), liveSlot.MaskedSummary(pressEnterOverride));
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["sent"] = true,
                ["slot"] = slotNumber,
                ["label"] = liveSlot.DisplayName,
                ["enter_sent"] = enterSent,
                ["bytes"] = payload.Length,
                ["mcp_grant"] = grantLabel,
                ["expires_at"] = grantAfter?.ExpiresAt is { } expiry ? Iso8601(expiry) : null,
                ["terminal_id"] = U(target.Session.Id),
                ["session_id"] = U(target.Session.Id),
                ["profile_id"] = U(target.Profile.Id),
                ["session_index"] = target.Session.SessionIndex,
                ["short_id"] = target.Session.ShortId,
                ["unique_name"] = target.Profile.UniqueName,
                ["status"] = liveStatus.StatusString,
            }));
        }
        catch (Exception e)
        {
            Record("send_special_key", target.Label, MCPActivityOutcome.Failed, e.Message, liveSlot.MaskedSummary(pressEnterOverride));
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleRequestTerminalApprovalAsync(JSONRPCId? id, JSONObject args)
    {
        if (!TryResolveProfile(args, out var profile, out var error)) return ToolError(id, error);

        const string tool = "request_terminal_approval";
        var effectiveAccess = _store.EffectiveMCPAccess(profile);
        var groupName = _store.GroupById(profile.GroupId)?.Name;

        JSONRPCResponse Granted(bool already, string grantType, DateTimeOffset? expiresAt = null, long? remaining = null, int? grantedMinutes = null)
        {
            var payload = new JSONObject
            {
                ["approved"] = true,
                ["already_approved"] = already,
                ["grant_type"] = grantType,
                ["profile_id"] = U(profile.Id),
                ["unique_name"] = profile.UniqueName,
                ["group"] = groupName,
                ["expires_at"] = expiresAt is { } expiry ? Iso8601(expiry) : null,
                ["remaining_seconds"] = Opt(remaining),
            };
            if (grantedMinutes is { } minutes) payload["granted_minutes"] = minutes;
            return ToolSuccess(id, EncodeJSON(payload));
        }

        if (effectiveAccess == MCPAccessLevel.ReadOnly)
        {
            var reason = L10n.Tr("risk.read_only");
            Record(tool, profile.UniqueName, MCPActivityOutcome.Blocked, reason);
            return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
        }

        if (effectiveAccess == MCPAccessLevel.AutoApprove
            || (_store.SecurityPolicy.Mode == MCPSecurityMode.AutoApprove && effectiveAccess != MCPAccessLevel.AlwaysAsk))
        {
            Record(tool, profile.UniqueName, MCPActivityOutcome.Succeeded, L10n.Tr("router.pre_term.already_always"));
            return Granted(already: true, "always");
        }

        if (effectiveAccess != MCPAccessLevel.AlwaysAsk && _approvals.HasSingleUseGrant(profile.Id))
        {
            Record(tool, profile.UniqueName, MCPActivityOutcome.Succeeded, L10n.Tr("router.pre_term.already_once"));
            return Granted(already: true, "once");
        }

        if (effectiveAccess != MCPAccessLevel.AlwaysAsk && _approvals.TemporaryGrantExpiration(profile.Id) is { } currentExpiry)
        {
            var remaining = SecondsUntil(currentExpiry);
            Record(tool, profile.UniqueName, MCPActivityOutcome.Succeeded, L10n.Tr("router.pre_term.already_temp", remaining));
            return Granted(already: true, "temporary", currentExpiry, remaining);
        }

        var userReason = TrimmedStr(args, "reason");
        int? requestedMinutes = Int(args, "duration_minutes") is { } minutes ? Clamp(minutes, 1, 480) : null;
        var preview = userReason is { Length: > 0 } ? userReason : L10n.Tr("router.pre_term.default_preview");

        var reasons = new List<string> { L10n.Tr("router.pre_term.reason") };
        if (profile.Kind == TerminalKind.Ssh) reasons.Add(L10n.Tr("router.pre_term.reason_ssh"));
        if (effectiveAccess == MCPAccessLevel.AlwaysAsk) reasons.Add(L10n.Tr("router.pre_term.reason_always_ask"));

        var decision = await _approvals.RequestApprovalAsync(new MCPApprovalRequest
        {
            ToolName = tool,
            TargetTerminalId = profile.Id,
            TargetName = profile.UniqueName,
            TargetGroup = groupName,
            TargetKind = profile.Kind,
            CommandPreview = preview,
            Reasons = reasons.ToValueList(),
            TimeoutSeconds = _store.SecurityPolicy.ApprovalTimeoutSeconds,
            IsPreApproval = true,
            RequestedDurationMinutes = requestedMinutes,
        });
        switch (decision)
        {
            case MCPApprovalDecision.ApprovedAlways:
                if (_store.ProfileById(profile.Id) is { } latest && latest.McpAccess != MCPAccessLevel.AutoApprove)
                {
                    try
                    {
                        _store.UpdateProfile(latest with { McpAccess = MCPAccessLevel.AutoApprove });
                    }
                    catch (Exception)
                    {
                        // As on macOS (try?): the grant stands even when the profile cannot be saved.
                    }
                }
                Record(tool, profile.UniqueName, MCPActivityOutcome.Approved, L10n.Tr("router.pre_term.approved_always"), preview);
                return Granted(already: false, "always");

            case MCPApprovalDecision.ApprovedForSession session:
                var expiresAt = _approvals.TemporaryGrantExpiration(profile.Id);
                Record(tool, profile.UniqueName, MCPActivityOutcome.Approved, L10n.Tr("router.pre_term.approved_temp", session.Minutes), preview);
                return Granted(already: false, "temporary", expiresAt, expiresAt is { } expiry ? SecondsUntil(expiry) : null, session.Minutes);

            case MCPApprovalDecision.ApprovedOnce:
                Record(tool, profile.UniqueName, MCPActivityOutcome.Approved, L10n.Tr("router.pre_term.approved_once"), preview);
                return Granted(already: false, "once");

            case MCPApprovalDecision.Rejected rejected:
                Record(tool, profile.UniqueName, MCPActivityOutcome.Rejected, rejected.Reason, preview);
                return ToolError(id, $"USER_REJECTED: {rejected.Reason}");

            default:
                Record(tool, profile.UniqueName, MCPActivityOutcome.Rejected, L10n.Tr("router.pre_term.timeout_detail"), preview);
                return ToolError(id, L10n.Tr("router.pre_term.timeout_err", profile.UniqueName, _store.SecurityPolicy.ApprovalTimeoutSeconds));
        }
    }

    private async Task<JSONRPCResponse> HandleRequestSpecialKeyApprovalAsync(JSONRPCId? id, JSONObject args)
    {
        if (!IsValidSlot(Int(args, "slot"))) return ToolError(id, L10n.Tr("router.key.invalid_slot"));
        var slotNumber = (int)Int(args, "slot")!.Value;
        const string tool = "request_special_key_approval";
        var slotTitle = L10n.Tr("special_keys.slot_title", slotNumber);

        // A terminal is optional; when one is named it must not be read-only.
        TerminalProfile? targetProfile = null;
        if (ExtractIdArg(args) is not null || Str(args, "unique_name") is { Length: > 0 })
        {
            if (!TryResolveProfile(args, out var profile, out var error)) return ToolError(id, error);
            if (_store.EffectiveMCPAccess(profile) == MCPAccessLevel.ReadOnly)
            {
                var reason = L10n.Tr("risk.read_only");
                Record(tool, profile.UniqueName, MCPActivityOutcome.Blocked, reason, slotTitle);
                return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
            }
            targetProfile = profile;
        }

        if (_specialKeys.Slot(slotNumber) is not { IsConfigured: true } slot)
        {
            Record(tool, targetProfile?.UniqueName ?? slotTitle, MCPActivityOutcome.Failed, L10n.Tr("router.pre_key.not_configured_detail"), slotTitle);
            return ToolError(id, L10n.Tr("router.key.not_configured", slotNumber));
        }

        var now = _time.GetUtcNow();
        _specialKeys.PruneExpiredGrants(now);

        JSONRPCResponse Granted(bool already, string grantKind, SpecialKeyGrant? grant, DateTimeOffset at, int? grantedMinutes = null)
        {
            var payload = new JSONObject
            {
                ["approved"] = true,
                ["already_approved"] = already,
                ["slot"] = slotNumber,
                ["label"] = slot.DisplayName,
                ["mcp_grant"] = grantKind,
                ["expires_at"] = grant?.ExpiresAt is { } expiry ? Iso8601(expiry) : null,
                ["remaining_seconds"] = Opt(grant?.RemainingSeconds(at)),
            };
            if (grantedMinutes is { } minutes) payload["granted_minutes"] = minutes;
            return ToolSuccess(id, EncodeJSON(payload));
        }

        if (_specialKeys.ActiveGrant(slotNumber, now) is { } active)
        {
            Record(tool, targetProfile?.UniqueName ?? slotTitle, MCPActivityOutcome.Succeeded,
                L10n.Tr("router.pre_key.already_active", slotNumber, active.StatusDescription(now)), slot.MaskedSummary());
            return Granted(already: true, active.McpGrantKind, active, now);
        }

        var userReason = TrimmedStr(args, "reason");
        int? requestedMinutes = Int(args, "duration_minutes") is { } minutes ? Clamp(minutes, 1, 480) : null;
        var maskedPreview = slot.MaskedSummary();
        if (userReason is { Length: > 0 }) maskedPreview += "\n" + L10n.Tr("router.pre_key.reason_prefix", userReason);

        var reasons = new List<string> { L10n.Tr("router.pre_key.reason", slotNumber, slot.DisplayName) };
        if (targetProfile?.Kind == TerminalKind.Ssh) reasons.Add(L10n.Tr("router.pre_key.reason_ssh"));

        var targetName = targetProfile?.UniqueName ?? L10n.Tr("router.pre_key.no_target");
        var decision = await _specialKeyApprovals.RequestApprovalAsync(new SpecialKeyApprovalRequest
        {
            Slot = slotNumber,
            KeyLabel = slot.DisplayName,
            MaskedPreview = maskedPreview,
            TargetTerminalId = targetProfile?.Id,
            TargetName = targetName,
            TargetGroup = targetProfile is null ? null : _store.GroupById(targetProfile.GroupId)?.Name,
            TargetKind = targetProfile?.Kind,
            Reasons = reasons.ToValueList(),
            TimeoutSeconds = _store.SecurityPolicy.ApprovalTimeoutSeconds,
            IsPreApproval = true,
            RequestedDurationMinutes = requestedMinutes,
        });
        switch (decision)
        {
            case SpecialKeyApprovalDecision.ApprovedOnce:
                _specialKeys.GrantMCPSingleUse(slotNumber);
                Record(tool, targetName, MCPActivityOutcome.Approved, L10n.Tr("router.pre_key.approved_once", slotNumber), slot.MaskedSummary());
                return Granted(already: false, "once", grant: null, now);

            case SpecialKeyApprovalDecision.ApprovedForDuration duration:
                _specialKeys.GrantMCPAccess(slotNumber, duration.Minutes);
                Record(tool, targetName, MCPActivityOutcome.Approved,
                    L10n.Tr("router.pre_key.approved_duration", slotNumber, FormatDurationShort(duration.Minutes)), slot.MaskedSummary());
                return Granted(already: false, "temporary", _specialKeys.ActiveGrant(slotNumber), _time.GetUtcNow(), duration.Minutes);

            case SpecialKeyApprovalDecision.ApprovedUntilAppExit:
                _specialKeys.GrantMCPAccessUntilExit(slotNumber);
                Record(tool, targetName, MCPActivityOutcome.Approved, L10n.Tr("router.pre_key.approved_until_quit", slotNumber), slot.MaskedSummary());
                return Granted(already: false, "until_exit", grant: null, now);

            case SpecialKeyApprovalDecision.Rejected rejected:
                Record(tool, targetName, MCPActivityOutcome.Rejected, rejected.Reason, slot.MaskedSummary());
                return ToolError(id, $"USER_REJECTED: {rejected.Reason}");

            default:
                Record(tool, targetName, MCPActivityOutcome.Rejected, L10n.Tr("router.pre_key.timeout_detail"), slot.MaskedSummary());
                return ToolError(id, L10n.Tr("router.pre_key.timeout_err", slotNumber, _store.SecurityPolicy.ApprovalTimeoutSeconds));
        }
    }
}
