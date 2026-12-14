using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// Live sessions without a window, each a program in a pseudoconsole: the MCP router's sessions in tests and other
/// headless hosts. Port of the macOS <c>HeadlessPTYSessionManager</c>. Thread-safe.
/// </summary>
/// <remarks>
/// Unlike macOS, a program that cannot be started (a shell that does not exist here, a missing working folder) leaves
/// a restarted session disconnected; the error says why. A new session that cannot start is not kept, as on macOS.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class HeadlessSessionManager : ITerminalSessionManager, IDisposable
{
    private sealed class Session(Guid sessionId, Guid profileId, string profileName, int sessionIndex)
    {
        public Guid SessionId { get; } = sessionId;
        public Guid ProfileId { get; } = profileId;
        public int SessionIndex { get; } = sessionIndex;
        public string ProfileName { get; } = profileName;
        public string? CustomTitle { get; set; }

        /// <summary>Kept across restarts, so sequence numbers carry on.</summary>
        public OutputRingBuffer Buffer { get; } = new();

        public ShellActivityTracker ShellActivity { get; } = new();

        public bool IsSSH { get; set; }

        public LocalTerminalSession? Terminal { get; set; }
        public ProcessLifecycleToken? Token { get; set; }
        public TerminalSessionStatus Status { get; set; } = new TerminalSessionStatus.Idle();
        public int Cols { get; } = 120;
        public int Rows { get; } = 36;

        public LiveSessionSummary Summary() =>
            new(SessionId, ProfileId, SessionIndex, Status, Cols, Rows, Status.IsActive || Status.IsDisconnected, CustomTitle);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Session> _sessions = [];

    /// <summary>Which pseudoconsole new programs get.</summary>
    public ConPtyFlavor Flavor { get; init; } = ConPtyFlavor.Auto;

    /// <summary>A headless host has no focused pane, so a caller (such as a test) says which session is focused.</summary>
    public Guid? FocusedSessionId { get; set; }

    /// <summary>Sets a session's tab title as the app does when the user renames a tab; blank or default text clears it.</summary>
    public void SetCustomTitle(string? title, Guid sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var session)) return;
            session.CustomTitle = LiveSessionSummary.NormalizedCustomTitle(
                title, LiveSessionSummary.DefaultTitle(session.ProfileName, session.SessionIndex));
        }
    }

    public IReadOnlyList<LiveSessionSummary> LiveSessions(Guid profileId)
    {
        lock (_gate) return [.. SessionsOf(profileId).Select(session => session.Summary())];
    }

    public IReadOnlyList<LiveSessionSummary> AllLiveSessions()
    {
        lock (_gate)
        {
            return
            [
                .. _sessions.Values
                    .OrderBy(session => SwiftText.UuidString(session.ProfileId), StringComparer.Ordinal)
                    .ThenBy(session => session.SessionIndex)
                    .Select(session => session.Summary()),
            ];
        }
    }

    public LiveSessionSummary? LiveSession(Guid sessionId)
    {
        lock (_gate) return _sessions.GetValueOrDefault(sessionId)?.Summary();
    }

    public TerminalRuntimeInfo RuntimeInfo(Guid profileId)
    {
        var matching = LiveSessions(profileId);
        if ((matching.FirstOrDefault(session => session.Status.IsActive) ?? matching.LastOrDefault()) is not { } primary)
        {
            return new TerminalRuntimeInfo(profileId, new TerminalSessionStatus.Idle(), 120, 36, false);
        }
        return new TerminalRuntimeInfo(profileId, primary.Status, primary.Cols, primary.Rows, matching.Any(session => session.IsOpenInTab));
    }

    public Guid OpenSession(TerminalProfile profile, bool focusTab, bool forceNew)
    {
        LocalTerminalSession? previous = null;
        try
        {
            lock (_gate)
            {
                if (!forceNew)
                {
                    var matching = SessionsOf(profile.Id);
                    if ((matching.FirstOrDefault(session => session.Status.IsActive) ?? matching.FirstOrDefault()) is { } existing)
                    {
                        if (!existing.Status.IsActive)
                        {
                            previous = Detach(existing);
                            Start(existing, profile);
                        }
                        return existing.SessionId;
                    }
                }

                var usedIndices = SessionsOf(profile.Id).Select(session => session.SessionIndex).ToHashSet();
                var nextIndex = 1;
                while (usedIndices.Contains(nextIndex)) nextIndex++;

                var created = new Session(Guid.NewGuid(), profile.Id, profile.UniqueName, nextIndex);
                _sessions[created.SessionId] = created;
                try
                {
                    Start(created, profile);
                }
                catch
                {
                    _sessions.Remove(created.SessionId);
                    throw;
                }
                return created.SessionId;
            }
        }
        finally
        {
            previous?.Dispose();
        }
    }

    public async Task<SessionReconnectResult> ReconnectSessionAsync(
        Guid? sessionId,
        TerminalProfile profile,
        bool focusTab,
        bool force,
        bool waitUntilConnected,
        double initialDelaySeconds,
        double timeoutSeconds,
        double retryIntervalSeconds)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Session? target;
        lock (_gate)
        {
            target = sessionId is { } id && _sessions.TryGetValue(id, out var exact)
                ? exact
                : SessionsOf(profile.Id).FirstOrDefault(session => session.Status.IsDisconnected) ?? SessionsOf(profile.Id).FirstOrDefault();
        }

        SessionReconnectResult Result(bool reconnected, bool connected, int attempts, string output, ulong nextSeq) => new()
        {
            SessionId = target!.SessionId,
            ProfileId = profile.Id,
            SessionIndex = target.SessionIndex,
            Reconnected = reconnected,
            Connected = connected,
            Status = StatusOf(target),
            Attempts = attempts,
            ElapsedSeconds = clock.Elapsed.TotalSeconds,
            Output = output,
            ScreenTail = target.Buffer.TailLines(40, stripANSI: true),
            NextSeq = nextSeq,
        };

        if (target is null)
        {
            var newId = OpenSession(profile, focusTab, forceNew: true);
            lock (_gate) target = _sessions[newId];
            if (!waitUntilConnected || StatusOf(target) is TerminalSessionStatus.Running)
            {
                var tail = target.Buffer.TailLines(40, stripANSI: true);
                return Result(reconnected: true, StatusOf(target) is TerminalSessionStatus.Running, 1, tail, target.Buffer.LatestSeq);
            }
            // As on macOS, the loop below starts the program once more.
        }

        if (!force && StatusOf(target) is TerminalSessionStatus.Running)
        {
            return Result(reconnected: false, connected: true, 0, "", target.Buffer.LatestSeq) with
            {
                AlreadyConnected = true,
                ElapsedSeconds = 0,
                Message = L10n.Tr("reconnect.already_connected"),
            };
        }

        var initialDelay = Math.Clamp(initialDelaySeconds, 0, 60);
        if (initialDelay > 0) await Task.Delay(TimeSpan.FromSeconds(initialDelay));

        var timeout = Math.Clamp(timeoutSeconds, 2, 600);
        var interval = Math.Clamp(retryIntervalSeconds, 0.5, 30);
        var deadline = clock.Elapsed + TimeSpan.FromSeconds(timeout);
        var overallStartSeq = target.Buffer.LatestSeq;
        var attempts = 0;

        while (true)
        {
            attempts++;
            var attemptStartSeq = target.Buffer.LatestSeq;
            Restart(target, profile);

            if (!waitUntilConnected)
            {
                var delta = target.Buffer.Read(overallStartSeq, stripANSI: true);
                return Result(reconnected: true, StatusOf(target) is TerminalSessionStatus.Running, attempts, delta.Text, delta.NextSeq) with
                {
                    Message = L10n.Tr("reconnect.started"),
                };
            }

            while (clock.Elapsed < deadline)
            {
                var status = StatusOf(target);
                if (status is TerminalSessionStatus.Running)
                {
                    // A short wait so the first prompt or banner arrives whole.
                    await Task.Delay(TimeSpan.FromMilliseconds(150));
                    var delta = target.Buffer.Read(overallStartSeq, stripANSI: true);
                    return Result(reconnected: true, connected: true, attempts, delta.Text, delta.NextSeq) with
                    {
                        Message = L10n.Tr("reconnect.succeeded"),
                    };
                }

                var attemptOutput = target.Buffer.Read(attemptStartSeq, stripANSI: true).Text;
                if (status is TerminalSessionStatus.Connecting
                    && SSHConnectionStateDetector.DetectInteractivePrompt(attemptOutput) is { } prompt
                    && DateTimeOffset.UtcNow - target.Buffer.LastActivityDate >= TimeSpan.FromSeconds(0.4))
                {
                    var delta = target.Buffer.Read(overallStartSeq, stripANSI: true);
                    return Result(reconnected: false, connected: false, attempts, delta.Text, delta.NextSeq) with
                    {
                        RequiresInteraction = true,
                        InteractionPrompt = prompt,
                        Message = L10n.Tr("reconnect.awaiting_prompt", prompt.RawValue),
                    };
                }

                if (!status.IsActive)
                {
                    if (SSHConnectionStateDetector.DetectFatalError(attemptOutput) is { } fatal)
                    {
                        var delta = target.Buffer.Read(overallStartSeq, stripANSI: true);
                        return Result(reconnected: false, connected: false, attempts, delta.Text, delta.NextSeq) with
                        {
                            FatalError = fatal,
                            Message = L10n.Tr("reconnect.fatal_error", fatal.RawValue),
                        };
                    }
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }

            if (clock.Elapsed >= deadline)
            {
                var delta = target.Buffer.Read(overallStartSeq, stripANSI: true);
                return Result(reconnected: false, StatusOf(target) is TerminalSessionStatus.Running, attempts, delta.Text, delta.NextSeq) with
                {
                    TimedOut = true,
                    Message = L10n.Tr("reconnect.timed_out", (int)timeout),
                };
            }

            var remaining = (deadline - clock.Elapsed).TotalSeconds;
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(interval, Math.Max(0.1, remaining))));
        }
    }

    public void CloseSession(Guid sessionId)
    {
        LocalTerminalSession? terminal;
        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out var session)) return;
            terminal = Detach(session);
            session.Status = new TerminalSessionStatus.Idle();
        }
        terminal?.Dispose();
    }

    /// <summary>The current directory of the session's program (see <see cref="ProcessWorkingDirectory"/>).</summary>
    public string? WorkingDirectory(Guid sessionId)
    {
        int processId;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.Terminal?.Process is not { HasExited: false } process) return null;
            processId = process.ProcessId;
        }
        return ProcessWorkingDirectory.PathOf(processId);
    }

    public void CloseSessions(Guid profileId)
    {
        List<Guid> ids;
        lock (_gate) ids = [.. _sessions.Values.Where(session => session.ProfileId == profileId).Select(session => session.SessionId)];
        foreach (var id in ids) CloseSession(id);
    }

    public void SendInput(Guid sessionId, byte[] data) => RunningTerminal(sessionId).Send(data);

    public Task<CommandRunResult> RunCommandAsync(Guid sessionId, CommandRunRequest request)
    {
        var terminal = RunningTerminal(sessionId, out var session);
        return new CommandRunner
        {
            SessionName = session.ProfileName,
            Buffer = session.Buffer,
            Tracker = session.ShellActivity,
            IsSSH = session.IsSSH,
            Status = () => StatusOf(session),
            ProgramName = () => ProgramName(session),
            Write = data => terminal.Send(data),
            ScreenTail = () => session.Buffer.TailLines(40, stripANSI: true),
        }.RunAsync(request);
    }

    public TerminalActivity Activity(Guid sessionId)
    {
        Session? session;
        lock (_gate)
        {
            session = _sessions.GetValueOrDefault(sessionId);
            if (session is null || !session.Status.IsActive) return TerminalActivity.Unknown;
        }
        return TerminalActivity.Of(session.ShellActivity, () => ProgramName(session));
    }

    public TerminalScreenSnapshot ReadScreen(Guid sessionId, int maxLines, bool includeANSI)
    {
        var session = Existing(sessionId);
        lock (_gate)
        {
            return new TerminalScreenSnapshot(
                session.Buffer.TailLines(maxLines, stripANSI: !includeANSI), session.Cols, session.Rows, session.Status, session.Buffer.LatestSeq);
        }
    }

    public OutputReadResult ReadOutput(Guid sessionId, ulong sinceSeq, bool stripANSI) => Existing(sessionId).Buffer.Read(sinceSeq, stripANSI);

    /// <summary>Ends every session's program.</summary>
    public void Dispose()
    {
        List<Guid> ids;
        lock (_gate) ids = [.. _sessions.Keys];
        foreach (var id in ids) CloseSession(id);
    }

    // Called with _gate held.
    private List<Session> SessionsOf(Guid profileId) =>
        [.. _sessions.Values.Where(session => session.ProfileId == profileId).OrderBy(session => session.SessionIndex)];

    private TerminalSessionStatus StatusOf(Session session)
    {
        lock (_gate) return session.Status;
    }

    private string? ProgramName(Session session)
    {
        int processId;
        lock (_gate)
        {
            if (session.IsSSH || session.Terminal?.Process is not { HasExited: false } process) return null;
            processId = process.ProcessId;
        }
        return ConsoleProgram.NameIn(processId);
    }

    private Session Existing(Guid sessionId)
    {
        lock (_gate)
        {
            return _sessions.GetValueOrDefault(sessionId)
                ?? throw new TerminalSessionException(new TerminalSessionError.NotRunning(SwiftText.UuidString(sessionId)));
        }
    }

    private LocalTerminalSession RunningTerminal(Guid sessionId) => RunningTerminal(sessionId, out _);

    private LocalTerminalSession RunningTerminal(Guid sessionId, out Session session)
    {
        var name = SwiftText.UuidString(sessionId);
        lock (_gate)
        {
            session = _sessions.GetValueOrDefault(sessionId) ?? throw new TerminalSessionException(new TerminalSessionError.NotRunning(name));
            if (session.Status is TerminalSessionStatus.Disconnected disconnected)
            {
                throw new TerminalSessionException(new TerminalSessionError.Disconnected(name, disconnected.Code));
            }
            if (session.Terminal is not { } terminal || !session.Status.IsActive)
            {
                throw new TerminalSessionException(new TerminalSessionError.NotRunning(name));
            }
            return terminal;
        }
    }

    /// <summary>Starts the session's program again; the old one is ended after the lock is released.</summary>
    private void Restart(Session session, TerminalProfile profile)
    {
        LocalTerminalSession? previous = null;
        try
        {
            lock (_gate)
            {
                previous = Detach(session);
                Start(session, profile);
            }
        }
        finally
        {
            previous?.Dispose();
        }
    }

    /// <summary>
    /// Takes the program away from the session and silences its callbacks. Called with _gate held; the caller
    /// disposes the result after releasing it, since disposing waits for the reader thread, which may be waiting
    /// for _gate.
    /// </summary>
    private static LocalTerminalSession? Detach(Session session)
    {
        session.Token?.Cancel();
        var terminal = session.Terminal;
        session.Terminal = null;
        return terminal;
    }

    /// <summary>Starts the profile's program in the session. Called with _gate held, after <see cref="Detach"/>.</summary>
    /// <exception cref="TerminalSessionException">The program could not be started; the session is left disconnected.</exception>
    private void Start(Session session, TerminalProfile profile)
    {
        var token = new ProcessLifecycleToken();
        session.Token = token;
        var isSSH = profile.Kind == TerminalKind.Ssh;
        session.Status = isSSH ? new TerminalSessionStatus.Connecting() : new TerminalSessionStatus.Running();
        session.IsSSH = isSSH;

        LocalTerminalSession terminal;
        try
        {
            var spec = SSHCommandBuilder.BuildLaunchSpec(profile);
            var integratedSpec = isSSH ? null : ShellIntegration.Applied(spec);
            session.ShellActivity.Begin(expectsMarks: integratedSpec is not null);
            var info = ConPtyStartInfo.ForLaunch(integratedSpec ?? spec) with { Cols = (ushort)session.Cols, Rows = (ushort)session.Rows, Flavor = Flavor };
            terminal = new LocalTerminalSession(info, outputBuffer: session.Buffer, onOutput: data =>
            {
                if (token.IsCancelled) return;
                session.ShellActivity.Consume(data);
                if (!isSSH || !SSHConnectionStateDetector.HasEstablishedSession(data)) return;
                lock (_gate)
                {
                    if (!token.IsCancelled && session.Status is TerminalSessionStatus.Connecting) session.Status = new TerminalSessionStatus.Running();
                }
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException
                                       or ArgumentException or InvalidOperationException)
        {
            session.Status = new TerminalSessionStatus.Disconnected(null);
            throw new TerminalSessionException(new TerminalSessionError.FailedToStart(e.Message));
        }

        session.Terminal = terminal;
        terminal.Process.Completion.ContinueWith(completion =>
        {
            if (token.IsCancelled) return;
            int? code = completion.IsCompletedSuccessfully ? completion.Result : null;
            lock (_gate)
            {
                if (!token.IsCancelled && _sessions.ContainsKey(session.SessionId)) session.Status = new TerminalSessionStatus.Disconnected(code);
            }
        }, TaskScheduler.Default);

        if (profile.StartupCommand is { Length: > 0 } startup) terminal.Send(ConsoleLineEnds.EnterForLineFeeds(startup) + "\r");
    }
}
