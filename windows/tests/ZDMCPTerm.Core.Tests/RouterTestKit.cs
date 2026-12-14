using System.Text;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Sessions in memory, for router tests on any system: no program runs, and input comes back as output the way a
/// terminal echoes what is typed (Enter becomes a line break).
/// </summary>
internal sealed class EchoSessionManager : ITerminalSessionManager
{
    private sealed class Session(Guid id, Guid profileId, int index)
    {
        public Guid Id { get; } = id;
        public Guid ProfileId { get; } = profileId;
        public int Index { get; } = index;
        public OutputRingBuffer Buffer { get; } = new();
        public TerminalSessionStatus Status { get; set; } = new TerminalSessionStatus.Running();
        public string? CustomTitle { get; set; }

        public LiveSessionSummary Summary() =>
            new(Id, ProfileId, Index, Status, 120, 36, Status.IsActive || Status.IsDisconnected, CustomTitle);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Session> _sessions = [];

    /// <summary>Every write, in order.</summary>
    public List<(Guid SessionId, byte[] Data)> Sent { get; } = [];

    public Guid? FocusedSessionId { get; set; }

    public Dictionary<Guid, string> WorkingDirectories { get; } = [];

    /// <summary>Why <see cref="OpenSession"/> fails, as a program that cannot start; <c>null</c> to open.</summary>
    public string? StartFailure { get; set; }

    /// <summary>What a new session has printed and its status right after it opened; by default it just runs.</summary>
    public (string Output, TerminalSessionStatus Status)? OpensWith { get; set; }

    public string? WorkingDirectory(Guid sessionId) => WorkingDirectories.GetValueOrDefault(sessionId);

    public void SetStatus(Guid sessionId, TerminalSessionStatus status)
    {
        lock (_gate) _sessions[sessionId].Status = status;
    }

    public void SetCustomTitle(Guid sessionId, string? title)
    {
        lock (_gate) _sessions[sessionId].CustomTitle = title;
    }

    /// <summary>Output from the program.</summary>
    public void Emit(Guid sessionId, string text)
    {
        lock (_gate) _sessions[sessionId].Buffer.Append(Encoding.UTF8.GetBytes(text));
    }

    public TerminalRuntimeInfo RuntimeInfo(Guid profileId) =>
        LiveSessions(profileId) is [var first, ..]
            ? new TerminalRuntimeInfo(profileId, first.Status, first.Cols, first.Rows, true)
            : new TerminalRuntimeInfo(profileId, new TerminalSessionStatus.Idle(), 120, 36, false);

    public IReadOnlyList<LiveSessionSummary> LiveSessions(Guid profileId)
    {
        lock (_gate) return [.. _sessions.Values.Where(s => s.ProfileId == profileId).OrderBy(s => s.Index).Select(s => s.Summary())];
    }

    public IReadOnlyList<LiveSessionSummary> AllLiveSessions()
    {
        lock (_gate)
        {
            return [.. _sessions.Values.OrderBy(s => Text.SwiftText.UuidString(s.ProfileId), StringComparer.Ordinal).ThenBy(s => s.Index).Select(s => s.Summary())];
        }
    }

    public LiveSessionSummary? LiveSession(Guid sessionId)
    {
        lock (_gate) return _sessions.GetValueOrDefault(sessionId)?.Summary();
    }

    public Guid OpenSession(TerminalProfile profile, bool focusTab, bool forceNew)
    {
        if (StartFailure is { } reason) throw new TerminalSessionException(new TerminalSessionError.FailedToStart(reason));
        lock (_gate)
        {
            var mine = _sessions.Values.Where(s => s.ProfileId == profile.Id).OrderBy(s => s.Index).ToList();
            if (!forceNew && (mine.FirstOrDefault(s => s.Status.IsActive) ?? mine.FirstOrDefault()) is { } existing)
            {
                existing.Status = new TerminalSessionStatus.Running();
                return existing.Id;
            }
            var index = 1;
            while (mine.Any(s => s.Index == index)) index++;
            var session = new Session(Guid.NewGuid(), profile.Id, index);
            _sessions[session.Id] = session;
            if (OpensWith is { } opening)
            {
                session.Buffer.Append(Encoding.UTF8.GetBytes(opening.Output));
                session.Status = opening.Status;
            }
            if (profile.StartupCommand is { Length: > 0 } startup) Echo(session, Encoding.UTF8.GetBytes(startup + "\r"));
            return session.Id;
        }
    }

    public Task<SessionReconnectResult> ReconnectSessionAsync(
        Guid? sessionId, TerminalProfile profile, bool focusTab, bool force, bool waitUntilConnected,
        double initialDelaySeconds, double timeoutSeconds, double retryIntervalSeconds)
    {
        var id = sessionId ?? OpenSession(profile, focusTab, forceNew: true);
        lock (_gate)
        {
            var session = _sessions[id];
            session.Status = new TerminalSessionStatus.Running();
            return Task.FromResult(new SessionReconnectResult
            {
                SessionId = id,
                ProfileId = profile.Id,
                SessionIndex = session.Index,
                Reconnected = true,
                Connected = true,
                Status = session.Status,
                Attempts = 1,
                ElapsedSeconds = 0.25,
                Output = "",
                ScreenTail = session.Buffer.TailLines(40),
                NextSeq = session.Buffer.LatestSeq,
                Message = "Reconnected.",
            });
        }
    }

    public void CloseSession(Guid sessionId)
    {
        lock (_gate) _sessions.Remove(sessionId);
    }

    public void CloseSessions(Guid profileId)
    {
        lock (_gate)
        {
            foreach (var id in _sessions.Values.Where(s => s.ProfileId == profileId).Select(s => s.Id).ToList()) _sessions.Remove(id);
        }
    }

