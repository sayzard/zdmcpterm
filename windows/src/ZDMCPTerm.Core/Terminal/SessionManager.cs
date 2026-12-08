using System.Diagnostics;
using System.Runtime.Versioning;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Text;
using ZDMCPTerm.Core.Threading;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// The app's live sessions, the tabs and panes the user sees and MCP drives. Port of the macOS app's
/// <c>SessionManager</c> (its theme handling is the view's on Windows). A saved profile can have several sessions,
/// numbered from 1.
/// </summary>
/// <remarks>
/// Belongs to the UI thread, as the macOS manager belongs to the main actor: build it there with that thread's
/// <see cref="SynchronizationContext"/>, run the MCP router there (<c>MCPHTTPServer</c> with the UI thread's
/// scheduler), and call every member there; other threads get <see cref="InvalidOperationException"/>. The
/// callbacks run on the UI thread. Differences from <see cref="HeadlessSessionManager"/>, as on macOS: opening or
/// reconnecting asks for a tab, the screen is read from the engine, sessions can wait for an approval and show
/// reconnect progress, and notices are written into the output.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class SessionManager : ITerminalSessionManager, IDisposable
{
    private readonly ThreadAffinity _thread;

    /// <summary>The thread the manager belongs to, which objects that work with it (the coordinator) share.</summary>
    internal ThreadAffinity Thread => _thread;
    private readonly Dictionary<Guid, TerminalSessionController> _controllers = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _autoReconnects = [];

    /// <param name="context">The UI thread's context; the manager belongs to the calling thread.</param>
    public SessionManager(SynchronizationContext context)
    {
        _thread = new ThreadAffinity(context);
    }

    /// <summary>Which pseudoconsole new programs get.</summary>
    public ConPtyFlavor Flavor { get; init; } = ConPtyFlavor.Auto;

    /// <summary>A session should be shown: its id, its profile, and whether to focus its tab.</summary>
    public event Action<Guid, TerminalProfile, bool>? OpenTabRequested;

    /// <summary>A session was closed; its panes go away.</summary>
    public event Action<Guid>? CloseSessionRequested;

    /// <summary>A session's view got keyboard focus.</summary>
    public event Action<Guid>? SessionFocused;

    /// <summary>The user typed into a session (for a live broadcast); MCP input is not reported.</summary>
    public event Action<Guid, byte[]>? UserKeystroke;

    /// <summary>A session was added or removed.</summary>
    public event Action? SessionsChanged;

    /// <summary>Answers which session has keyboard focus; the window owns tab and pane selection.</summary>
    public Func<Guid?>? FocusedSessionProvider { get; set; }

    public Guid? FocusedSessionId
    {
        get
        {
            _thread.Verify();
            return FocusedSessionProvider?.Invoke();
        }
    }

    public string? WorkingDirectory(Guid sessionId)
    {
        _thread.Verify();
        return _controllers.GetValueOrDefault(sessionId)?.ProcessId is { } processId ? ProcessWorkingDirectory.PathOf(processId) : null;
    }

    // ---- Sessions ----

    public TerminalSessionController? Controller(Guid sessionId)
    {
        _thread.Verify();
        return _controllers.GetValueOrDefault(sessionId);
    }

    /// <summary>The profile's sessions, by session index.</summary>
    public IReadOnlyList<TerminalSessionController> Controllers(Guid profileId)
    {
        _thread.Verify();
        return [.. _controllers.Values.Where(controller => controller.ProfileId == profileId).OrderBy(controller => controller.SessionIndex)];
    }

    /// <summary>Every open session, for a window that follows their titles and status.</summary>
    public IReadOnlyList<TerminalSessionController> AllControllers()
    {
        _thread.Verify();
        return [.. _controllers.Values];
    }

    public int ActiveSessionCount(Guid profileId)
    {
        _thread.Verify();
        return _controllers.Values.Count(controller => controller.ProfileId == profileId && controller.Status.IsActive);
    }

    public Guid? ProfileIdOf(Guid sessionId)
    {
        _thread.Verify();
        return _controllers.GetValueOrDefault(sessionId)?.ProfileId;
    }

    public TerminalSessionStatus SessionStatus(Guid sessionId)
    {
        _thread.Verify();
        return _controllers.GetValueOrDefault(sessionId)?.Status ?? new TerminalSessionStatus.Idle();
    }

    /// <summary>
    /// The status of a profile's sessions together, for its light in the sidebar: waiting for approval, else
    /// connecting, else running, else the first disconnected one, else idle.
    /// </summary>
    public TerminalSessionStatus ProfileStatus(Guid profileId)
    {
        var matching = Controllers(profileId);
        if (matching.Any(controller => controller.Status is TerminalSessionStatus.AwaitingApproval)) return new TerminalSessionStatus.AwaitingApproval();
        if (matching.Any(controller => controller.Status is TerminalSessionStatus.Connecting)) return new TerminalSessionStatus.Connecting();
        if (matching.Any(controller => controller.Status is TerminalSessionStatus.Running)) return new TerminalSessionStatus.Running();
        return matching.FirstOrDefault(controller => controller.Status.IsDisconnected)?.Status ?? new TerminalSessionStatus.Idle();
    }

    public void UpdateProfileName(string name, Guid profileId)
    {
        foreach (var controller in Controllers(profileId)) controller.UpdateProfileName(name);
    }

    public void SetCustomTitle(string? title, Guid sessionId)
    {
        _thread.Verify();
        _controllers.GetValueOrDefault(sessionId)?.SetCustomTitle(title);
    }

    public void SetApprovalWaiting(bool waiting, Guid? profileId)
    {
        _thread.Verify();
        if (profileId is not { } id) return;
        foreach (var controller in Controllers(id)) controller.SetApprovalWaiting(waiting);
    }

    /// <summary>The colours every session's terminal has, and new ones start with (macOS <c>applyAppearance</c>);
    /// null keeps the engine's built-in colours.</summary>
    public TerminalTheme? Theme { get; private set; }

    /// <summary>Gives every session's terminal the theme's colours, and new sessions too.</summary>
    public void ApplyTheme(TerminalTheme theme)
    {
        _thread.Verify();
        Theme = theme;
        foreach (var controller in _controllers.Values) controller.Engine.SetTheme(theme);
    }

    /// <summary>Starts a new session of <paramref name="profile"/> with the lowest free session index.</summary>
    /// <exception cref="TerminalSessionException">The program could not be started; no session is kept.</exception>
    public TerminalSessionController CreateAndStartSession(TerminalProfile profile)
    {
        _thread.Verify();
        var usedIndices = Controllers(profile.Id).Select(controller => controller.SessionIndex).ToHashSet();
        var nextIndex = 1;
        while (usedIndices.Contains(nextIndex)) nextIndex++;

        var controller = new TerminalSessionController(_thread, Guid.NewGuid(), nextIndex, profile, Flavor,
            (sessionId, data) => UserKeystroke?.Invoke(sessionId, data),
            sessionId => SessionFocused?.Invoke(sessionId));
        if (Theme is { } theme) controller.Engine.SetTheme(theme);
        _controllers[controller.SessionId] = controller;
        try
        {
            controller.Start(profile);
        }
        catch
        {
            _controllers.Remove(controller.SessionId);
            controller.Dispose();
            throw;
        }
        SessionsChanged?.Invoke();
        return controller;
    }

    /// <summary>Starts the session's program again (the user's Reconnect).</summary>
    /// <exception cref="TerminalSessionException">No such session, or the program could not be started.</exception>
    public void Reconnect(Guid sessionId, TerminalProfile profile)
    {
        CancelAutoReconnect(sessionId);
        var controller = Controller(sessionId)
            ?? throw new TerminalSessionException(new TerminalSessionError.NotRunning(SwiftText.UuidString(sessionId)));
        controller.Restart(profile);
    }

    /// <summary>Restarts the profile's first disconnected session (else its first), or starts one.</summary>
    public Guid Reconnect(TerminalProfile profile)
    {
        var matching = Controllers(profile.Id);
        if ((matching.FirstOrDefault(controller => controller.Status.IsDisconnected) ?? matching.FirstOrDefault()) is { } existing)
        {
            CancelAutoReconnect(existing.SessionId);
            existing.Restart(profile);
            return existing.SessionId;
        }
        return CreateAndStartSession(profile).SessionId;
    }

    /// <summary>
    /// Reconnects in the background until the host comes back (after a reboot), showing progress on the session.
    /// </summary>
    public void StartAutoReconnect(Guid sessionId, TerminalProfile profile, double timeoutSeconds = 300, double retryIntervalSeconds = 3)
    {
        CancelAutoReconnect(sessionId);
        if (!_controllers.ContainsKey(sessionId)) return;
        var cancellation = new CancellationTokenSource();
        _autoReconnects[sessionId] = cancellation;
        _ = _thread.Run(() => RunAutoReconnectAsync(sessionId, profile, timeoutSeconds, retryIntervalSeconds, cancellation));
    }

    public bool IsAutoReconnectRunning(Guid sessionId)
    {
        _thread.Verify();
        return _autoReconnects.ContainsKey(sessionId);
    }

    private async Task RunAutoReconnectAsync(
        Guid sessionId, TerminalProfile profile, double timeoutSeconds, double retryIntervalSeconds, CancellationTokenSource cancellation)
    {
        try
        {
            await ReconnectSessionAsync(sessionId, profile, focusTab: false, force: false, waitUntilConnected: true,
                initialDelaySeconds: 0, timeoutSeconds, retryIntervalSeconds, cancellation.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or TerminalSessionException)
        {
            // Cancelled, the session closed, or the program could not start; the session shows its state.
        }
        if (_autoReconnects.GetValueOrDefault(sessionId) == cancellation) _autoReconnects.Remove(sessionId);
        cancellation.Dispose();
    }

    public void CancelAutoReconnect(Guid sessionId)
    {
        _thread.Verify();
        if (_autoReconnects.Remove(sessionId, out var cancellation)) cancellation.Cancel();
        _controllers.GetValueOrDefault(sessionId)?.SetReconnectProgress(active: false);
    }

    /// <summary>Ends every session (the app is quitting).</summary>
    public void Dispose()
    {
        _thread.Verify();
        foreach (var cancellation in _autoReconnects.Values) cancellation.Cancel();
        _autoReconnects.Clear();
        var controllers = _controllers.Values.ToList();
        _controllers.Clear();
        foreach (var controller in controllers) controller.Dispose();
    }

    // ---- ITerminalSessionManager ----

    public IReadOnlyList<LiveSessionSummary> LiveSessions(Guid profileId) =>
        [.. Controllers(profileId).Select(controller => controller.Summary())];

    public IReadOnlyList<LiveSessionSummary> AllLiveSessions()
    {
        _thread.Verify();
        return
        [
            .. _controllers.Values
                .OrderBy(controller => SwiftText.UuidString(controller.ProfileId), StringComparer.Ordinal)
                .ThenBy(controller => controller.SessionIndex)
                .Select(controller => controller.Summary()),
        ];
    }

    public LiveSessionSummary? LiveSession(Guid sessionId) => Controller(sessionId)?.Summary();

    public TerminalRuntimeInfo RuntimeInfo(Guid profileId)
    {
        var matching = LiveSessions(profileId);
        if ((matching.FirstOrDefault(session => session.Status.IsActive) ?? matching.LastOrDefault()) is not { } primary)
        {
            return new TerminalRuntimeInfo(profileId, new TerminalSessionStatus.Idle(),
                TerminalSessionController.DefaultCols, TerminalSessionController.DefaultRows, false);
        }
        return new TerminalRuntimeInfo(profileId, ProfileStatus(profileId), primary.Cols, primary.Rows, matching.Any(session => session.IsOpenInTab));
    }

    public Guid OpenSession(TerminalProfile profile, bool focusTab, bool forceNew)
    {
        if (!forceNew)
        {
            var matching = Controllers(profile.Id);
            if ((matching.FirstOrDefault(controller => controller.Status.IsActive) ?? matching.FirstOrDefault()) is { } existing)
            {
                existing.UpdateProfileName(profile.UniqueName);
                if (!existing.Status.IsActive) existing.Start(profile);
                OpenTabRequested?.Invoke(existing.SessionId, profile, focusTab);
                return existing.SessionId;
            }
        }

        var created = CreateAndStartSession(profile);
        OpenTabRequested?.Invoke(created.SessionId, profile, focusTab);
        return created.SessionId;
    }

    public Task<SessionReconnectResult> ReconnectSessionAsync(
        Guid? sessionId,
        TerminalProfile profile,
        bool focusTab,
        bool force,
        bool waitUntilConnected,
        double initialDelaySeconds,
        double timeoutSeconds,
        double retryIntervalSeconds) =>
        ReconnectSessionAsync(sessionId, profile, focusTab, force, waitUntilConnected, initialDelaySeconds, timeoutSeconds,
            retryIntervalSeconds, CancellationToken.None);

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TerminalSessionException">The session was closed meanwhile, or its program could not start.</exception>
    public Task<SessionReconnectResult> ReconnectSessionAsync(
        Guid? sessionId,
        TerminalProfile profile,
        bool focusTab,
        bool force,
        bool waitUntilConnected,
        double initialDelaySeconds,
        double timeoutSeconds,
        double retryIntervalSeconds,
        CancellationToken cancellationToken) =>
        _thread.Run(() => ReconnectCoreAsync(sessionId, profile, focusTab, force, waitUntilConnected, initialDelaySeconds, timeoutSeconds,
            retryIntervalSeconds, cancellationToken));

    private async Task<SessionReconnectResult> ReconnectCoreAsync(
        Guid? sessionId,
        TerminalProfile profile,
        bool focusTab,
        bool force,
        bool waitUntilConnected,
        double initialDelaySeconds,
        double timeoutSeconds,
        double retryIntervalSeconds,
        CancellationToken cancellationToken)
    {
        _thread.Verify();
        var clock = Stopwatch.StartNew();
        TerminalSessionController controller;
        bool createdFresh;
        if (sessionId is { } id && _controllers.TryGetValue(id, out var exact))
        {
            controller = exact;
            createdFresh = false;
        }
        else
        {
            var matching = Controllers(profile.Id);
            if ((matching.FirstOrDefault(candidate => candidate.Status.IsDisconnected) ?? matching.FirstOrDefault()) is { } existing)
            {
                controller = existing;
                createdFresh = false;
            }
            else
            {
                controller = CreateAndStartSession(profile);
                createdFresh = true;
            }
        }

        controller.UpdateProfileName(profile.UniqueName);
        OpenTabRequested?.Invoke(controller.SessionId, profile, focusTab);

        SessionReconnectResult Result(bool reconnected, bool connected, int attempts, string output, ulong nextSeq) => new()
        {
            SessionId = controller.SessionId,
            ProfileId = profile.Id,
            SessionIndex = controller.SessionIndex,
            Reconnected = reconnected,
            Connected = connected,
            Status = controller.Status,
            Attempts = attempts,
            ElapsedSeconds = clock.Elapsed.TotalSeconds,
            Output = output,
            ScreenTail = controller.ReadScreenSnapshot(40, includeANSI: false).Text,
            NextSeq = nextSeq,
        };

        if (!createdFresh && !force && controller.Status is TerminalSessionStatus.Running)
        {
            return Result(reconnected: false, connected: true, 0, "", controller.OutputBuffer.LatestSeq) with
            {
                AlreadyConnected = true,
                ElapsedSeconds = 0,
                Message = L10n.Tr("reconnect.already_connected"),
            };
        }

        var initialDelay = Math.Clamp(initialDelaySeconds, 0, 60);
        if (!createdFresh && initialDelay > 0)
        {
            controller.SetReconnectProgress(active: true, attempt: 0, L10n.Tr("reconnect.starting_in", SwiftRounded(initialDelay)));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(initialDelay), cancellationToken);
            }
            catch
            {
                controller.SetReconnectProgress(active: false);
                throw;
            }
        }

        var timeout = Math.Clamp(timeoutSeconds, 2, 600);
        var interval = Math.Clamp(retryIntervalSeconds, 0.5, 30);
        var deadline = clock.Elapsed + TimeSpan.FromSeconds(timeout);
        var overallStartSeq = controller.OutputBuffer.LatestSeq;
        var attempts = 0;

        void EnsureStillOpen()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_controllers.GetValueOrDefault(controller.SessionId), controller))
            {
                throw new TerminalSessionException(new TerminalSessionError.NotRunning(SwiftText.UuidString(controller.SessionId)));
            }
        }

        try
        {
            while (true)
            {
                EnsureStillOpen();
                attempts++;
                var attemptStartSeq = controller.OutputBuffer.LatestSeq;
                controller.SetReconnectProgress(waitUntilConnected, attempts,
                    attempts == 1 ? L10n.Tr("reconnect.connecting") : L10n.Tr("reconnect.attempt_n", attempts));

                if (!(createdFresh && attempts == 1)) controller.Restart(profile);

                if (!waitUntilConnected)
                {
                    var delta = controller.OutputBuffer.Read(overallStartSeq, stripANSI: true);
                    return Result(reconnected: true, controller.Status is TerminalSessionStatus.Running, attempts, delta.Text, delta.NextSeq) with
                    {
                        Message = L10n.Tr("reconnect.started"),
                    };
                }

                while (clock.Elapsed < deadline)
                {
                    EnsureStillOpen();
                    if (controller.Status is TerminalSessionStatus.Running)
                    {
                        // A short wait so the first prompt or banner arrives whole.
                        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                        var delta = controller.OutputBuffer.Read(overallStartSeq, stripANSI: true);
                        return Result(reconnected: true, connected: true, attempts, delta.Text, delta.NextSeq) with
                        {
                            Message = L10n.Tr("reconnect.succeeded"),
                        };
                    }

                    var attemptOutput = controller.OutputBuffer.Read(attemptStartSeq, stripANSI: true).Text;
                    if (controller.Status is TerminalSessionStatus.Connecting
                        && SSHConnectionStateDetector.DetectInteractivePrompt(attemptOutput) is { } prompt
                        && DateTimeOffset.UtcNow - controller.OutputBuffer.LastActivityDate >= TimeSpan.FromSeconds(0.45))
                    {
                        var delta = controller.OutputBuffer.Read(overallStartSeq, stripANSI: true);
                        return Result(reconnected: false, connected: false, attempts, delta.Text, delta.NextSeq) with
                        {
                            RequiresInteraction = true,
                            InteractionPrompt = prompt,
                            Message = L10n.Tr("reconnect.awaiting_prompt", prompt.RawValue),
                        };
                    }

                    if (!controller.Status.IsActive)
                    {
                        if (SSHConnectionStateDetector.DetectFatalError(attemptOutput) is { } fatal)
                        {
                            var delta = controller.OutputBuffer.Read(overallStartSeq, stripANSI: true);
                            return Result(reconnected: false, connected: false, attempts, delta.Text, delta.NextSeq) with
                            {
                                FatalError = fatal,
                                Message = L10n.Tr("reconnect.fatal_error", fatal.RawValue),
                            };
                        }
                        break;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                }

                if (clock.Elapsed >= deadline)
                {
                    var delta = controller.OutputBuffer.Read(overallStartSeq, stripANSI: true);
                    return Result(reconnected: false, controller.Status is TerminalSessionStatus.Running, attempts, delta.Text, delta.NextSeq) with
                    {
                        TimedOut = true,
                        Message = L10n.Tr("reconnect.timed_out", (int)timeout),
                    };
                }

                var remaining = (deadline - clock.Elapsed).TotalSeconds;
                var wait = Math.Min(interval, Math.Max(0.1, remaining));
                controller.SetReconnectProgress(active: true, attempts, L10n.Tr("reconnect.waiting_retry", attempts + 1, SwiftRounded(wait)));
                await Task.Delay(TimeSpan.FromSeconds(wait), cancellationToken);
            }
        }
        finally
        {
            controller.SetReconnectProgress(active: false);
        }
    }

    /// <summary>Swift's <c>Int(x.rounded())</c>: halves round away from zero (0.5 s is shown as 1 s).</summary>
    private static int SwiftRounded(double seconds) => (int)Math.Round(seconds, MidpointRounding.AwayFromZero);

    public void CloseSession(Guid sessionId)
    {
        CancelAutoReconnect(sessionId);
        if (_controllers.Remove(sessionId, out var controller))
        {
            controller.Dispose();
            SessionsChanged?.Invoke();
        }
        CloseSessionRequested?.Invoke(sessionId);
    }

    public void CloseSessions(Guid profileId)
    {
        foreach (var controller in Controllers(profileId)) CloseSession(controller.SessionId);
    }

    public void SendInput(Guid sessionId, byte[] data) => RunningController(sessionId).SendRaw(data);

    public Task<CommandRunResult> RunCommandAsync(Guid sessionId, string command, double timeoutSeconds, ulong idleWaitMilliseconds) =>
        _thread.Run(() => RunCommandCoreAsync(sessionId, command, timeoutSeconds, idleWaitMilliseconds));

    private async Task<CommandRunResult> RunCommandCoreAsync(Guid sessionId, string command, double timeoutSeconds, ulong idleWaitMilliseconds)
    {
        var controller = RunningController(sessionId);
        var startSeq = controller.OutputBuffer.LatestSeq;
        controller.SendRaw(System.Text.Encoding.UTF8.GetBytes(command + "\r"));

        var clock = Stopwatch.StartNew();
        var deadline = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 0.5, 60.0));
        var idle = TimeSpan.FromSeconds(Math.Max(idleWaitMilliseconds, 150) / 1000.0);
        var sawNewOutput = false;

        while (clock.Elapsed < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            if (controller.OutputBuffer.LatestSeq > startSeq) sawNewOutput = true;
            if (sawNewOutput && DateTimeOffset.UtcNow - controller.OutputBuffer.LastActivityDate >= idle) break;
            if (!controller.Status.IsActive) break;
        }

        var status = controller.Status;
        var timedOut = status.IsActive && clock.Elapsed >= deadline
            && (!sawNewOutput || DateTimeOffset.UtcNow - controller.OutputBuffer.LastActivityDate < idle);
        var delta = controller.OutputBuffer.Read(startSeq, stripANSI: true);
        return new CommandRunResult(
            delta.Text,
            controller.ReadScreenSnapshot(40, includeANSI: false).Text,
            delta.NextSeq,
            timedOut,
            status,
            status.IsDisconnected,
            status.ExitCode);
    }

    public TerminalScreenSnapshot ReadScreen(Guid sessionId, int maxLines, bool includeANSI) =>
        Existing(sessionId).ReadScreenSnapshot(maxLines, includeANSI);

    public OutputReadResult ReadOutput(Guid sessionId, ulong sinceSeq, bool stripANSI) =>
        Existing(sessionId).OutputBuffer.Read(sinceSeq, stripANSI);

    private TerminalSessionController Existing(Guid sessionId) =>
        Controller(sessionId) ?? throw new TerminalSessionException(new TerminalSessionError.NotRunning(SwiftText.UuidString(sessionId)));

    /// <summary>The session, if its program is running; macOS names the profile in these errors.</summary>
    private TerminalSessionController RunningController(Guid sessionId)
    {
        var controller = Existing(sessionId);
        if (controller.Status is TerminalSessionStatus.Disconnected disconnected)
        {
            throw new TerminalSessionException(new TerminalSessionError.Disconnected(controller.ProfileName, disconnected.Code));
        }
        if (!controller.Status.IsActive) throw new TerminalSessionException(new TerminalSessionError.NotRunning(controller.ProfileName));
        return controller;
    }
}
