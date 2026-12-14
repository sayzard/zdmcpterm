using System.Globalization;
using System.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>What a session's shell last reported about itself with OSC 133 marks.</summary>
public enum ShellPromptState
{
    /// <summary>The shell has sent no marks: it has no shell integration, or has not shown its first prompt yet.</summary>
    Unknown,
    AtPrompt,
    Running,
}

/// <summary>
/// Follows the OSC 133 marks (<c>ESC ] 133 ; A|B|C|D BEL</c>) in a session's output: <c>A</c> starts a prompt,
/// <c>B</c> ends it, <c>C</c> starts a command's output, and <c>D;code</c> ends a command. Port of the macOS
/// <c>ShellActivityTracker</c>. <see cref="ShellIntegration"/> makes local shells send them, and a remote shell that
/// sends them itself (such as fish 4) works over SSH the same way. Thread-safe: the reader thread feeds it.
/// </summary>
public sealed class ShellActivityTracker
{
    /// <param name="State">What the last mark says.</param>
    /// <param name="StartedCount">Commands whose start was marked.</param>
    /// <param name="LastMarkAt">When the last mark arrived (<see cref="DateTimeOffset.MinValue"/> before any).</param>
    public readonly record struct Snapshot(
        ShellPromptState State, int StartedCount, int FinishedCount, int? LastExitCode, DateTimeOffset LastMarkAt);

    /// <summary>
    /// How long a shell with integration may take to show its first prompt before it counts as not having any.
    /// PowerShell loads .NET and the user's profile first, which takes longer than a macOS shell.
    /// </summary>
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private OSC133Scanner _scanner = new();
    private Snapshot _current;
    private bool _marksExpected;
    private DateTimeOffset _beganAt = DateTimeOffset.MinValue;
    private bool _printedSomething;
    private bool _marksCommandOutput;
    private int _runsInFlight;

    /// <summary>Forgets everything for a newly started program.</summary>
    /// <param name="expectsMarks"><see cref="ShellIntegration"/> set the shell up.</param>
    public void Begin(bool expectsMarks)
    {
        lock (_gate)
        {
            _scanner = new OSC133Scanner();
            _current = default;
            _marksExpected = expectsMarks;
            _beganAt = DateTimeOffset.UtcNow;
            _printedSomething = false;
            _marksCommandOutput = false;
        }
    }

    public void Consume(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            _printedSomething = true;
            _scanner.Scan(data, OnMark);
        }
    }

    public Snapshot Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    /// <summary>Whether the shell has just started and has not shown its first prompt, as far as can be told.</summary>
    internal bool IsWaitingForFirstPrompt
    {
        get
        {
            lock (_gate)
            {
                if (_current.State != ShellPromptState.Unknown) return false;
                var age = DateTimeOffset.UtcNow - _beganAt;
                return _marksExpected ? age < StartupGrace : !_printedSomething && age < TimeSpan.FromSeconds(1);
            }
        }
    }

    /// <summary>The shell sends a <c>C</c> mark itself, so a command's output begins right after one.</summary>
    internal bool MarksCommandOutput
    {
        get
        {
            lock (_gate) return _marksCommandOutput;
        }
    }

    internal bool IsRunInFlight
    {
        get
        {
            lock (_gate) return _runsInFlight > 0;
        }
    }

    internal void BeginRun()
    {
        lock (_gate) _runsInFlight++;
    }

    internal void EndRun()
    {
        lock (_gate) _runsInFlight--;
    }

    // Called with _gate held.
    private void OnMark(OSC133Mark mark, int? exitCode)
    {
        switch (mark)
        {
            case OSC133Mark.Prompt:
                _current = _current with { State = ShellPromptState.AtPrompt };
                break;
            case OSC133Mark.CommandStart or OSC133Mark.CommandLineEntered:
                _marksCommandOutput = mark == OSC133Mark.CommandStart;
                _current = _current with { State = ShellPromptState.Running, StartedCount = _current.StartedCount + 1 };
                break;
            case OSC133Mark.CommandEnd when _current.State == ShellPromptState.Unknown:
                // A shell's first prompt also reports an end, before any command. Unlike on macOS it can come without
                // an A: ShellIntegration sends none (see there).
                _current = _current with { State = ShellPromptState.AtPrompt };
                break;
            case OSC133Mark.CommandEnd:
                _current = _current with
                {
                    State = ShellPromptState.AtPrompt, FinishedCount = _current.FinishedCount + 1, LastExitCode = exitCode,
                };
                break;
        }
        _current = _current with { LastMarkAt = DateTimeOffset.UtcNow };
    }
}

internal enum OSC133Mark
{
    /// <summary>A prompt starts (<c>A</c>) or ends (<c>B</c>).</summary>
    Prompt,
    CommandStart,

