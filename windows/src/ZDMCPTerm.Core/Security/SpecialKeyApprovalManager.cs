using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.Security;

/// <summary>The user's answer to an MCP request to type a special key (independent of MCP command approvals).</summary>
public abstract record SpecialKeyApprovalDecision
{
    private SpecialKeyApprovalDecision()
    {
    }

    public sealed record ApprovedOnce : SpecialKeyApprovalDecision;

    public sealed record ApprovedForDuration(int Minutes) : SpecialKeyApprovalDecision;

    public sealed record ApprovedUntilAppExit : SpecialKeyApprovalDecision;

    public sealed record Rejected(string Reason) : SpecialKeyApprovalDecision;

    public sealed record TimedOut : SpecialKeyApprovalDecision;
}

/// <summary>Raised when MCP asks for a special key slot (1–3) it has no grant for. Never carries the secret.</summary>
public sealed record SpecialKeyApprovalRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public required int Slot { get; init; }
    public required string KeyLabel { get; init; }
    public required string MaskedPreview { get; init; }
    public Guid? TargetTerminalId { get; init; }
    public required string TargetName { get; init; }
    public string? TargetGroup { get; init; }
    public TerminalKind? TargetKind { get; init; }
    public required ValueList<string> Reasons { get; init; }
    public int TimeoutSeconds { get; init; } = 60;
    public bool IsPreApproval { get; init; }
    public int? RequestedDurationMinutes { get; init; }
}

/// <summary>
/// Port of the macOS <c>SpecialKeyApprovalManager</c>: its own queue, kept apart from
/// <see cref="MCPApprovalManager"/> so MCP policies (Auto-Approve, Always Allow) never grant a special key. The
/// grants themselves live in <see cref="SpecialKeyStore"/>.
/// </summary>
public sealed class SpecialKeyApprovalManager
{
    private readonly Lock _gate = new();
    private readonly ApprovalQueue<SpecialKeyApprovalRequest, SpecialKeyApprovalDecision> _queue;
    private int _defaultGrantMinutes;

    public SpecialKeyApprovalManager(int defaultGrantMinutes = 60, TimeProvider? time = null)
    {
        _defaultGrantMinutes = Math.Max(1, defaultGrantMinutes);
        _queue = new(_gate, time ?? TimeProvider.System, request => request.Id, request => request.TimeoutSeconds,
            new SpecialKeyApprovalDecision.TimedOut(), () => Changed?.Invoke());
    }

    public event Action<SpecialKeyApprovalRequest>? ApprovalRequested
    {
        add => _queue.Requested += value;
        remove => _queue.Requested -= value;
    }

    public event Action<SpecialKeyApprovalRequest, SpecialKeyApprovalDecision>? ApprovalResolved
    {
        add => _queue.Resolved += value;
        remove => _queue.Resolved -= value;
    }

    /// <summary>The pending requests changed.</summary>
    public event Action? Changed;

    /// <summary>The duration the approval dialog offers first (at least 1 minute; independent of MCP policy).</summary>
    public int DefaultGrantMinutes
    {
        get => Volatile.Read(ref _defaultGrantMinutes);
        set => Volatile.Write(ref _defaultGrantMinutes, Math.Max(1, value));
    }

    public IReadOnlyList<SpecialKeyApprovalRequest> PendingRequests => _queue.Pending;

    public Task<SpecialKeyApprovalDecision> RequestApprovalAsync(SpecialKeyApprovalRequest request) => _queue.RequestAsync(request);

    public bool ApproveOnce(Guid requestId) => _queue.Resolve(requestId, new SpecialKeyApprovalDecision.ApprovedOnce());

    public bool ApproveForDuration(Guid requestId, int minutes) =>
        _queue.Resolve(requestId, new SpecialKeyApprovalDecision.ApprovedForDuration(Math.Max(1, minutes)));

    public bool ApproveUntilAppExit(Guid requestId) => _queue.Resolve(requestId, new SpecialKeyApprovalDecision.ApprovedUntilAppExit());

    public bool Reject(Guid requestId, string? reason = null) =>
        _queue.Resolve(requestId, new SpecialKeyApprovalDecision.Rejected(reason ?? L10n.Tr("approval.default_reject_key")));
}
