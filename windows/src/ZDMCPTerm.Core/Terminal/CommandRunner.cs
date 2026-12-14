using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>What <c>run_command</c> asks of a session.</summary>
public sealed record CommandRunRequest(string Command)
{
    /// <summary>Clamped to 0.5–60 seconds.</summary>
    public double TimeoutSeconds { get; init; } = 5;

    /// <summary>How long output must pause to count as settled, where nothing tells when the command ends.</summary>
    public ulong IdleWaitMilliseconds { get; init; } = 350;

    /// <summary>Returns as soon as the command's output, without the echoed command, matches this regular expression.</summary>
    public string? WaitForPattern { get; init; }

    /// <summary>Types the command even while another program runs in the session.</summary>
    public bool AllowBusy { get; init; }

    public bool IncludeScreenTail { get; init; }
}

/// <summary>
/// Types a command into a session and waits for it to end. Port of the macOS <c>CommandRunner</c>, shared by the app's
/// sessions and the headless ones.
/// </summary>
/// <remarks>
/// The end of a command is known from the shell's OSC 133 marks. Without them it is not known: the call returns when
/// the output pauses, and the result says so with <see cref="CommandRunResult.Completed"/> null. (macOS also knows it
/// for a local shell without marks, from the terminal's foreground process, which a Windows console does not have.)
/// </remarks>
internal sealed class CommandRunner
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Without any mark for this long after the output paused, the shell is not going to send one, as when it waits
    /// for the rest of an unfinished command.
    /// </summary>
    private static readonly TimeSpan MissingMarkWait = TimeSpan.FromSeconds(1.5);

    private static readonly string[] LineEnds = ["\r\n", "\r", "\n"];

    public required string SessionName { get; init; }

    public required OutputRingBuffer Buffer { get; init; }

    public required ShellActivityTracker Tracker { get; init; }

    public required bool IsSSH { get; init; }

    public required Func<TerminalSessionStatus> Status { get; init; }

    /// <summary>The program a local shell runs, if it can be found.</summary>
    public required Func<string?> ProgramName { get; init; }

    public required Action<byte[]> Write { get; init; }

    public required Func<string> ScreenTail { get; init; }

    /// <exception cref="TerminalSessionException">Another program runs in the session, or its own program ended.</exception>
    public async Task<CommandRunResult> RunAsync(CommandRunRequest request)
    {
        if (Tracker.IsRunInFlight && !request.AllowBusy) throw Busy();
        Tracker.BeginRun();
        try
        {
            return await RunCoreAsync(request);
        }
        finally
        {
            Tracker.EndRun();
        }
    }

    private TerminalSessionException Busy() => new(new TerminalSessionError.Busy(SessionName, ProgramName()));

    private async Task<CommandRunResult> RunCoreAsync(CommandRunRequest request)
    {
        // A command typed before a shell's first prompt is shown twice and can be read by a program its profile runs,
        // so a new local session gets a moment to start.
        while (!IsSSH && Status().IsActive && Tracker.IsWaitingForFirstPrompt) await Task.Delay(PollInterval);
        if (!Status().IsActive) throw new TerminalSessionException(new TerminalSessionError.NotRunning(SessionName));

        var before = Tracker.Current;
        var wasBusy = before.State == ShellPromptState.Running;
        if (wasBusy && !request.AllowBusy) throw Busy();

        var startSeq = Buffer.LatestSeq;
        Write(Encoding.UTF8.GetBytes(request.Command + "\r"));

        var clock = Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 0.5, 60));
        var idleWait = TimeSpan.FromMilliseconds(Math.Max(request.IdleWaitMilliseconds, 150));
        var lineCount = request.Command.Split(LineEnds, StringSplitOptions.None).Length;
        // The shell runs the lines of a command one by one, each with its own marks.
        var settleWait = TimeSpan.FromMilliseconds(lineCount > 1 ? 350 : 100);
        var searchedSeq = startSeq;
        var matched = false;
        var timedOut = false;
        var progress = Progress.Running;

        while (true)
        {
            await Task.Delay(PollInterval);
            if (!Status().IsActive)
            {
                progress = Progress.Unknown;
                break;
            }
            var latestSeq = Buffer.LatestSeq;
            if (request.WaitForPattern is { } pattern && latestSeq != searchedSeq)
            {
                searchedSeq = latestSeq;
                var marksOutput = Tracker.MarksCommandOutput;
                var remaining = timeout - clock.Elapsed;
                matched = await Task.Run(() => Matches(pattern, OutputOf(startSeq, lineCount, marksOutput), remaining));
            }
            progress = ProgressSince(before, wasBusy, sawOutput: latestSeq > startSeq, idleWait, settleWait);
            if (matched || progress == Progress.Finished) break;
            if (clock.Elapsed >= timeout)
            {
                timedOut = true;
                break;
            }
            if (progress == Progress.Unknown && request.WaitForPattern is null) break;
        }

        var delta = Buffer.Read(startSeq, stripANSI: true);
        var marks = Tracker.Current;
        bool? completed = progress switch
        {
            Progress.Finished => true,
            Progress.Running => false,
            _ => timedOut ? false : null,
        };
        var status = Status();
        return new CommandRunResult(
            delta.Text,
            request.IncludeScreenTail ? ScreenTail() : null,
            delta.NextSeq,
            timedOut,
            status,
            status.IsDisconnected,
            status.ExitCode)
        {
            Completed = completed,
            CommandExitCode = completed == true && marks.FinishedCount > before.FinishedCount ? marks.LastExitCode : null,
            WaitForMatched = request.WaitForPattern is null ? null : matched,
            Truncated = Buffer.HasDroppedOutput(startSeq),
        };
    }

    private enum Progress
    {
        Finished,
        Running,

        /// <summary>Nothing tells whether the command ended, and its output has not paused yet.</summary>
        Settling,

        /// <summary>Nothing tells whether the command ended, and its output paused.</summary>
        Unknown,
    }

    private Progress ProgressSince(
        ShellActivityTracker.Snapshot before, bool wasBusy, bool sawOutput, TimeSpan idleWait, TimeSpan settleWait)
    {
        var marks = Tracker.Current;
        var now = DateTimeOffset.UtcNow;
        var idle = sawOutput ? now - Buffer.LastActivityDate : TimeSpan.Zero;

        // A command typed while another one ran ends after that one.
        var isOurs = !wasBusy || marks.StartedCount > before.StartedCount;
        if (marks.State == ShellPromptState.AtPrompt && marks.FinishedCount > before.FinishedCount && isOurs
            && now - marks.LastMarkAt >= settleWait)
        {
            return Progress.Finished;
        }
        if (!wasBusy && marks.State != ShellPromptState.Unknown)
        {
            var sawMark = marks.StartedCount > before.StartedCount || marks.FinishedCount > before.FinishedCount;
            return !sawMark && idle >= MissingMarkWait ? Progress.Unknown : Progress.Running;
        }
        return idle >= idleWait ? Progress.Unknown : Progress.Settling;
    }

    /// <summary>What the command printed so far, without the typed command the shell shows first.</summary>
    private string OutputOf(ulong startSeq, int lineCount, bool marksOutput)
    {
        const string commandStart = "\e]133;C";
        var raw = Buffer.Read(startSeq, stripANSI: false).Text;
        if (raw.IndexOf(commandStart, StringComparison.Ordinal) is >= 0 and var start) return ANSIStripper.Strip(raw[start..]);
        if (Buffer.HasDroppedOutput(startSeq)) return ANSIStripper.Strip(raw);
        return marksOutput ? "" : WithoutEcho(raw, lineCount);
    }

    /// <summary>
    /// <paramref name="raw"/> stripped, without the lines on which the terminal shows the typed command: the first
    /// ones, or, where the shell marks only its prompt, the first one and the rest of each line after such a mark.
    /// </summary>
    internal static string WithoutEcho(string raw, int lineCount)
    {
        const string promptEnd = "\e]" + ShellIntegration.PromptEndAwaitingLine;
        if (!raw.Contains(promptEnd, StringComparison.Ordinal))
        {
            return string.Join('\n', ANSIStripper.Strip(raw).Split('\n').Skip(lineCount));
        }
        var output = new StringBuilder();
        var position = AfterLineBreak(raw, 0);
        while (position < raw.Length)
        {
            var mark = raw.IndexOf(promptEnd, position, StringComparison.Ordinal);
            output.Append(raw, position, (mark < 0 ? raw.Length : mark) - position);
            if (mark < 0) break;
            position = AfterLineBreak(raw, mark);
        }
        return ANSIStripper.Strip(output.ToString());
    }

    private static int AfterLineBreak(string text, int start) =>
        text.IndexOf('\n', start) is >= 0 and var end ? end + 1 : text.Length;

    /// <summary>Gives up at <paramref name="timeLimit"/>, since a pattern can take very long to fail.</summary>
    private static bool Matches(string pattern, string text, TimeSpan timeLimit)
    {
        try
        {
            var limit = timeLimit > PollInterval ? timeLimit : PollInterval;
            return Regex.IsMatch(text, pattern, RegexOptions.Multiline | RegexOptions.CultureInvariant, limit);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