    /// <summary>The line break after a prompt that ended with <see cref="ShellIntegration.PromptEndAwaitingLine"/>.</summary>
    CommandLineEntered,
    CommandEnd,
}

/// <summary>Picks OSC 133 marks out of a byte stream; a mark can be split across reads.</summary>
internal sealed class OSC133Scanner
{
    private enum State
    {
        Ground,
        Escape,
        Osc,
        OscEscape,
    }

    /// <summary>Longest mark kept; other OSC sequences (titles, clipboard, images) are skipped without storing them.</summary>
    private const int MaximumPayloadLength = 256;

    private static ReadOnlySpan<byte> Prefix => "133;"u8;

    private readonly List<byte> _payload = [];
    private State _state = State.Ground;
    private bool _isCandidate;
    private bool _awaitsLineBreak;

    public void Scan(ReadOnlySpan<byte> data, Action<OSC133Mark, int?> onMark)
    {
        var index = 0;
        while (index < data.Length)
        {
            if (_state == State.Ground)
            {
                var rest = data[index..];
                var found = _awaitsLineBreak ? rest.IndexOfAny((byte)0x1B, (byte)'\n') : rest.IndexOf((byte)0x1B);
                if (found < 0) return;
                if (rest[found] == '\n')
                {
                    _awaitsLineBreak = false;
                    onMark(OSC133Mark.CommandLineEntered, null);
                }
                else
                {
                    _state = State.Escape;
                }
                index += found + 1;
                continue;
            }
            var value = data[index++];
            switch (_state)
            {
                case State.Escape:
                    BeginSequence(value);
                    break;
                case State.Osc when value == 0x07:
                    Finish(onMark);
                    break;
                case State.Osc when value == 0x1B:
                    _state = State.OscEscape;
                    break;
                case State.Osc:
                    Append(value);
                    break;
                case State.OscEscape when value == '\\': // ESC \ ends the sequence
                    Finish(onMark);
                    break;
                case State.OscEscape: // another sequence cut this one off
                    BeginSequence(value);
                    break;
            }
        }
    }

    private void BeginSequence(byte value)
    {
        switch (value)
        {
            case (byte)']':
                _state = State.Osc;
                _payload.Clear();
                _isCandidate = true;
                break;
            case 0x1B:
                _state = State.Escape;
                break;
            default:
                _state = State.Ground;
                break;
        }
    }

    private void Append(byte value)
    {
        if (!_isCandidate) return;
        var position = _payload.Count;
        if (position >= MaximumPayloadLength || (position < Prefix.Length && Prefix[position] != value))
        {
            _isCandidate = false;
            return;
        }
        _payload.Add(value);
    }

    private void Finish(Action<OSC133Mark, int?> onMark)
    {
        _state = State.Ground;
        if (!_isCandidate || _payload.Count <= Prefix.Length) return;
        var payload = Encoding.ASCII.GetString([.. _payload]);
        var fields = payload[Prefix.Length..].Split(';');
        if (fields[0] is "A" or "B" or "C" or "D") _awaitsLineBreak = payload == ShellIntegration.PromptEndAwaitingLine;
        switch (fields[0])
        {
            case "A" or "B": onMark(OSC133Mark.Prompt, null); break;
            case "C": onMark(OSC133Mark.CommandStart, null); break;
            case "D":
                onMark(OSC133Mark.CommandEnd, fields.Length > 1
                    && int.TryParse(fields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? code : null);
                break;
        }
    }
}

/// <summary>Whether a session can take a new command.</summary>
/// <param name="Busy">
/// Null when it cannot be known, as for an SSH session whose remote shell sends no OSC 133 marks. Unlike on macOS,
/// only the marks tell: a Windows console has no foreground process.
/// </param>
/// <param name="ForegroundProcess">The program running in a local session, when one is and it can be found.</param>
public sealed record TerminalActivity(bool? Busy, string? ForegroundProcess)
{
    public static readonly TerminalActivity Unknown = new(null, null);

    /// <param name="programName">Looks up the program a local shell runs; called only when the session is busy.</param>
    /// <param name="countsRunInFlight">Whether a <c>run_command</c> call that is still waiting makes the session busy.</param>
    internal static TerminalActivity Of(ShellActivityTracker tracker, Func<string?> programName, bool countsRunInFlight = true)
    {
        bool? busy = countsRunInFlight && tracker.IsRunInFlight
            ? true
            : tracker.Current.State switch
            {
                ShellPromptState.Running => true,
                ShellPromptState.AtPrompt => false,
                _ => null,
            };
        return new TerminalActivity(busy, busy == true ? programName() : null);
    }
}
