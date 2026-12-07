namespace ZDMCPTerm.Core.Models;

public enum MCPActivityOutcome
{
    Succeeded,
    PendingApproval,
    Approved,
    Rejected,
    Blocked,
    Failed,
}

/// <summary>One line of the MCP activity log (kept in memory only).</summary>
public sealed record MCPActivityEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public required string ToolName { get; init; }
    public required string TargetDescription { get; init; }
    public string? CommandPreview { get; init; }
    public required MCPActivityOutcome Outcome { get; init; }
    public required string Detail { get; init; }
}
