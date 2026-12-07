using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.Security;

public abstract record MCPApprovalDecision
{
    private MCPApprovalDecision()
    {
    }

    public sealed record ApprovedOnce : MCPApprovalDecision;

    public sealed record ApprovedForSession(int Minutes) : MCPApprovalDecision;

    public sealed record ApprovedAlways : MCPApprovalDecision;

    public sealed record Rejected(string Reason) : MCPApprovalDecision;

    public sealed record TimedOut : MCPApprovalDecision;
}

public sealed record MCPApprovalRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public required string ToolName { get; init; }
    public Guid? TargetTerminalId { get; init; }
    public required string TargetName { get; init; }
    public string? TargetGroup { get; init; }
    public TerminalKind? TargetKind { get; init; }
    public required string CommandPreview { get; init; }
    public required ValueList<string> Reasons { get; init; }
    public int TimeoutSeconds { get; init; } = 60;
    public bool IsPreApproval { get; init; }
    public int? RequestedDurationMinutes { get; init; }
}

/// <summary>
/// Port of the macOS <c>MCPApprovalManager</c>: MCP commands waiting for the user, the per-terminal grants their
/// answers leave (single-use and timed), and the activity log. Thread-safe; see <see cref="ApprovalQueue{TRequest,TDecision}"/>
/// for when events are raised.
/// </summary>
public sealed class MCPApprovalManager
{
    public const int MaxActivityEntries = 300;

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly ApprovalQueue<MCPApprovalRequest, MCPApprovalDecision> _queue;
    private readonly Dictionary<Guid, DateTimeOffset> _temporaryGrants = [];
    private readonly HashSet<Guid> _singleUseGrants = [];
    private readonly List<MCPActivityEntry> _activityLog = [];

    public MCPApprovalManager(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _queue = new(_gate, _time, request => request.Id, request => request.TimeoutSeconds,
            new MCPApprovalDecision.TimedOut(), () => Changed?.Invoke());
    }

    /// <summary>A request started waiting (for example: flash the taskbar button).</summary>
    public event Action<MCPApprovalRequest>? ApprovalRequested
    {
        add => _queue.Requested += value;
        remove => _queue.Requested -= value;
    }

    /// <summary>A request was approved, rejected or timed out.</summary>
    public event Action<MCPApprovalRequest, MCPApprovalDecision>? ApprovalResolved
    {
        add => _queue.Resolved += value;
        remove => _queue.Resolved -= value;
    }

    /// <summary>The pending requests, the grants or the activity log changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<MCPApprovalRequest> PendingRequests => _queue.Pending;

    /// <summary>Newest first, at most <see cref="MaxActivityEntries"/>.</summary>
    public IReadOnlyList<MCPActivityEntry> ActivityLog
    {
        get
        {
            lock (_gate) return [.. _activityLog];
        }
    }

    /// <summary>True for a single-use grant or an unexpired timed grant (an expired one is dropped).</summary>
    public bool HasActiveTemporaryGrant(Guid? terminalId)
    {
        if (terminalId is not { } id) return false;
        lock (_gate)
        {
            if (_singleUseGrants.Contains(id)) return true;
            if (!_temporaryGrants.TryGetValue(id, out var expiresAt)) return false;
            if (expiresAt > _time.GetUtcNow()) return true;
            _temporaryGrants.Remove(id);
            return false;
        }
    }

    public bool HasSingleUseGrant(Guid? terminalId)
    {
        if (terminalId is not { } id) return false;
        lock (_gate) return _singleUseGrants.Contains(id);
    }

    public bool ConsumeSingleUseGrantIfNeeded(Guid? terminalId)
    {
        if (terminalId is not { } id) return false;
        bool removed;
        lock (_gate) removed = _singleUseGrants.Remove(id);
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>When the timed grant for the terminal ends, or <c>null</c> if it has none (read-only).</summary>
    public DateTimeOffset? TemporaryGrantExpiration(Guid? terminalId)
    {
        if (terminalId is not { } id) return null;
        lock (_gate)
        {
            return _temporaryGrants.TryGetValue(id, out var expiresAt) && expiresAt > _time.GetUtcNow() ? expiresAt : null;
        }
    }

    public void RevokeTemporaryGrants()
    {
        lock (_gate)
        {
            _temporaryGrants.Clear();
            _singleUseGrants.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>Waits until the user answers or <see cref="MCPApprovalRequest.TimeoutSeconds"/> (at least 1) pass.</summary>
    public Task<MCPApprovalDecision> RequestApprovalAsync(MCPApprovalRequest request) => _queue.RequestAsync(request);

    /// <summary>Approves once; a pre-approval also leaves a single-use grant for its terminal.</summary>
    /// <returns><c>false</c> if the request was no longer waiting.</returns>
    public bool ApproveOnce(Guid requestId) =>
        _queue.Resolve(requestId, new MCPApprovalDecision.ApprovedOnce(), request =>
        {
            if (request.IsPreApproval && request.TargetTerminalId is { } id) _singleUseGrants.Add(id);
        });

    /// <summary>Approves and lets the terminal skip prompts for <paramref name="minutes"/> (at least 1).</summary>
    public bool ApproveTemporarily(Guid requestId, int minutes = 10)
    {
        var clampedMinutes = Math.Max(1, minutes);
        return _queue.Resolve(requestId, new MCPApprovalDecision.ApprovedForSession(clampedMinutes), request =>
        {
            if (request.TargetTerminalId is not { } id) return;
            _singleUseGrants.Remove(id);
            _temporaryGrants[id] = _time.GetUtcNow().AddMinutes(clampedMinutes);
        });
    }

    public bool ApproveAlways(Guid requestId) => _queue.Resolve(requestId, new MCPApprovalDecision.ApprovedAlways());

    public bool Reject(Guid requestId, string? reason = null) =>
        _queue.Resolve(requestId, new MCPApprovalDecision.Rejected(reason ?? L10n.Tr("approval.default_reject_mcp")));

    public void RecordActivity(MCPActivityEntry entry)
    {
        lock (_gate)
        {
            _activityLog.Insert(0, entry);
            if (_activityLog.Count > MaxActivityEntries)
            {
                _activityLog.RemoveRange(MaxActivityEntries, _activityLog.Count - MaxActivityEntries);
            }
        }
        Changed?.Invoke();
    }

    public void ClearActivityLog()
    {
        lock (_gate) _activityLog.Clear();
        Changed?.Invoke();
    }
}
