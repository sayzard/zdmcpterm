using System.Globalization;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>The last lines of a session's output, for <c>read_terminal_screen</c>.</summary>
public sealed record TerminalScreenSnapshot(string Text, int Cols, int Rows, TerminalSessionStatus Status, ulong NextSeq);

/// <summary>What <c>run_command</c> saw after sending a command.</summary>
/// <param name="ScreenTail">The last lines of the screen, when the request asked for them.</param>
/// <param name="ExitCode">Exit code of the session's program after a disconnect, not of the command.</param>
public sealed record CommandRunResult(
    string Output,
    string? ScreenTail,
    ulong NextSeq,
    bool TimedOut,
    TerminalSessionStatus? Status = null,
    bool Disconnected = false,
    int? ExitCode = null)
{
    public TerminalSessionStatus Status { get; init; } = Status ?? new TerminalSessionStatus.Running();

    /// <summary>Whether the command ended; null when nothing tells, as over SSH to a shell without OSC 133 marks.</summary>
    public bool? Completed { get; init; }

    /// <summary>The command's own exit code, when the shell reported it (cmd.exe does not).</summary>
    public int? CommandExitCode { get; init; }

    /// <summary>Whether the output matched the request's pattern; null without one.</summary>
    public bool? WaitForMatched { get; init; }

    /// <summary>The command printed more than the output buffer holds, so <see cref="Output"/> lacks its start.</summary>
    public bool Truncated { get; init; }
}

/// <summary>The outcome of <c>reconnect_terminal</c>.</summary>
public sealed record SessionReconnectResult
{
    public required Guid SessionId { get; init; }
    public required Guid ProfileId { get; init; }
    public required int SessionIndex { get; init; }
    public required bool Reconnected { get; init; }
    public required bool Connected { get; init; }
    public bool AlreadyConnected { get; init; }
    public required TerminalSessionStatus Status { get; init; }
    public required int Attempts { get; init; }
    public required double ElapsedSeconds { get; init; }
    public required string Output { get; init; }
    public required string ScreenTail { get; init; }
    public required ulong NextSeq { get; init; }
    public bool TimedOut { get; init; }
    public bool RequiresInteraction { get; init; }
    public SSHInteractivePromptKind? InteractionPrompt { get; init; }
    public SSHFatalErrorKind? FatalError { get; init; }
    public string? Message { get; init; }
}

/// <summary>The state of a profile's main session (the first active one, else the last).</summary>
public sealed record TerminalRuntimeInfo(Guid ProfileId, TerminalSessionStatus Status, int Cols, int Rows, bool IsOpenInTab);

/// <summary>The bytes <c>send_input</c> sends for a key name such as <c>enter</c>, <c>up</c> or <c>ctrl+c</c>.</summary>
public static class TerminalControlKey
{
    /// <summary>
    /// The bytes for <paramref name="keyName"/> (trimmed, any case), or <c>null</c> for a name this does not know.
    /// <c>ctrl+x</c> and <c>c-x</c> take one letter from a to z.
    /// </summary>
    public static byte[]? Encode(string keyName)
    {
        var normalized = SwiftText.Lower(SwiftText.Trim(keyName));
        switch (normalized)
        {
            case "enter" or "return" or "cr": return [0x0D];
            case "lf" or "newline": return [0x0A];
            case "tab": return [0x09];
            case "escape" or "esc": return [0x1B];
            case "backspace" or "bs": return [0x7F];
            case "delete" or "del": return "\e[3~"u8.ToArray();
            case "space": return [0x20];
            case "up": return "\e[A"u8.ToArray();
            case "down": return "\e[B"u8.ToArray();
            case "right": return "\e[C"u8.ToArray();
            case "left": return "\e[D"u8.ToArray();
            case "home": return "\e[H"u8.ToArray();
            case "end": return "\e[F"u8.ToArray();
            case "pageup" or "pgup": return "\e[5~"u8.ToArray();
            case "pagedown" or "pgdn": return "\e[6~"u8.ToArray();
        }
        foreach (var (prefix, count) in new[] { ("ctrl+", 6), ("c-", 3) })
        {
            if (SwiftText.HasPrefix(normalized, prefix) && SwiftText.Count(normalized) == count
                && normalized[^1] is >= 'a' and <= 'z' && SwiftText.Characters(normalized).Last().Length == 1)
            {
                return [(byte)(normalized[^1] - 0x60)];
            }
        }
        return null;
    }
}

/// <summary>
/// Line ends for a Windows console. cmd and PowerShell in a pseudoconsole end a line only at a carriage return and
/// drop a line feed inside one, so "ec\nho x" runs as "echo x" while the risk check sees two lines "ec" and "ho x".
/// Text meant as lines is sent with each line feed as the carriage return Enter sends, so the shell runs the lines
/// that were checked (and, as on macOS, "ls\n" runs).
/// </summary>
public static class ConsoleLineEnds
{
    /// <summary>Each "\r\n" and each lone "\n" as "\r", as a terminal pastes text into a console.</summary>
    public static string EnterForLineFeeds(string text) =>
        text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
}

