using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The session manager MCP drives without a window, with real shells in a pseudoconsole: commands and their output,
/// what ends a line, exit codes, and programs that cannot start (a macOS shell path, a missing folder). Skipped on
/// other platforms. In the language collection because one test checks English text.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class HeadlessSessionManagerTests
{
    private static ITestOutputHelper? Log => TestContext.Current.TestOutputHelper;

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static string PowerShell => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    private const string MissingFolder = @"C:\zdmcpterm-missing-folder\nowhere";

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    private static TerminalProfile Local(string shell, string? workingDirectory = null) =>
        new() { UniqueName = "headless", Kind = TerminalKind.Local, LocalShell = shell, WorkingDirectory = workingDirectory };

    /// <summary>The session's text once <paramref name="done"/> holds for it, or after <paramref name="seconds"/>.</summary>
    private static async Task<string> WaitForScreenAsync(HeadlessSessionManager manager, Guid sessionId, Func<string, bool> done, double seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var text = manager.ReadScreen(sessionId, 200, includeANSI: false).Text;
            if (done(text) || clock.Elapsed > TimeSpan.FromSeconds(seconds)) return text;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private static Task<string> WaitForPromptAsync(HeadlessSessionManager manager, Guid sessionId) =>
        WaitForScreenAsync(manager, sessionId, text => text.TrimEnd().EndsWith('>'));

    private static bool HasLine(string text, string line) =>
        text.Split('\n').Any(candidate => candidate.Trim() == line);

    private static async Task<TerminalSessionStatus> WaitForStatusAsync(HeadlessSessionManager manager, Guid sessionId, Func<TerminalSessionStatus, bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var status = manager.LiveSession(sessionId)!.Status;
            if (done(status) || clock.Elapsed > TimeSpan.FromSeconds(20)) return status;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("cmd", ConPtyFlavor.Bundled)]
    [InlineData("cmd", ConPtyFlavor.Inbox)]
    [InlineData("powershell", ConPtyFlavor.Bundled)]
    [InlineData("powershell", ConPtyFlavor.Inbox)]
    public async Task RunsACommandAndReturnsItsOutput(string shell, ConPtyFlavor flavor)
    {
        RequireWindows();
        using var manager = new HeadlessSessionManager { Flavor = flavor };
        var profile = Local(shell == "cmd" ? Cmd : PowerShell);
        var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
        Assert.IsType<TerminalSessionStatus.Running>(manager.LiveSession(sessionId)!.Status);
        Log?.WriteLine($"prompt: {await WaitForPromptAsync(manager, sessionId)}");

        var result = await manager.RunCommandAsync(sessionId, new CommandRunRequest("echo HEADLESS_MARK_42") { TimeoutSeconds = 15, IncludeScreenTail = true });
        Log?.WriteLine($"output: {result.Output}");
        Assert.False(result.TimedOut);
        Assert.IsType<TerminalSessionStatus.Running>(result.Status);
        Assert.Contains("HEADLESS_MARK_42", result.ScreenTail);
        if (flavor == ConPtyFlavor.Bundled)
        {
            // The typed command shows the mark too; the output is a line of its own.
            Assert.True(HasLine(result.Output, "HEADLESS_MARK_42"), result.Output);
        }
        else
        {
            // The inbox ConPTY may move the cursor to the next line instead of writing a line break, so with escapes
            // removed the output can run into the next prompt. The bundled one is used unless it cannot start.
            Assert.True(result.Output.Split("HEADLESS_MARK_42").Length >= 3, result.Output);
        }
    }

    [Fact]
    public async Task TheConsoleEndsALineOnlyAtACarriageReturn()
    {
        RequireWindows();
        using var manager = new HeadlessSessionManager { Flavor = ConPtyFlavor.Bundled };
        var sessionId = manager.OpenSession(Local(Cmd), focusTab: false, forceNew: false);
        await WaitForPromptAsync(manager, sessionId);

        manager.SendInput(sessionId, Encoding.UTF8.GetBytes("echo CR_MARK\r"));
        var afterCR = await WaitForScreenAsync(manager, sessionId, text => HasLine(text, "CR_MARK"));
        Assert.True(HasLine(afterCR, "CR_MARK"), afterCR);

        // A line feed leaves the line typed but not run (on macOS the terminal driver would run it)...
        manager.SendInput(sessionId, Encoding.UTF8.GetBytes("echo LF_MARK\n"));
        var afterLF = await WaitForScreenAsync(manager, sessionId, text => HasLine(text, "LF_MARK"), seconds: 2);
        Log?.WriteLine($"after LF: {afterLF}");
        Assert.False(HasLine(afterLF, "LF_MARK"), afterLF);

        // ...until Enter.
        manager.SendInput(sessionId, [0x0D]);
        var afterEnter = await WaitForScreenAsync(manager, sessionId, text => HasLine(text, "LF_MARK"));
        Assert.True(HasLine(afterEnter, "LF_MARK"), afterEnter);
    }

    /// <summary>
    /// Which keys clear a half-typed line, so the router knows when to forget it: ctrl+U and ctrl+D (line kill and
    /// end of file in a Unix terminal) stay on the line in cmd and Windows PowerShell; Esc and ctrl+C clear it.
    /// </summary>
    [Theory]
    [InlineData("cmd", "ctrl+u", true)]
    [InlineData("cmd", "ctrl+d", true)]
    [InlineData("cmd", "esc", false)]
    [InlineData("cmd", "ctrl+c", false)]
    [InlineData("powershell", "ctrl+u", true)]
    [InlineData("powershell", "ctrl+d", true)]
    [InlineData("powershell", "esc", false)]
    [InlineData("powershell", "ctrl+c", false)]
    public async Task KeysThatKeepOrClearTheLineBeingTyped(string shell, string key, bool lineKept)
    {
        RequireWindows();
        using var manager = new HeadlessSessionManager();
        var sessionId = manager.OpenSession(Local(shell == "cmd" ? Cmd : PowerShell), focusTab: false, forceNew: false);
        await WaitForPromptAsync(manager, sessionId);

        manager.SendInput(sessionId, "echo PART1"u8.ToArray());
        await Task.Delay(500, TestContext.Current.CancellationToken);
        manager.SendInput(sessionId, TerminalControlKey.Encode(key)!);
        await Task.Delay(800, TestContext.Current.CancellationToken);
        manager.SendInput(sessionId, "_TAIL\r"u8.ToArray());

        // The echo prints a line starting with PART1 only if the line was kept; otherwise "_TAIL" runs on its own.
        static bool Joined(string text) => text.Split('\n').Any(line => line.StartsWith("PART1", StringComparison.Ordinal) && line.Contains("_TAIL"));
        var screen = await WaitForScreenAsync(manager, sessionId, text => Joined(text) || text.Contains("'_TAIL'") || text.Contains("_TAIL :"), seconds: 10);
        Log?.WriteLine(screen);
        Assert.Equal(lineKept, Joined(screen));
    }

    [Fact]
    public async Task SendInputSendsALineFeedAsEnter()
    {
        RequireWindows();
        using var harness = new RouterHarness(new HeadlessSessionManager { Flavor = ConPtyFlavor.Bundled });
        harness.Approvals.ApprovalRequested += request => harness.Approvals.ApproveOnce(request.Id);
        var open = await harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "lf-box",
            ["group"] = "Local",
            ["kind"] = "local",
            ["shell"] = "cmd.exe",
        });
        Assert.False(open.IsError, open.Text);
        var sessionId = (string)open.Json!["session_id"]!;
        var manager = (HeadlessSessionManager)harness.Sessions;
        await WaitForPromptAsync(manager, Guid.Parse(sessionId));

        var sent = await harness.CallAsync("send_input", new JSONObject { ["session_id"] = sessionId, ["text"] = "echo LF_MARK\necho CRLF_MARK\r\n" });
        Assert.False(sent.IsError, sent.Text);
        var screen = await WaitForScreenAsync(manager, Guid.Parse(sessionId), text => HasLine(text, "CRLF_MARK"));
        Log?.WriteLine(screen);
        Assert.True(HasLine(screen, "LF_MARK"), screen);
        Assert.True(HasLine(screen, "CRLF_MARK"), screen);
    }

    [Fact]
    public async Task CommandLinesRunAsTheyWereChecked()
    {
        RequireWindows();
        using var harness = new RouterHarness(new HeadlessSessionManager { Flavor = ConPtyFlavor.Bundled });
        harness.Approvals.ApprovalRequested += request => harness.Approvals.ApproveOnce(request.Id);
        var manager = (HeadlessSessionManager)harness.Sessions;

        // A startup command of two lines runs both.
        var create = await harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "lines-box",
            ["group"] = "Local",
            ["kind"] = "local",
            ["shell"] = "cmd.exe",
            ["startup_command"] = "echo S1\necho S2",
        });
        Assert.False(create.IsError, create.Text);
        var sessionId = (string)create.Json!["session_id"]!;
        var screen = await WaitForScreenAsync(manager, Guid.Parse(sessionId), text => HasLine(text, "S2"));
        Assert.True(HasLine(screen, "S1") && HasLine(screen, "S2"), screen);

        // The console would run "ec\nho SPLIT_OK" as "echo SPLIT_OK"; sent as two lines it runs what was checked.
        var split = await harness.CallAsync("run_command", new JSONObject { ["session_id"] = sessionId, ["command"] = "ec\nho SPLIT_OK" });
        Log?.WriteLine(split.Text);
        Assert.False(split.IsError, split.Text);
        // cmd names the unknown command "ho" in any language.
        var afterSplit = await WaitForScreenAsync(manager, Guid.Parse(sessionId), text => text.Contains("'ho'", StringComparison.Ordinal));
        Assert.Contains("'ho'", afterSplit);
        Assert.False(HasLine(afterSplit, "SPLIT_OK"), afterSplit);

        var twoLines = await harness.CallAsync("run_command", new JSONObject { ["session_id"] = sessionId, ["command"] = "echo A1\necho B2" });
        var output = (string)twoLines.Json!["output"]!;
        Assert.True(HasLine(output, "A1") && HasLine(output, "B2"), output);
    }

    [Fact]
    public async Task AnExitedShellIsDisconnectedWithItsExitCodeUntilOpenedAgain()
    {
        RequireWindows();
        using var manager = new HeadlessSessionManager();
        var profile = Local(Cmd);
        var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
        await WaitForPromptAsync(manager, sessionId);
        manager.SendInput(sessionId, Encoding.UTF8.GetBytes("echo BEFORE_EXIT\rexit 3\r"));

        var status = await WaitForStatusAsync(manager, sessionId, status => status.IsDisconnected);
        Assert.Equal(new TerminalSessionStatus.Disconnected(3), status);
        var sendError = Assert.Throws<TerminalSessionException>(() => manager.SendInput(sessionId, [0x0D]));
        Assert.Equal(new TerminalSessionError.Disconnected(Text.SwiftText.UuidString(sessionId), 3), sendError.Error);
        await Assert.ThrowsAsync<TerminalSessionException>(() => manager.RunCommandAsync(sessionId, new CommandRunRequest("dir")));
        // What it printed can still be read.
        Assert.Contains("BEFORE_EXIT", manager.ReadOutput(sessionId, 0, stripANSI: true).Text);

        // Opening it again starts the shell in the same session, keeping the output.
        Assert.Equal(sessionId, manager.OpenSession(profile, focusTab: false, forceNew: false));
        Assert.IsType<TerminalSessionStatus.Running>(manager.LiveSession(sessionId)!.Status);
        var reopened = await WaitForScreenAsync(manager, sessionId, text => text.TrimEnd().EndsWith('>') && text.Contains("BEFORE_EXIT", StringComparison.Ordinal));
        Assert.Contains("BEFORE_EXIT", reopened);
        var result = await manager.RunCommandAsync(sessionId, new CommandRunRequest("echo AFTER_REOPEN") { TimeoutSeconds = 15 });
        Assert.True(HasLine(result.Output, "AFTER_REOPEN"), result.Output);
    }

    [Fact]
    public async Task ReconnectStartsAnExitedShellAgain()
    {
        RequireWindows();
        using var manager = new HeadlessSessionManager();
        var profile = Local(Cmd);
        var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
        await WaitForPromptAsync(manager, sessionId);
        manager.SendInput(sessionId, Encoding.UTF8.GetBytes("exit\r"));
        Assert.Equal(new TerminalSessionStatus.Disconnected(0), await WaitForStatusAsync(manager, sessionId, status => status.IsDisconnected));

        var result = await manager.ReconnectSessionAsync(sessionId, profile, focusTab: false, force: false, waitUntilConnected: true,
            initialDelaySeconds: 0, timeoutSeconds: 10, retryIntervalSeconds: 0.5);
        Assert.Equal(sessionId, result.SessionId);
        Assert.True(result.Reconnected);
        Assert.True(result.Connected);
        Assert.Equal(1, result.Attempts);
        Assert.IsType<TerminalSessionStatus.Running>(result.Status);

        var again = await manager.ReconnectSessionAsync(sessionId, profile, false, false, true, 0, 10, 0.5);
        Assert.True(again.AlreadyConnected);
        Assert.False(again.Reconnected);
    }

    [Fact]
    public async Task AProgramThatCannotStartIsAnErrorNotACrash()
    {
        RequireWindows();
        using var manager = new HeadlessSessionManager();

        // A terminal imported from macOS.
        var macShell = Local("/bin/zsh");
        var missingShell = Assert.Throws<TerminalSessionException>(() => manager.OpenSession(macShell, focusTab: false, forceNew: false));
        Assert.Contains("/bin/zsh", Assert.IsType<TerminalSessionError.FailedToStart>(missingShell.Error).Reason);
        Assert.Empty(manager.LiveSessions(macShell.Id));

        var missingFolder = Local(Cmd, MissingFolder);
        var folderError = Assert.Throws<TerminalSessionException>(() => manager.OpenSession(missingFolder, focusTab: false, forceNew: true));
        Log?.WriteLine(folderError.Message);
        Assert.IsType<TerminalSessionError.FailedToStart>(folderError.Error);
        Assert.Empty(manager.AllLiveSessions());

        // A session whose program ended and cannot start again stays, disconnected.
        var profile = Local(Cmd);
        var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
        await WaitForPromptAsync(manager, sessionId);
        manager.SendInput(sessionId, Encoding.UTF8.GetBytes("exit\r"));
        await WaitForStatusAsync(manager, sessionId, status => status.IsDisconnected);
        Assert.Throws<TerminalSessionException>(() => manager.OpenSession(profile with { WorkingDirectory = MissingFolder }, false, false));
        Assert.Equal(new TerminalSessionStatus.Disconnected(null), manager.LiveSession(sessionId)!.Status);
    }

    [Fact]
    public async Task OpenTerminalReportsAProgramThatCannotStart()
    {
        RequireWindows();
        var previous = L10n.Language;
        L10n.SetLanguage(AppLanguage.English);
        try
        {
            using var harness = new RouterHarness(new HeadlessSessionManager());
            harness.Approvals.ApprovalRequested += request => harness.Approvals.ApproveOnce(request.Id);
            harness.Store.CreateProfile("from-mac", harness.Store.GroupNamed("Local")!.Id, TerminalKind.Local, localShell: "/bin/zsh");

            var open = await harness.CallAsync("open_terminal", new JSONObject { ["unique_name"] = "from-mac" });
            Assert.True(open.IsError);
            Assert.Equal("Failed to start terminal session: The shell '/bin/zsh' is not an existing program.", open.Text);

            var create = await harness.CallAsync("create_terminal", new JSONObject
            {
                ["unique_name"] = "bad-folder",
                ["group"] = "Local",
                ["kind"] = "local",
                ["working_dir"] = MissingFolder,
            });
            Assert.True(create.IsError);
            Assert.StartsWith("Failed to start terminal session: ", create.Text);
            // Unlike macOS, a terminal that did not open is not kept, so it can be created again with other settings.
            Assert.Null(harness.Store.ProfileNamed("bad-folder"));
            var retry = await harness.CallAsync("create_terminal", new JSONObject
            {
                ["unique_name"] = "bad-folder",
                ["group"] = "Local",
                ["kind"] = "local",
                ["working_dir"] = Path.GetTempPath(),
            });
            Assert.False(retry.IsError, retry.Text);
        }
        finally
        {
            L10n.SetLanguage(previous);
        }
    }
}
