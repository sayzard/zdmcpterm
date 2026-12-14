using System.Text;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// <see cref="CommandRunner"/> with scripted shells, on any system. Port of the macOS <c>CommandRunnerTests</c>, whose
/// real shells are <see cref="ShellIntegrationTests"/> here.
/// </summary>
public sealed class CommandRunnerTests
{
    private const string End = "\e]133;D;{0}\a";
    private const string Start = "\e]133;C\a";
    private const string LinePrompt = "\e]133;D\e\\C:\\>\e]133;B;zdmcpterm=line\e\\";

    /// <summary>A session whose program answers each write with <paramref name="answer"/>, on another thread.</summary>
    private sealed class Rig(Func<string, Rig, Task> answer, bool isSSH = false, int bufferSize = 2 * 1024 * 1024)
    {
        public OutputRingBuffer Buffer { get; } = new(bufferSize);
        public ShellActivityTracker Tracker { get; } = new();
        public TerminalSessionStatus Status { get; set; } = new TerminalSessionStatus.Running();
        public List<string> Typed { get; } = [];
        public string? Program { get; init; }

        public void Print(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Tracker.Consume(bytes);
            Buffer.Append(bytes);
        }

        public TerminalActivity Activity => TerminalActivity.Of(Tracker, () => Program);

        public Task<CommandRunResult> RunAsync(string command, double timeout = 10, string? waitFor = null, bool allowBusy = false) =>
            new CommandRunner
            {
                SessionName = "rig",
                Buffer = Buffer,
                Tracker = Tracker,
                IsSSH = isSSH,
                Status = () => Status,
                ProgramName = () => Program,
                Write = data =>
                {
                    var text = Encoding.UTF8.GetString(data);
                    Typed.Add(text);
                    _ = Task.Run(() => answer(text, this));
                },
                ScreenTail = () => "SCREEN",
            }.RunAsync(new CommandRunRequest(command) { TimeoutSeconds = timeout, WaitForPattern = waitFor, AllowBusy = allowBusy });
    }

    private static string Ended(int code) => string.Format(System.Globalization.CultureInfo.InvariantCulture, End, code);

    /// <summary>A shell that marks both ends of a command and is at its prompt.</summary>
    private static Rig Marked(Func<string, Rig, Task> answer, int bufferSize = 2 * 1024 * 1024, string? program = null)
    {
        var rig = new Rig(async (text, rig) =>
        {
            rig.Print(text.Replace("\r", "\r\n", StringComparison.Ordinal) + Start);
            await answer(text, rig);
        }, bufferSize: bufferSize) { Program = program };
        rig.Tracker.Begin(expectsMarks: true);
        rig.Print(Ended(0) + "$ ");
        return rig;
    }

