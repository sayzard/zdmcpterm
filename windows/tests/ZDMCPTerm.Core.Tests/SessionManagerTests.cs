using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The app's session manager (port of the macOS app's <c>SessionManager</c> and <c>GhosttySessionController</c>)
/// with real consoles, run on a stand-in UI thread: tabs it asks for, the screen read from the engine, restarts in
/// a used engine, reconnect progress, approval waiting, typing, closing, and the thread it belongs to. The macOS app
/// has no tests of its own here; these pin what it does. Windows only.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class SessionManagerTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly TestUIThread _ui = new();

    public SessionManagerTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _ui.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    private static TerminalProfile Local(string name = "app-local", string? startupCommand = null, string? workingDirectory = null) =>
        new() { UniqueName = name, Kind = TerminalKind.Local, LocalShell = Cmd, StartupCommand = startupCommand, WorkingDirectory = workingDirectory };

    /// <summary>Runs a test body on the UI thread with a manager that belongs to it.</summary>
    private Task OnUIThread(Func<SessionManager, Task> body, ConPtyFlavor flavor = ConPtyFlavor.Auto) => _ui.RunAsync(async () =>
    {
        using var manager = new SessionManager(SynchronizationContext.Current!) { Flavor = flavor };
        await body(manager);
    });

    private static async Task Until(Func<bool> done, string what, double seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private static Task WaitForPrompt(TerminalSessionController controller) =>
        Until(() => controller.Engine.ReadViewportText().TrimEnd().EndsWith('>'), "the prompt");

    private static List<string> Lines(string text) => [.. text.Split('\n').Select(line => line.TrimEnd())];

    [Fact]
    public async Task OpensANewSessionInATabAndReusesTheActiveOne()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            List<(Guid Session, bool Focus)> tabs = [];
            List<Guid> closed = [];
            var changes = 0;
            manager.OpenTabRequested += (session, _, focus) => tabs.Add((session, focus));
            manager.CloseSessionRequested += closed.Add;
            manager.SessionsChanged += () => changes++;
            var profile = Local();

            var first = manager.OpenSession(profile, focusTab: true, forceNew: false);
            Assert.Equal([(first, true)], tabs);
            Assert.Equal(1, manager.LiveSession(first)!.SessionIndex);
            Assert.Same(manager.Controller(first), manager.Controllers(profile.Id).Single());

            // Opening again shows the active session's tab.
            Assert.Equal(first, manager.OpenSession(profile with { UniqueName = "renamed" }, focusTab: false, forceNew: false));
            Assert.Equal((first, false), tabs[^1]);
            Assert.Equal("renamed", manager.Controller(first)!.ProfileName);

            var second = manager.OpenSession(profile, focusTab: true, forceNew: true);
            Assert.Equal(2, manager.LiveSession(second)!.SessionIndex);
            Assert.Equal(2, manager.ActiveSessionCount(profile.Id));
            Assert.Equal([first, second], manager.AllLiveSessions().Select(session => session.Id));

            manager.CloseSession(first);
            Assert.Equal([first], closed);
            Assert.Null(manager.LiveSession(first));
            // The lowest free index is used again.
            var third = manager.OpenSession(profile, focusTab: false, forceNew: true);
            Assert.Equal(1, manager.LiveSession(third)!.SessionIndex);
            Assert.Equal(4, changes);
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ReadsTheScreenFromTheEngine()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var sessionId = manager.OpenSession(Local(), focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);

            var run = await manager.RunCommandAsync(sessionId, new CommandRunRequest("for /l %i in (1,1,60) do @echo row-%i") { TimeoutSeconds = 15, IncludeScreenTail = true });
            Assert.Contains("row-60", Lines(run.Output));
            // The screen tail asks for 40 lines, more than the rows, so it is the output's last 40 lines.
            Assert.Equal(controller.OutputBuffer.TailLines(40), run.ScreenTail);
            Assert.DoesNotContain("row-1", Lines(run.ScreenTail!));
            Assert.Contains("row-60", Lines(run.ScreenTail!));

            // Up to as many lines as rows: the visible rows.
            var visible = manager.ReadScreen(sessionId, 20, includeANSI: false);
            Assert.Equal(TerminalSessionController.DefaultCols, visible.Cols);
            Assert.Equal(TerminalSessionController.DefaultRows, visible.Rows);
            Assert.InRange(Lines(visible.Text).Count, TerminalSessionController.DefaultRows - 2, TerminalSessionController.DefaultRows);
            Assert.DoesNotContain("row-20", Lines(visible.Text));
            Assert.Contains("row-60", Lines(visible.Text));
            Assert.EndsWith(">", visible.Text);

            // More lines than rows: the output's last lines, which are longer.
            var history = manager.ReadScreen(sessionId, 200, includeANSI: false);
            Assert.Contains("row-1", Lines(history.Text));
            Assert.Contains("row-60", Lines(history.Text));

            var raw = manager.ReadScreen(sessionId, 5, includeANSI: true);
            Assert.Equal(controller.OutputBuffer.TailLines(5, stripANSI: false), raw.Text);
        });
    }

    [Fact]
    public async Task AnExitedProgramLeavesANoticeAndNoModesOn()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var sessionId = manager.OpenSession(Local(), focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);

            // A program switches to the alternate screen and turns mouse reporting on, and the shell then ends.
            manager.SendInput(sessionId, Encoding.UTF8.GetBytes(
                "powershell -NoProfile -Command \"[Console]::Write([char]27+'[?1049h'+[char]27+'[?1000hFULL-SCREEN')\"\r"));
            await Until(() => controller.Engine.IsModeEnabled(1049) && controller.Engine.ReadViewportText().Contains("FULL-SCREEN"), "the alternate screen");
            Assert.True(controller.Engine.IsModeEnabled(1000));
            manager.SendInput(sessionId, Encoding.UTF8.GetBytes("exit 3\r"));
            await Until(() => controller.Status.IsDisconnected, "the exit");

            Assert.Equal(new TerminalSessionStatus.Disconnected(3), controller.Status);
            Assert.Equal(3, controller.LastExitCode);
            Assert.False(controller.Engine.IsModeEnabled(1049));
            Assert.False(controller.Engine.IsModeEnabled(1000));
            const string Notice = "[zdmcpterm: Connection closed (exit code 3) \u2014 Click Reconnect below or press Ctrl+Shift+R to reconnect]";
            Assert.Contains(Notice, Lines(manager.ReadOutput(sessionId, 0, stripANSI: true).Text));
            // On the main screen, wrapped at 100 columns.
            Assert.Contains(Notice, Lines(controller.Engine.ReadAllText(unwrap: true)));
            Assert.Contains("[zdmcpterm: Connection closed (exit code 3)", controller.Engine.ReadViewportText());

            var error = Assert.Throws<TerminalSessionException>(() => manager.SendInput(sessionId, [0x0D]));
            Assert.Equal(new TerminalSessionError.Disconnected("app-local", 3), error.Error);
        });
    }

    [Theory]
    [InlineData(ConPtyFlavor.Bundled)]
    [InlineData(ConPtyFlavor.Inbox)]
    public async Task ARestartedProgramStartsOnAnEmptyScreenWithTheOldOneInTheScrollback(ConPtyFlavor flavor)
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var profile = Local();
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);
            await manager.RunCommandAsync(sessionId, new CommandRunRequest("for /l %i in (1,1,10) do @echo line-%i") { TimeoutSeconds = 15, IncludeScreenTail = true });
            manager.SendInput(sessionId, "exit\r"u8.ToArray());
            await Until(() => controller.Status.IsDisconnected, "the exit");

            manager.Reconnect(sessionId, profile);
            Assert.IsType<TerminalSessionStatus.Running>(controller.Status);
            await WaitForPrompt(controller);
            // The inbox console positions lines with escape codes, so its stripped output runs lines together;
            // the screen is what this is about.
            manager.SendInput(sessionId, "echo after-restart\r"u8.ToArray());
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("after-restart")
                && controller.Engine.ReadViewportText().TrimEnd().EndsWith('>'), "the echo after the restart");

            // The new console drew where it thought it was: at the top of an empty screen.
            var screen = Lines(controller.Engine.ReadViewportText());
            Assert.DoesNotContain("line-10", screen);
            Assert.Single(screen, line => line == "after-restart");
            Assert.EndsWith(">", screen.Last(line => line.Length > 0));

            // Everything before it is intact in the scrollback, in order.
            var all = Lines(controller.Engine.ReadAllText(unwrap: true));
            var order = new[] { "line-1", "line-10", "[zdmcpterm: Reconnecting...]", "after-restart" }.Select(text => all.IndexOf(text)).ToList();
            Assert.DoesNotContain(-1, order);
            Assert.Equal(order.Order(), order);
            for (var i = 1; i <= 10; i++) Assert.Single(all, line => line == $"line-{i}");
        }, flavor);
    }

    [Fact]
    public async Task ReconnectShowsItsProgressAndClearsIt()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            List<(Guid Session, bool Focus)> tabs = [];
            manager.OpenTabRequested += (session, _, focus) => tabs.Add((session, focus));
            var profile = Local();
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);
            manager.SendInput(sessionId, "exit 7\r"u8.ToArray());
            await Until(() => controller.Status.IsDisconnected, "the exit");

            List<string?> messages = [];
            controller.Changed += () =>
            {
                if (controller.IsAutoReconnecting && messages.LastOrDefault() != controller.ReconnectStatusMessage) messages.Add(controller.ReconnectStatusMessage);
            };
            var result = await manager.ReconnectSessionAsync(sessionId, profile, focusTab: true, force: false, waitUntilConnected: true,
                initialDelaySeconds: 1, timeoutSeconds: 10, retryIntervalSeconds: 0.5);

            Assert.True(result.Connected);
            Assert.Equal(1, result.Attempts);
            Assert.Equal(["Reconnecting in 1s...", "Connecting..."], messages);
            Assert.False(controller.IsAutoReconnecting);
            Assert.Null(controller.ReconnectStatusMessage);
            Assert.Equal((sessionId, true), tabs[^1]);
            Assert.Contains("[zdmcpterm: Reconnecting...]", Lines(result.Output));

            // Connected already: it says so, and still shows the tab.
            var again = await manager.ReconnectSessionAsync(sessionId, profile, false, false, true, 0, 10, 0.5);
            Assert.True(again.AlreadyConnected);
            Assert.Equal("Session is already connected.", again.Message);
            Assert.Equal((sessionId, false), tabs[^1]);
        });
    }

    [Fact]
    public async Task ReconnectStopsWhenTheSessionIsClosedMeanwhile()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var profile = Local();
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);
            manager.SendInput(sessionId, "exit\r"u8.ToArray());
            await Until(() => controller.Status.IsDisconnected, "the exit");

            var reconnecting = manager.ReconnectSessionAsync(sessionId, profile, false, false, true, initialDelaySeconds: 2, 10, 0.5);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.True(controller.IsAutoReconnecting);
            manager.CloseSession(sessionId);

            var error = await Assert.ThrowsAsync<TerminalSessionException>(() => reconnecting);
            Assert.Equal(new TerminalSessionError.NotRunning(SwiftText.UuidString(sessionId)), error.Error);
        });
    }

    [Fact]
    public async Task AutoReconnectRetriesUntilCancelled()
    {
        RequireWindows();
        Assert.SkipUnless(File.Exists(Path.Combine(Environment.SystemDirectory, @"OpenSSH\ssh.exe")), "needs the OpenSSH client");
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        await OnUIThread(async manager =>
        {
            // A host that refuses connections, as a rebooting server does.
            var profile = new TerminalProfile
            {
                UniqueName = "rebooting", Kind = TerminalKind.Ssh, Ssh = new SSHConfig { Host = "127.0.0.1", Port = closedPort, Username = "nobody" },
            };
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await Until(() => controller.Status.IsDisconnected, "the refused connection");

            manager.StartAutoReconnect(sessionId, profile, timeoutSeconds: 60, retryIntervalSeconds: 0.5);
            Assert.True(manager.IsAutoReconnectRunning(sessionId));
            await Until(() => controller.ReconnectStatusMessage?.StartsWith("Waiting for host... retrying attempt #", StringComparison.Ordinal) == true,
                "a retry");

            manager.CancelAutoReconnect(sessionId);
            Assert.False(manager.IsAutoReconnectRunning(sessionId));
            Assert.False(controller.IsAutoReconnecting);
            Assert.Null(controller.ReconnectStatusMessage);
            var attempts = controller.OutputBuffer.Read(0).Text.Split("[zdmcpterm: Reconnecting...]").Length - 1;
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            Assert.Equal(attempts, controller.OutputBuffer.Read(0).Text.Split("[zdmcpterm: Reconnecting...]").Length - 1);
            Assert.False(controller.IsAutoReconnecting);
        });
    }

    [Fact]
    public async Task ApprovalWaitingShowsOnRunningSessionsAndTheProfile()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var profile = Local();
            var first = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var second = manager.OpenSession(profile, focusTab: false, forceNew: true);
            await WaitForPrompt(manager.Controller(second)!);
            manager.SendInput(second, "exit 4\r"u8.ToArray());
            await Until(() => manager.SessionStatus(second).IsDisconnected, "the exit");

            manager.SetApprovalWaiting(true, profile.Id);
            Assert.IsType<TerminalSessionStatus.AwaitingApproval>(manager.SessionStatus(first));
            Assert.Equal(new TerminalSessionStatus.Disconnected(4), manager.SessionStatus(second));
            Assert.IsType<TerminalSessionStatus.AwaitingApproval>(manager.ProfileStatus(profile.Id));
            Assert.IsType<TerminalSessionStatus.AwaitingApproval>(manager.RuntimeInfo(profile.Id).Status);

            manager.SetApprovalWaiting(false, profile.Id);
            Assert.IsType<TerminalSessionStatus.Running>(manager.SessionStatus(first));
            Assert.IsType<TerminalSessionStatus.Running>(manager.ProfileStatus(profile.Id));

            manager.CloseSession(first);
            Assert.Equal(new TerminalSessionStatus.Disconnected(4), manager.ProfileStatus(profile.Id));
            var idle = manager.RuntimeInfo(Guid.NewGuid());
            Assert.Equal((TerminalSessionController.DefaultCols, TerminalSessionController.DefaultRows, false), (idle.Cols, idle.Rows, idle.IsOpenInTab));
        });
    }

    [Fact]
    public async Task SendsTheStartupCommandAndReportsOnlyTheUsersTyping()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            List<(Guid Session, string Text)> typed = [];
            manager.UserKeystroke += (session, data) => typed.Add((session, Encoding.UTF8.GetString(data)));
            var sessionId = manager.OpenSession(Local(startupCommand: "  echo STARTUP_RAN\n"), focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("STARTUP_RAN"), "the startup command");

            manager.SendInput(sessionId, "echo FROM_MCP\r"u8.ToArray());
            controller.SendUserInput("echo FROM_USER\r"u8);
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("FROM_USER"), "the typed command");
            Assert.Contains("FROM_MCP", Lines(controller.Engine.ReadViewportText()));
            Assert.Equal([(sessionId, "echo FROM_USER\r")], typed);
        });
    }

    [Fact]
    public async Task ClosingTellsViewsBeforeTheEngineGoes()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var sessionId = manager.OpenSession(Local(), focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);
            // What a view holds: a render state on the engine, and a snapshot drawn from it.
            var renderState = new TerminalRenderState(controller.Engine);
            var snapshot = new TerminalSnapshot();
            Assert.True(renderState.Capture(snapshot));

            List<string> events = [];
            controller.Disposing += () =>
            {
                events.Add($"disposing, screen readable: {controller.Engine.ReadViewportText().Contains('>')}");
                renderState.Dispose();
            };
            manager.CloseSessionRequested += session => events.Add($"close {session == sessionId}");
            manager.CloseSession(sessionId);

            Assert.Equal(["disposing, screen readable: True", "close True"], events);
            Assert.Throws<ObjectDisposedException>(() => controller.Engine.ReadViewportText());
            Assert.Throws<ObjectDisposedException>(() => renderState.Capture(snapshot));
            Assert.Null(manager.LiveSession(sessionId));
            var error = Assert.Throws<TerminalSessionException>(() => manager.SendInput(sessionId, [0x0D]));
            Assert.Equal(new TerminalSessionError.NotRunning(SwiftText.UuidString(sessionId)), error.Error);
        });
    }

    [Fact]
    public async Task AProgramThatCannotStartIsAnError()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var missing = Assert.Throws<TerminalSessionException>(() =>
                manager.OpenSession(Local() with { LocalShell = "/bin/zsh" }, focusTab: false, forceNew: false));
            Assert.Contains("/bin/zsh", Assert.IsType<TerminalSessionError.FailedToStart>(missing.Error).Reason);
            Assert.Empty(manager.AllLiveSessions());

            // A session whose program ended and cannot start again stays, disconnected.
            var profile = Local();
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            await WaitForPrompt(manager.Controller(sessionId)!);
            manager.SendInput(sessionId, "exit\r"u8.ToArray());
            await Until(() => manager.SessionStatus(sessionId).IsDisconnected, "the exit");
            Assert.Throws<TerminalSessionException>(() => manager.Reconnect(sessionId, profile with { WorkingDirectory = @"C:\zdmcpterm-missing-folder" }));
            Assert.Equal(new TerminalSessionStatus.Disconnected(null), manager.SessionStatus(sessionId));
        });
    }

    [Fact]
    public async Task ClearingLetsPowerShellClearAndAResizeDoesNotBringTheScreenBack()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            // PowerShell 7 brings its line editor (PSReadLine), which takes Ctrl+L; Windows PowerShell may run without it.
            var shell = ExecutablePath.Resolve("pwsh.exe");
            Assert.SkipWhen(shell is null, "needs PowerShell 7 (pwsh.exe)");
            var profile = new TerminalProfile { UniqueName = "app-powershell", Kind = TerminalKind.Local, LocalShell = shell };
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await Until(() => controller.Engine.ReadViewportText().TrimEnd().EndsWith('>'), "the prompt", 60);
            controller.SendUserInput("echo BEFORE_CLEAR\r"u8);
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("BEFORE_CLEAR"), "the output");
            await Until(() => controller.Engine.ReadViewportText().TrimEnd().EndsWith('>'), "the next prompt");

            controller.ClearScreen();
            await Until(() => !controller.Engine.ReadViewportText().Contains("BEFORE_CLEAR", StringComparison.Ordinal), "the clear");
            Assert.DoesNotContain("BEFORE_CLEAR", controller.OutputBuffer.Read().Text, StringComparison.Ordinal);

            // The console host cleared with it: a resize brings nothing back, and the next line starts at the top.
            controller.Resize(100, 28);
            await Until(() => controller.Engine.Size == (100, 28), "the resize");
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            controller.SendUserInput("echo AFTER_CLEAR\r"u8);
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("AFTER_CLEAR"), "the command");
            var lines = Lines(controller.Engine.ReadViewportText());
            Assert.DoesNotContain("BEFORE_CLEAR", controller.Engine.ReadViewportText(), StringComparison.Ordinal);
            Assert.EndsWith("> echo AFTER_CLEAR", lines[0]);
            Assert.Equal("AFTER_CLEAR", lines[1]);
        });
    }

    [Fact]
    public async Task TheGridFollowsTheViewAndTheNextProgramGetsIt()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var profile = Local();
            var sessionId = manager.OpenSession(profile, focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);
            controller.Resize(90, 30);
            Assert.Equal((90, 30), (manager.LiveSession(sessionId)!.Cols, manager.LiveSession(sessionId)!.Rows));
            Assert.Equal(((ushort)90, (ushort)30), controller.Engine.Size);

            manager.Reconnect(sessionId, profile);
            await WaitForPrompt(controller);
            manager.SendInput(sessionId, "powershell -NoProfile -Command \"'size ' + [Console]::WindowWidth + 'x' + [Console]::WindowHeight\"\r"u8.ToArray());
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("size 90x30"), "the console size");
        });
    }

    [Fact]
    public async Task FocusAndTheWorkingDirectory()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            var sessionId = manager.OpenSession(Local(workingDirectory: Environment.SystemDirectory), focusTab: false, forceNew: false);
            var controller = manager.Controller(sessionId)!;
            await WaitForPrompt(controller);

            Assert.Null(manager.FocusedSessionId);
            manager.FocusedSessionProvider = () => sessionId;
            Assert.Equal(sessionId, manager.FocusedSessionId);
            List<Guid> focused = [];
            manager.SessionFocused += focused.Add;
            await Until(() => controller.HasUnreadActivity, "unread output");
            controller.NotifyFocused();
            Assert.Equal([sessionId], focused);
            Assert.False(controller.HasUnreadActivity);

            Assert.Equal(Environment.SystemDirectory, manager.WorkingDirectory(sessionId), ignoreCase: true);
            var windows = Path.GetDirectoryName(Environment.SystemDirectory)!;
            await manager.RunCommandAsync(sessionId, new CommandRunRequest($"cd /d {windows}") { TimeoutSeconds = 15, IncludeScreenTail = true });
            Assert.Equal(windows, manager.WorkingDirectory(sessionId), ignoreCase: true);
        });
    }

    /// <summary>
    /// The app's window is made before <c>Application.Run</c> installs the dispatcher's context; the session's later
    /// work (its startup command, a reconnect's waits) still comes back to the UI thread.
    /// </summary>
    [Fact]
    public async Task WorkStartedBeforeTheThreadHasItsContextStillRunsThere()
    {
        RequireWindows();
        await OnUIThread(async manager =>
        {
            // Only calls without awaits while the context is gone: the test's own awaits would leave the thread.
            T WithoutContext<T>(Func<T> call)
            {
                var context = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try
                {
                    return call();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(context);
                }
            }

            var controller = WithoutContext(() => manager.CreateAndStartSession(Local(startupCommand: "echo STARTUP_WITHOUT_CONTEXT")));
            await Until(() => Lines(controller.Engine.ReadViewportText()).Contains("STARTUP_WITHOUT_CONTEXT"), "the startup command");
            var run = WithoutContext(() => manager.RunCommandAsync(controller.SessionId, new CommandRunRequest("echo RUN_WITHOUT_CONTEXT") { TimeoutSeconds = 15, IncludeScreenTail = true }));
            Assert.Contains("RUN_WITHOUT_CONTEXT", Lines((await run).ScreenTail!));
        });
    }

    [Fact]
    public async Task OnlyItsOwnThreadMayUseIt()
    {
        RequireWindows();
        SessionManager? manager = null;
        _ui.Invoke(() => manager = new SessionManager(SynchronizationContext.Current!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => manager!.AllLiveSessions(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Run(() => manager!.OpenSession(Local(), focusTab: false, forceNew: false), TestContext.Current.CancellationToken));
        _ui.Invoke(() =>
        {
            Assert.Empty(manager!.AllLiveSessions());
            manager.Dispose();
        });
    }
}
