using System.Runtime.Versioning;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Threading;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// Port of the macOS <c>AppCoordinator</c>'s MCP part: the tool router over the window's sessions, the HTTP server
/// and its token, and the two approval queues (commands and special keys) the window shows as cards.
/// </summary>
/// <remarks>
/// <para>Belongs to the sessions' (UI) thread, like <see cref="AppCoordinator"/>. The router runs on a scheduler of
/// that thread, so router calls interleave only at their awaits, as on the macOS main actor (docs/WINDOWS_PORT.ko.md,
/// 34). The approval queues and the server raise their events on other threads too (a timer thread for a timeout);
/// each is posted to the UI thread, where the sessions' approval marks are set again from what is still waiting and
/// <see cref="Changed"/> is raised. The window never sees another thread.</para>
/// <para>The token file is <c>mcp-auth.json</c> beside the workspace file, which is the default
/// <see cref="MCPAuthStore.DefaultPath"/> for the default workspace and moves with another one.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class MCPCoordinator : IDisposable
{
    private readonly AppCoordinator _app;
    private readonly ThreadAffinity _thread;
    private ushort? _portOverride;
    private bool _disposed;

    /// <param name="portOverride">The port to listen on instead of the saved one (a test run's); changing the port in
    /// the settings replaces it.</param>
    public MCPCoordinator(AppCoordinator app, ushort? portOverride = null)
    {
        _thread = app.Sessions.Thread;
        _thread.Verify();
        _app = app;
        _portOverride = portOverride;
        AuthPath = Path.Combine(Path.GetDirectoryName(app.Store.StoragePath)!, "mcp-auth.json");
        Router = new MCPToolRouter(app.Store, app.Sessions, Approvals, SpecialKeys, SpecialKeyApprovals);
        Server = new MCPHTTPServer(Router, authToken: "", app.Store.SecurityPolicy.RequireAuthToken, _thread.Scheduler());

        Approvals.ApprovalRequested += OnMCPRequested;
        Approvals.ApprovalResolved += OnMCPResolved;
        Approvals.Changed += OnQueueChanged;
        SpecialKeyApprovals.ApprovalRequested += OnKeyRequested;
        SpecialKeyApprovals.ApprovalResolved += OnKeyResolved;
        SpecialKeyApprovals.Changed += OnQueueChanged;
        Server.StateChanged += OnServerStateChanged;
    }

    /// <summary>The server's state, the token, the waiting requests or the activity log changed. UI thread.</summary>
    public event Action? Changed;

    /// <summary>A request started waiting: the window asks for the user's attention (macOS
    /// <c>requestUserAttention</c>). UI thread.</summary>
    public event Action? AttentionRequested;

    public MCPApprovalManager Approvals { get; } = new();

    /// <summary>The window's special keys (<see cref="AppCoordinator.SpecialKeys"/>), which MCP types too.</summary>
    public SpecialKeyStore SpecialKeys => _app.SpecialKeys;

    public SpecialKeyApprovalManager SpecialKeyApprovals { get; } = new();

    public MCPToolRouter Router { get; }

    public MCPHTTPServer Server { get; }

    public string AuthPath { get; }

    /// <summary>The token and port in <see cref="AuthPath"/>; null until loaded or when it could not be read.</summary>
    public MCPAuthConfig? Auth { get; private set; }

    /// <summary>As the window shows it: the server's, or <see cref="MCPHTTPServerState.Failed"/> when the token could
    /// not be read.</summary>
    public MCPHTTPServerState State { get; private set; } = new MCPHTTPServerState.Stopped();

    /// <summary>The port the server listens on when started.</summary>
    public ushort Port => _portOverride ?? _app.Store.SecurityPolicy.ServerPort;

    public int PendingCount => Approvals.PendingRequests.Count + SpecialKeyApprovals.PendingRequests.Count;

    /// <summary>At the window's start: the server, if the policy says so (macOS <c>bootstrapIfNeeded</c>).</summary>
    public void Bootstrap()
    {
        _thread.Verify();
        if (_app.Store.SecurityPolicy.AutoStartServer) Start();
    }

    // ---- Server ----

    /// <summary>
    /// Loads the token, then listens. A token file that cannot be read leaves the server off with an alert (32): macOS
    /// makes a new token, which locks out every client set up with the old one. A port that cannot be taken is the
    /// server's <see cref="MCPHTTPServerState.Failed"/>, as on macOS.
    /// </summary>
    public void Start()
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryLoadAuth(() => MCPAuthStore.LoadOrCreate(Port, AuthPath))) return;
        Server.UpdateAuth(Auth!.Token, _app.Store.SecurityPolicy.RequireAuthToken);
        Server.Start(Port);
        SetState(Server.State);
    }

    public void Stop()
    {
        _thread.Verify();
        Server.Stop();
        SetState(Server.State);
    }

    public void Restart()
    {
        Stop();
        Start();
    }

    public void RegenerateToken()
    {
        _thread.Verify();
        if (!TryLoadAuth(() => MCPAuthStore.RegenerateToken(Port, AuthPath))) return;
        Server.UpdateAuth(Auth!.Token, _app.Store.SecurityPolicy.RequireAuthToken);
        Changed?.Invoke();
    }

    /// <summary>Saves the policy; a new port restarts a running server on it (macOS <c>updateSecurityPolicy</c>).</summary>
    public void UpdateSecurityPolicy(MCPSecurityPolicy policy)
    {
        _thread.Verify();
        var previous = _app.Store.SecurityPolicy;
        _app.Store.SecurityPolicy = policy;
        if (previous.RequireAuthToken != policy.RequireAuthToken && Auth is { } auth)
        {
            Server.UpdateAuth(auth.Token, policy.RequireAuthToken);
        }
        if (previous.ServerPort != policy.ServerPort)
        {
            _portOverride = null;
            if (State is MCPHTTPServerState.Running) Restart();
            else TryLoadAuth(() => MCPAuthStore.LoadOrCreate(Port, AuthPath));
        }
        Changed?.Invoke();
    }

    private bool TryLoadAuth(Func<MCPAuthConfig> load)
    {
        try
        {
            Auth = load();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Auth = null;
            Server.Stop();
            SetState(new MCPHTTPServerState.Failed(error.Message));
            _app.ShowAlert(L10n.Tr("mcp.auth_unreadable_windows", AuthPath, error.Message));
            return false;
        }
    }

    private void SetState(MCPHTTPServerState state)
    {
        if (Equals(State, state)) return;
        State = state;
        Changed?.Invoke();
    }

    // ---- Approvals (the cards' buttons) ----

    public void ApproveOnce(MCPApprovalRequest request) => Approvals.ApproveOnce(request.Id);

    public void ApproveTemporarily(MCPApprovalRequest request, int? minutes = null) =>
        Approvals.ApproveTemporarily(request.Id, minutes ?? _app.Store.SecurityPolicy.TemporaryApprovalMinutes);

    /// <summary>Sets the terminal to approve every MCP command from now on, then approves.</summary>
    public void ApproveAlways(MCPApprovalRequest request)
    {
        _thread.Verify();
        if (request.TargetTerminalId is { } terminalId && _app.Store.ProfileById(terminalId) is { } profile)
        {
            try
            {
                _app.Store.UpdateProfile(profile with { McpAccess = MCPAccessLevel.AutoApprove });
            }
            catch (WorkspaceStoreException error)
            {
                _app.ShowAlert(error.Message);
            }
        }
        Approvals.ApproveAlways(request.Id);
    }

    public void Reject(MCPApprovalRequest request) => Approvals.Reject(request.Id);

    public void ApproveKeyOnce(SpecialKeyApprovalRequest request) => SpecialKeyApprovals.ApproveOnce(request.Id);

    /// <param name="rememberAsDefault">The user picked the duration, or the client asked for none: later requests
    /// start with it (macOS <c>defaultGrantMinutes</c>).</param>
    public void ApproveKeyForDuration(SpecialKeyApprovalRequest request, int minutes, bool rememberAsDefault)
    {
        if (rememberAsDefault) SpecialKeyApprovals.DefaultGrantMinutes = minutes;
        SpecialKeyApprovals.ApproveForDuration(request.Id, minutes);
    }

    public void ApproveKeyUntilExit(SpecialKeyApprovalRequest request) => SpecialKeyApprovals.ApproveUntilAppExit(request.Id);

    public void RejectKey(SpecialKeyApprovalRequest request) => SpecialKeyApprovals.Reject(request.Id);

    // ---- Events from other threads ----

    private void OnMCPRequested(MCPApprovalRequest request) => PostRequested(request.TargetTerminalId);

    private void OnKeyRequested(SpecialKeyApprovalRequest request) => PostRequested(request.TargetTerminalId);

    private void OnMCPResolved(MCPApprovalRequest request, MCPApprovalDecision decision) => PostResolved(request.TargetTerminalId);

    private void OnKeyResolved(SpecialKeyApprovalRequest request, SpecialKeyApprovalDecision decision) => PostResolved(request.TargetTerminalId);

    private void OnQueueChanged() => Post(() => Changed?.Invoke());

    /// <summary>Posts run after the start or stop that raised them, so they take the server's state then, not the
    /// event's: a restart's stop must not show after its start.</summary>
    private void OnServerStateChanged(MCPHTTPServerState state) => Post(() =>
    {
        // A token failure stays shown until the next start; the server only stopped for it.
        if (Auth is null && State is MCPHTTPServerState.Failed) return;
        SetState(Server.State);
    });

    private void PostRequested(Guid? terminalId) => Post(() =>
    {
        SyncApprovalWaiting(terminalId);
        AttentionRequested?.Invoke();
    });

    private void PostResolved(Guid? terminalId) => Post(() => SyncApprovalWaiting(terminalId));

    /// <summary>The terminal's sessions show the waiting mark while any request for it waits (macOS
    /// <c>syncApprovalWaitingState</c>); set from the queues, so the order the posts run in does not matter.</summary>
    private void SyncApprovalWaiting(Guid? terminalId)
    {
        if (terminalId is not { } id) return;
        var waiting = Approvals.PendingRequests.Any(request => request.TargetTerminalId == id)
            || SpecialKeyApprovals.PendingRequests.Any(request => request.TargetTerminalId == id);
        _app.Sessions.SetApprovalWaiting(waiting, id);
    }

    /// <summary>
    /// Completes once the server has no connection open. After <see cref="Dispose"/>, that is once every client it
    /// turned down has its answer, and the calls still running have theirs.
    /// </summary>
    public Task WhenClientsAnswered() => Server.WhenConnectionsClosed();

    private void Post(Action action) => _thread.Post(() =>
    {
        if (!_disposed) action();
    });

    /// <summary>
    /// Stops the server and turns down what still waits, so each client gets an answer instead of waiting for its
    /// timeout; a command already running finishes with its session.
    /// </summary>
    /// <remarks>The router writes those answers from this thread's queue, after this returns: keep the thread
    /// running until <see cref="WhenClientsAnswered"/> completes.</remarks>
    public void Dispose()
    {
        _thread.Verify();
        if (_disposed) return;
        _disposed = true;
        Server.StateChanged -= OnServerStateChanged;
        Server.Stop();
        var reason = L10n.Tr("approval.app_closing_windows");
        foreach (var request in Approvals.PendingRequests) Approvals.Reject(request.Id, reason);
        foreach (var request in SpecialKeyApprovals.PendingRequests) SpecialKeyApprovals.Reject(request.Id, reason);
        Approvals.ApprovalRequested -= OnMCPRequested;
        Approvals.ApprovalResolved -= OnMCPResolved;
        Approvals.Changed -= OnQueueChanged;
        SpecialKeyApprovals.ApprovalRequested -= OnKeyRequested;
        SpecialKeyApprovals.ApprovalResolved -= OnKeyResolved;
        SpecialKeyApprovals.Changed -= OnQueueChanged;
    }
}