/// <summary>Why a session call failed. <see cref="Message"/> is localized when read.</summary>
public abstract record TerminalSessionError
{
    private TerminalSessionError()
    {
    }

    public sealed record NotRunning(string Name) : TerminalSessionError;

    public sealed record Disconnected(string Name, int? ExitCode) : TerminalSessionError;

    /// <param name="Process">The program running there, when its name is known.</param>
    public sealed record Busy(string Name, string? Process) : TerminalSessionError;

    public sealed record InvalidControlKey(string Key) : TerminalSessionError;

    public sealed record FailedToStart(string Reason) : TerminalSessionError;

    public string Message => this switch
    {
        NotRunning e => L10n.Tr("err.session.not_running", e.Name),
        Disconnected e => L10n.Tr("err.session.disconnected", e.Name,
            e.ExitCode is { } code ? $" (exit code {code.ToString(CultureInfo.InvariantCulture)})" : ""),
        Busy e => L10n.Tr("err.session.busy", e.Name, e.Process is { } process ? $" ('{process}')" : ""),
        InvalidControlKey e => L10n.Tr("err.session.invalid_key", e.Key),
        FailedToStart e => L10n.Tr("err.session.failed_to_start", e.Reason),
        _ => throw new InvalidOperationException(),
    };
}

public sealed class TerminalSessionException(TerminalSessionError error) : Exception
{
    public TerminalSessionError Error { get; } = error;

    public override string Message => Error.Message;
}

/// <summary>
/// The live sessions the MCP router drives: the app's tabs and panes, or a headless set in tests. Port of the macOS
/// <c>TerminalSessionManaging</c> protocol. A saved profile can have several sessions at once (split panes).
/// The router may call from several threads at once, so an implementation either is thread-safe or is driven from
/// one thread (the app runs the router on its UI thread, as macOS runs it on the main actor).
/// </summary>
public interface ITerminalSessionManager
{
    TerminalRuntimeInfo RuntimeInfo(Guid profileId);

    /// <summary>The sessions of a profile, by session index.</summary>
    IReadOnlyList<LiveSessionSummary> LiveSessions(Guid profileId);

    /// <summary>Every session, by profile id (as upper-case text) and then session index.</summary>
    IReadOnlyList<LiveSessionSummary> AllLiveSessions();

    LiveSessionSummary? LiveSession(Guid sessionId);

    /// <summary>
    /// Starts a session of <paramref name="profile"/>, or (without <paramref name="forceNew"/>) returns its first active
    /// session, restarting its first session when none is active.
    /// </summary>
    /// <exception cref="TerminalSessionException">The program could not be started.</exception>
    Guid OpenSession(TerminalProfile profile, bool focusTab, bool forceNew);

    Task<SessionReconnectResult> ReconnectSessionAsync(
        Guid? sessionId,
        TerminalProfile profile,
        bool focusTab,
        bool force,
        bool waitUntilConnected,
        double initialDelaySeconds,
        double timeoutSeconds,
        double retryIntervalSeconds);

    void CloseSession(Guid sessionId);

    void CloseSessions(Guid profileId);

    /// <exception cref="TerminalSessionException">No such session, or it is not running.</exception>
    void SendInput(Guid sessionId, byte[] data);

    /// <exception cref="TerminalSessionException">No such session, it is not running, or another program runs in it.</exception>
    Task<CommandRunResult> RunCommandAsync(Guid sessionId, CommandRunRequest request);

    /// <summary>Whether a session can take a new command, and what it runs if not.</summary>
    TerminalActivity Activity(Guid sessionId);

    /// <exception cref="TerminalSessionException">No such session.</exception>
    TerminalScreenSnapshot ReadScreen(Guid sessionId, int maxLines, bool includeANSI);

    /// <exception cref="TerminalSessionException">No such session.</exception>
    OutputReadResult ReadOutput(Guid sessionId, ulong sinceSeq, bool stripANSI);

    /// <summary>The session whose pane has keyboard focus in the selected tab, or <c>null</c>.</summary>
    Guid? FocusedSessionId => null;

    /// <summary>
    /// The working directory of the session's program (it follows <c>cd</c>), or <c>null</c> when it is not known.
    /// For an SSH session it would be the local <c>ssh</c> process's, so callers use it only for local sessions.
    /// </summary>
    string? WorkingDirectory(Guid sessionId) => null;
}

/// <summary>A flag that makes callbacks of a stopped or restarted process do nothing.</summary>
public sealed class ProcessLifecycleToken
{
    private volatile bool _cancelled;

    public bool IsCancelled => _cancelled;

    public void Cancel() => _cancelled = true;
}

internal static class TerminalSessionText
{
    /// <summary>The first 8 characters of the id as macOS prints it, lower case.</summary>
    public static string ShortId(Guid id) => id.ToString("N")[..8];
}
