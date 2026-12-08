namespace ZDMCPTerm.Core.Models;

/// <summary>Where a live terminal session is: the macOS <c>TerminalSessionStatus</c> enum.</summary>
public abstract record TerminalSessionStatus
{
    private TerminalSessionStatus()
    {
    }

    public sealed record Idle : TerminalSessionStatus;

    public sealed record Connecting : TerminalSessionStatus;

    public sealed record Running : TerminalSessionStatus;

    public sealed record AwaitingApproval : TerminalSessionStatus;

    /// <summary>The program ended; <paramref name="Code"/> is its exit code when known.</summary>
    public sealed record Disconnected(int? Code) : TerminalSessionStatus;

    /// <summary>The name MCP clients see.</summary>
    public string StatusString => this switch
    {
        Idle => "idle",
        Connecting => "connecting",
        Running => "running",
        AwaitingApproval => "awaiting_approval",
        _ => "disconnected",
    };

    public bool IsActive => this is Connecting or Running or AwaitingApproval;

    public bool IsDisconnected => this is Disconnected;

    public int? ExitCode => (this as Disconnected)?.Code;
}