    [Fact]
    public async Task WaitsThroughPausesAndReportsTheExitCode()
    {
        var rig = Marked(async (_, rig) =>
        {
            rig.Print("first\r\n");
            await Task.Delay(800, TestContext.Current.CancellationToken);
            rig.Print("second\r\n" + Ended(7) + "$ ");
        });
        var result = await rig.RunAsync("slow");
        Assert.True(result.Completed);
        Assert.Equal(7, result.CommandExitCode);
        Assert.Null(result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.False(result.Truncated);
        Assert.Null(result.WaitForMatched);
        Assert.Null(result.ScreenTail);
        Assert.Contains("second", result.Output);
        Assert.Equal(["slow\r"], rig.Typed);
    }

    [Fact]
    public async Task ReportsACommandThatOutlivesTheTimeoutAndRefusesTheNextOne()
    {
        var rig = Marked((_, _) => Task.CompletedTask, program: "ping");
        Assert.Equal(new TerminalActivity(false, null), rig.Activity);
        var slow = await rig.RunAsync("ping", timeout: 0.5);
        Assert.False(slow.Completed);
        Assert.True(slow.TimedOut);
        Assert.Null(slow.CommandExitCode);
        Assert.Equal(new TerminalActivity(true, "ping"), rig.Activity);

        var refused = await Assert.ThrowsAsync<TerminalSessionException>(() => rig.RunAsync("echo NO"));
        Assert.Equal(new TerminalSessionError.Busy("rig", "ping"), refused.Error);
        Assert.Equal(["ping\r"], rig.Typed);

        // Typed ahead of the shell: the result is that of the new command, not of the one that was running.
        var ahead = rig.RunAsync("(exit 5)", allowBusy: true);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        rig.Print(Ended(0) + "$ (exit 5)\r\n" + Start + Ended(5) + "$ ");
        Assert.True((await ahead).Completed);
        Assert.Equal(5, (await ahead).CommandExitCode);
    }

    [Fact]
    public async Task ASecondRunWaitsItsTurn()
    {
        var rig = Marked(async (_, rig) =>
        {
            await Task.Delay(600, TestContext.Current.CancellationToken);
            rig.Print(Ended(0) + "$ ");
        });
        var first = rig.RunAsync("one");
        await Assert.ThrowsAsync<TerminalSessionException>(() => rig.RunAsync("two"));
        Assert.True((await first).Completed);
        Assert.Equal(["one\r"], rig.Typed);
    }

    [Fact]
    public async Task AnUnfinishedCommandIsNotCalledCompleted()
    {
        // The shell asks for the rest of the command and sends no mark.
        var rig = new Rig((_, rig) =>
        {
            rig.Print("if (1) {\r\n>> ");
            return Task.CompletedTask;
        });
        rig.Tracker.Begin(expectsMarks: true);
        rig.Print(Ended(0) + "$ ");
        var result = await rig.RunAsync("if (1) {");
        Assert.Null(result.Completed);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task WithoutMarksTheEndIsNotKnown()
    {
        var rig = new Rig(async (_, rig) =>
        {
            rig.Print("./serve 8080\r\nstarting\r\n");
            await Task.Delay(900, TestContext.Current.CancellationToken);
            rig.Print("listening on port 8080\r\n");
        }, isSSH: true);
        rig.Tracker.Begin(expectsMarks: false);
        rig.Print("remote$ ");
        Assert.Equal(TerminalActivity.Unknown, rig.Activity);

        var settled = await rig.RunAsync("./serve 8080");
        Assert.Null(settled.Completed);
        Assert.False(settled.TimedOut);
        Assert.DoesNotContain("listening", settled.Output);

        // wait_for waits through the pause, and the echoed command does not count.
        var matched = await rig.RunAsync("./serve 8080", waitFor: @"^listening on port \d+$|serve");
        Assert.True(matched.WaitForMatched);
        Assert.Null(matched.Completed);
        Assert.Contains("listening on port 8080\n", matched.Output);

        var missed = await rig.RunAsync("./serve 8080", timeout: 1.5, waitFor: "never printed");
        Assert.False(missed.WaitForMatched);
        Assert.True(missed.TimedOut);
        Assert.False(missed.Completed);
    }

    [Fact]
    public async Task AShellThatMarksOnlyItsPromptStartsACommandAtTheNextLine()
    {
        var rig = new Rig(async (_, rig) =>
        {
            rig.Print("\e[3;5Hecho DONE\r\nDONE\r\n\r\n" + LinePrompt + "ping -n 2\r\n");
            await Task.Delay(700, TestContext.Current.CancellationToken);
            rig.Print("reply\r\n\r\n" + LinePrompt);
        }) { Program = "ping" };
        rig.Tracker.Begin(expectsMarks: true);
        rig.Print("banner\r\n\r\n" + LinePrompt);
        Assert.False(rig.Activity.Busy);

        var run = rig.RunAsync("echo DONE\rping -n 2");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(run.IsCompleted);
        var result = await run;
        Assert.True(result.Completed);
        Assert.Null(result.CommandExitCode);
        Assert.EndsWith("reply\n\nC:\\>", result.Output);

        var echoed = await rig.RunAsync("echo DONE\rping -n 2", waitFor: "echo|ping");
        Assert.False(echoed.WaitForMatched);
        Assert.True(echoed.Completed);
        Assert.True((await rig.RunAsync("echo DONE\rping -n 2", waitFor: "^DONE$")).WaitForMatched);
    }

    [Fact]
    public async Task SaysWhenTheStartOfTheOutputWasLost()
    {
        var rig = Marked((_, rig) =>
        {
            for (var i = 0; i < 100; i++) rig.Print(new string('x', 98) + "\r\n");
            rig.Print(Ended(0) + "$ ");
            return Task.CompletedTask;
        }, bufferSize: 4096);
        Assert.True((await rig.RunAsync("long")).Truncated);
    }

    [Fact]
    public async Task APatternThatTakesForeverToFailEndsWithTheTimeout()
    {
        var rig = Marked((_, rig) =>
        {
            rig.Print(new string('a', 60) + "!\r\n");
            return Task.CompletedTask;
        });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await rig.RunAsync("x", timeout: 1, waitFor: "(a+)+$");
        Assert.False(result.WaitForMatched);
        Assert.True(result.TimedOut);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 5);
    }

    [Fact]
    public async Task EndsWhenTheSessionDoes()
    {
        var rig = Marked((_, rig) =>
        {
            rig.Status = new TerminalSessionStatus.Disconnected(3);
            return Task.CompletedTask;
        });
        var result = await rig.RunAsync("exit 3");
        Assert.True(result.Disconnected);
        Assert.Equal(3, result.ExitCode);
        Assert.Null(result.Completed);
        await Assert.ThrowsAsync<TerminalSessionException>(() => rig.RunAsync("again"));
    }

    // ---- The marks ----

    private static ShellActivityTracker.Snapshot Track(params string[] chunks)
    {
        var tracker = new ShellActivityTracker();
        tracker.Begin(expectsMarks: true);
        foreach (var chunk in chunks) tracker.Consume(Encoding.UTF8.GetBytes(chunk));
        return tracker.Current;
    }

    [Fact]
    public void CountsCommandsAndIgnoresTheEndBeforeTheFirstPrompt()
    {
        foreach (var first in new[] { Track("\e]133;D;0\a\e]133;A;redraw=0\a% "), Track("\e]133;D;0\a% ") })
        {
            Assert.Equal(ShellPromptState.AtPrompt, first.State);
            Assert.Equal(0, first.FinishedCount);
        }

        var running = Track("\e]133;A\a", "\e]133;C\aout");
        Assert.Equal((ShellPromptState.Running, 1), (running.State, running.StartedCount));

        var ended = Track("\e]133;A\e\\", "\e]133;C\e\\out", "\e]133;D;130;aid=1\e\\");
        Assert.Equal((ShellPromptState.AtPrompt, 1, 130), (ended.State, ended.FinishedCount, ended.LastExitCode));
        Assert.Null(Track("\e]133;A\a\e]133;D\a").LastExitCode);
    }

    [Fact]
    public void JoinsMarksSplitAcrossReadsAndSkipsOtherSequences()
    {
        Assert.Equal(ShellPromptState.Running, Track("\e]133;A\a", "\e", "]13", "3;C", "\a").State);

        var others = $"\e]0;133;C\a\e]1337;File={new string('x', 5000)}\a\e[133;C]133;C\e]133";
        Assert.Equal(ShellPromptState.AtPrompt, Track("\e]133;A\a" + others).State);
        // A sequence cut off by another one.
        Assert.Equal(ShellPromptState.Running, Track("\e]133;A\a\e]0;title\e]133;C\a").State);
    }

    [Fact]
    public void ALineBreakStartsACommandOnlyAfterAPromptThatSaysSo()
    {
        // Another shell's B mark: line breaks are part of editing the command.
        Assert.Equal(ShellPromptState.AtPrompt, Track("\e]133;A\a$ \e]133;B\a", "if x\r\n> ").State);
        var entered = Track(LinePrompt, "dir\r", "\nfile\r\nfile\r\n");
        Assert.Equal((ShellPromptState.Running, 1), (entered.State, entered.StartedCount));
        Assert.Equal(ShellPromptState.AtPrompt, Track(LinePrompt, "dir\r\n", LinePrompt).State);
    }

    [Fact]
    public void TheEchoOfTheCommandIsNotItsOutput()
    {
        Assert.Equal("hi\n% ", CommandRunner.WithoutEcho("% echo hi\r\nhi\r\n% ", 1));
        Assert.Equal("", CommandRunner.WithoutEcho("% echo h", 1));
        Assert.Equal("% b\nB", CommandRunner.WithoutEcho("% a\nA\n% b\nB", 2));
        Assert.Equal("A\nC:\\>B\nC:\\>", CommandRunner.WithoutEcho("a\r\nA\r\n" + LinePrompt + "b\r\nB\r\n" + LinePrompt, 2));
    }
}