    public void SendInput(Guid sessionId, byte[] data)
    {
        lock (_gate) Echo(Writable(sessionId), data);
    }

    public Task<CommandRunResult> RunCommandAsync(Guid sessionId, CommandRunRequest request)
    {
        lock (_gate)
        {
            var session = Writable(sessionId);
            var start = session.Buffer.LatestSeq;
            Echo(session, Encoding.UTF8.GetBytes(request.Command + "\r"));
            var delta = session.Buffer.Read(start);
            var tail = request.IncludeScreenTail ? session.Buffer.TailLines(40) : null;
            return Task.FromResult(new CommandRunResult(delta.Text, tail, delta.NextSeq, TimedOut: false, session.Status)
            {
                Completed = true,
                CommandExitCode = 0,
            });
        }
    }

    public Dictionary<Guid, TerminalActivity> Activities { get; } = [];

    public TerminalActivity Activity(Guid sessionId) => Activities.GetValueOrDefault(sessionId, TerminalActivity.Unknown);

    public TerminalScreenSnapshot ReadScreen(Guid sessionId, int maxLines, bool includeANSI)
    {
        lock (_gate)
        {
            var session = Existing(sessionId);
            return new TerminalScreenSnapshot(session.Buffer.TailLines(maxLines, !includeANSI), 120, 36, session.Status, session.Buffer.LatestSeq);
        }
    }

    public OutputReadResult ReadOutput(Guid sessionId, ulong sinceSeq, bool stripANSI)
    {
        lock (_gate) return Existing(sessionId).Buffer.Read(sinceSeq, stripANSI);
    }

    private void Echo(Session session, byte[] data)
    {
        Sent.Add((session.Id, data));
        session.Buffer.Append(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("\r", "\r\n", StringComparison.Ordinal)));
    }

    private Session Existing(Guid sessionId) =>
        _sessions.GetValueOrDefault(sessionId)
        ?? throw new TerminalSessionException(new TerminalSessionError.NotRunning(Text.SwiftText.UuidString(sessionId)));

    private Session Writable(Guid sessionId)
    {
        var session = Existing(sessionId);
        if (session.Status is TerminalSessionStatus.Disconnected disconnected)
        {
            throw new TerminalSessionException(new TerminalSessionError.Disconnected(Text.SwiftText.UuidString(sessionId), disconnected.Code));
        }
        if (!session.Status.IsActive) throw new TerminalSessionException(new TerminalSessionError.NotRunning(Text.SwiftText.UuidString(sessionId)));
        return session;
    }
}

/// <summary>A tool result: the text, and the text parsed when it is JSON.</summary>
internal sealed record ToolCallResult(bool IsError, string Text)
{
    public JsonNode? Json
    {
        get
        {
            try
            {
                return JsonNode.Parse(Text);
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }
}

/// <summary>A router over a new workspace in a temporary folder, as the macOS router tests set one up.</summary>
internal sealed class RouterHarness : IDisposable
{
    private readonly TempDirectory _temp = new();

    /// <param name="lineFeedsAsEnter">The router's <see cref="MCPToolRouter.LineFeedsAsEnter"/>; by default as on this system.</param>
    public RouterHarness(ITerminalSessionManager? sessions = null, bool? lineFeedsAsEnter = null)
    {
        StorePath = _temp.NewStorePath();
        Store = new WorkspaceStore(StorePath, seedDefaultsIfEmpty: true);
        Sessions = sessions ?? new EchoSessionManager();
        Router = new MCPToolRouter(Store, Sessions, Approvals, SpecialKeys, SpecialKeyApprovals)
        {
            LineFeedsAsEnter = lineFeedsAsEnter ?? OperatingSystem.IsWindows(),
        };
    }

    public string StorePath { get; }

    public WorkspaceStore Store { get; }

    public ITerminalSessionManager Sessions { get; }

    public MCPApprovalManager Approvals { get; } = new();

    public SpecialKeyStore SpecialKeys { get; } = new();

    public SpecialKeyApprovalManager SpecialKeyApprovals { get; } = new();

    public MCPToolRouter Router { get; }

    public MCPSecurityMode Mode
    {
        get => Store.SecurityPolicy.Mode;
        set => Store.SecurityPolicy = Store.SecurityPolicy with { Mode = value };
    }

    public async Task<JSONRPCResponse?> RequestAsync(string method, JSONValue? parameters = null, JSONRPCId? id = null) =>
        await Router.HandleAsync(new JSONRPCRequest("2.0", id ?? new JSONRPCId.Int(1), method, parameters));

    public async Task<ToolCallResult> CallAsync(string name, JSONObject? arguments = null)
    {
        var response = await RequestAsync("tools/call", new JSONObject { ["name"] = name, ["arguments"] = arguments ?? new JSONObject() });
        Assert.NotNull(response);
        var result = response.Result;
        Assert.NotNull(result);
        return new ToolCallResult(
            result["isError"]?.BoolValue ?? false,
            result["content"]?.ArrayValue?.FirstOrDefault()?["text"]?.StringValue ?? "");
    }

    public void Dispose()
    {
        (Sessions as IDisposable)?.Dispose();
        _temp.Dispose();
    }
}

/// <summary>The sessions the ported macOS router tests drive: real programs on Windows, echoing ones elsewhere.</summary>
internal static class TestSessions
{
    public static ITerminalSessionManager Create() =>
        OperatingSystem.IsWindows() ? new HeadlessSessionManager() : new EchoSessionManager();

    /// <summary>A standard shell for <c>create_terminal</c>: <c>/bin/sh</c> in the macOS tests.</summary>
    public static string Shell => OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
}
