using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The HTTP server beyond the macOS fixture: where it listens, its states, time and size limits, streams, and how
/// requests reach the router (one at a time, interleaving only while one waits, as on the macOS main actor).
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class MCPHTTPServerTests : IDisposable
{
    private const string Token = "fixture-token";
    private const string Ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly RouterHarness _harness = new();
    private readonly ConcurrentExclusiveSchedulerPair _mainActor = new();
    private readonly MCPHTTPServer _server;

    public MCPHTTPServerTests()
    {
        L10n.SetLanguage(AppLanguage.English);
        _server = new MCPHTTPServer(_harness.Router, Token, requireAuthToken: true, _mainActor.ExclusiveScheduler);
    }

    public void Dispose()
    {
        _server.Dispose();
        _harness.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private ushort Start()
    {
        _server.Start(0);
        Assert.NotEqual(0, _server.BoundPort);
        return _server.BoundPort;
    }

    /// <summary>Runs <paramref name="action"/> where router calls run, as the app's UI thread would.</summary>
    private Task OnMainActor(Action action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.DenyChildAttach, _mainActor.ExclusiveScheduler);

    private static string ToolCall(string name, JSONObject arguments, int id = 1) =>
        new JSONValue.Object(new JSONObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JSONObject { ["name"] = name, ["arguments"] = arguments },
        }).ToJson();

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"timed out waiting for {what}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static byte[] Health(int port) => Encoding.ASCII.GetBytes($"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");

    // Listening

    [Fact]
    public async Task ListensOnLoopbackOnlyAndReportsItsStates()
    {
        var states = new List<MCPHTTPServerState>();
        _server.StateChanged += state =>
        {
            lock (states) states.Add(state);
        };
        var port = Start();
        Assert.Equal(new MCPHTTPServerState.Running(port), _server.State);
        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, Health(port))));

        // Another address of this machine does not reach it.
        var other = NetworkInterface.GetAllNetworkInterfaces()
            .Where(card => card.OperationalStatus == OperationalStatus.Up)
            .SelectMany(card => card.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        if (other is not null)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await Assert.ThrowsAnyAsync<SocketException>(async () =>
                await socket.ConnectAsync(other, port, TestContext.Current.CancellationToken));
        }

        _server.Stop();
        Assert.Equal(0, _server.BoundPort);
        Assert.Equal(new MCPHTTPServerState.Stopped(), _server.State);
        await Assert.ThrowsAnyAsync<SocketException>(async () => await HTTPWire.ConnectAsync(port));
        lock (states)
        {
            Assert.Equal([new MCPHTTPServerState.Stopped(), new MCPHTTPServerState.Running(port), new MCPHTTPServerState.Stopped()], states);
        }
    }

    [Fact]
    public async Task ReportsAPortInUseAsFailed()
    {
        var port = Start();
        using var second = new MCPHTTPServer(_harness.Router, Token);
        var states = new List<MCPHTTPServerState>();
        second.StateChanged += states.Add;

        second.Start(port);

        Assert.IsType<MCPHTTPServerState.Failed>(second.State);
        Assert.Equal(0, second.BoundPort);
        Assert.Equal(2, states.Count);
        Assert.IsType<MCPHTTPServerState.Failed>(states[1]);
        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, Health(port))));
    }

    /// <summary>
    /// The app listens on a fixed port and its server can be switched off and on, so a restart on the same port must
    /// work while connections of the last run are left: one closed by the server (waiting out TIME_WAIT on its side),
    /// one answered but not closed by the client, and one still waiting for approval.
    /// </summary>
    [Theory]
    [InlineData("answered")]
    [InlineData("unclosed")]
    [InlineData("waiting")]
    public async Task RestartsOnTheSamePortWithConnectionsLeft(string left)
    {
        _harness.Mode = MCPSecurityMode.Strict;
        var requested = new List<Guid>();
        _harness.Approvals.ApprovalRequested += request =>
        {
            lock (requested) requested.Add(request.Id);
        };
        var sessionId = _harness.Sessions.OpenSession(_harness.Store.ProfileNamed("local-main")!, focusTab: false, forceNew: false);
        var port = Start();
        Socket? unclosed = null;
        Task<byte[]>? waiting = null;
        switch (left)
        {
            case "answered":
                Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, Health(port))));
                await Eventually(() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                    .Any(connection => connection.LocalEndPoint.Port == port && connection.State == TcpState.TimeWait), "TIME_WAIT");
                break;
            case "unclosed":
                unclosed = await HTTPWire.ConnectAsync(port);
                await HTTPWire.SendAsync(unclosed, Health(port));
                Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ReceiveAsync(unclosed)));
                break;
            default:
                waiting = HTTPWire.ExchangeAsync(port, HTTPWire.Post(port,
                    ToolCall("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["text"] = "ls", ["key"] = "enter" })));
                await Eventually(() =>
                {
                    lock (requested) return requested.Count == 1;
                }, "the approval request");
                break;
        }

        _server.Start(port);

        Assert.Equal(new MCPHTTPServerState.Running(port), _server.State);
        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, Health(port))));
        unclosed?.Dispose();
        if (waiting is not null)
        {
            await OnMainActor(() => _harness.Approvals.ApproveOnce(requested[0]));
            Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await waiting));
        }
    }

    // Limits

    [Fact]
    public async Task DropsARequestNotSentInTime()
    {
        _server.RequestReadTimeout = TimeSpan.FromMilliseconds(300);
        var port = Start();
        using var socket = await HTTPWire.ConnectAsync(port);
        await socket.SendAsync(Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\n"), SocketFlags.None);
        var clock = Stopwatch.StartNew();

        var answer = await HTTPWire.ReceiveAsync(socket);

        Assert.Empty(answer);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5));
    }

    [Theory]
    // The header block (up to the blank line) is 16 380 or 16 381 bytes and the body 4 MiB of spaces: one byte more
    // than 4 MiB + 16 KiB in all is too large, however well formed.
    [InlineData(16_380, "HTTP/1.1 400 Bad Request")]
    [InlineData(16_381, "HTTP/1.1 413 Payload Too Large")]
    public async Task RefusesARequestPastTheSizeLimit(int headerLength, string status)
    {
        var port = Start();
        var head = $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {Token}\r\nContent-Length: {MCPHTTPRequestReader.MaxBodyBytes}\r\nX-Pad: ";
        head += new string('a', headerLength - head.Length);
        byte[] request = [.. Encoding.ASCII.GetBytes(head + "\r\n\r\n"), .. Enumerable.Repeat((byte)' ', MCPHTTPRequestReader.MaxBodyBytes)];
        Assert.Equal(MCPHTTPRequestReader.MaxBodyBytes + MCPHTTPRequestReader.MaxHeaderBytes + headerLength - 16_380, request.Length);

        var answer = await HTTPWire.ExchangeAsync(port, request);

        Assert.Equal(status, HTTPWire.Status(answer));
        Assert.Equal(status.EndsWith("413 Payload Too Large", StringComparison.Ordinal)
            ? "Request too large"
            : """{"error":{"code":-32700,"message":"Parse error: invalid JSON-RPC 2.0 request"},"jsonrpc":"2.0"}""", HTTPWire.Body(answer));
    }

    [Theory]
    [InlineData(511, "HTTP/1.1 200 OK")]
    [InlineData(512, "HTTP/1.1 400 Bad Request")]
    [InlineData(100_000, "HTTP/1.1 400 Bad Request")]
    public async Task ReadsBodiesNestedUpToTheJsonLimit(int depth, string status)
    {
        var port = Start();
        var body = """{"jsonrpc":"2.0","id":1,"method":"ping","params":""" + new string('[', depth) + new string(']', depth) + "}";

        Assert.Equal(status, HTTPWire.Status(await HTTPWire.ExchangeAsync(port, HTTPWire.Post(port, body))));
        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, Health(port))));
    }

    [Fact]
    public async Task LimitsOpenStreamsAndClosesThemOnStop()
    {
        var port = Start();
        var open = Encoding.ASCII.GetBytes($"GET /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {Token}\r\n\r\n");
        var streams = new List<Socket>();
        try
        {
            for (var i = 0; i < MCPHTTPServer.MaxSSEConnections; i++)
            {
                var socket = await HTTPWire.ConnectAsync(port);
                streams.Add(socket);
                await HTTPWire.SendAsync(socket, open);
                Assert.EndsWith(": zdmcpterm stream connected\n\n", Encoding.UTF8.GetString(await HTTPWire.ReceiveAsync(socket, stream: true)));
            }
            Assert.Equal(MCPHTTPServer.MaxSSEConnections, _server.OpenStreamCount);

            var refused = await HTTPWire.ExchangeAsync(port, open);
            Assert.Equal("HTTP/1.1 429 Too Many Requests", HTTPWire.Status(refused));
            Assert.Equal("""{"error":"Too many concurrent SSE streams."}""", HTTPWire.Body(refused));

            // A stream the client closes frees its place.
            streams[0].Dispose();
            streams.RemoveAt(0);
            await Eventually(() => _server.OpenStreamCount == MCPHTTPServer.MaxSSEConnections - 1, "the closed stream to be let go");
            var again = await HTTPWire.ConnectAsync(port);
            streams.Add(again);
            await HTTPWire.SendAsync(again, open);
            Assert.StartsWith("HTTP/1.1 200 OK", Encoding.UTF8.GetString(await HTTPWire.ReceiveAsync(again, stream: true)));

            _server.Stop();

            Assert.Equal(0, _server.OpenStreamCount);
            // The streams' connections are let go at once, so a closing window does not wait for them.
            await _server.WhenConnectionsClosed().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            foreach (var socket in streams) Assert.Empty(await HTTPWire.ReceiveAsync(socket));
        }
        finally
        {
            foreach (var socket in streams) socket.Dispose();
        }
    }

    // The router

    [Fact]
    public async Task AnswersOtherRequestsWhileOneWaitsForApproval()
    {
        _harness.Mode = MCPSecurityMode.Strict;
        var requested = new List<Guid>();
        TaskScheduler? routerScheduler = null;
        _harness.Approvals.ApprovalRequested += request =>
        {
            routerScheduler = TaskScheduler.Current;
            lock (requested) requested.Add(request.Id);
        };
        var sessionId = _harness.Sessions.OpenSession(_harness.Store.ProfileNamed("local-main")!, focusTab: false, forceNew: false);
        var port = Start();

        var waiting = HTTPWire.ExchangeAsync(port, HTTPWire.Post(port,
            ToolCall("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["text"] = "ls", ["key"] = "enter" })));
        await Eventually(() =>
        {
            lock (requested) return requested.Count == 1;
        }, "the approval request");

        Assert.Same(_mainActor.ExclusiveScheduler, routerScheduler);

        var ping = await HTTPWire.ExchangeAsync(port, HTTPWire.Post(port, Ping));
        Assert.Equal("""{"id":1,"jsonrpc":"2.0","result":{}}""", HTTPWire.Body(ping));
        Assert.False(waiting.IsCompleted);

        await Task.Delay(1000, TestContext.Current.CancellationToken);
        await OnMainActor(() => _harness.Approvals.ApproveOnce(requested[0]));
        var answer = await waiting;

        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(answer));
        Assert.Equal(false, (bool?)JsonNode.Parse(HTTPWire.Body(answer))!["result"]!["isError"]);
    }

    [Fact]
    public async Task AnswersARequestAlreadyWithTheRouterWhenStoppedAndSaysWhenItIsWritten()
    {
        _harness.Mode = MCPSecurityMode.Strict;
        var requested = new List<Guid>();
        _harness.Approvals.ApprovalRequested += request =>
        {
            lock (requested) requested.Add(request.Id);
        };
        var sessionId = _harness.Sessions.OpenSession(_harness.Store.ProfileNamed("local-main")!, focusTab: false, forceNew: false);
        Assert.True(_server.WhenConnectionsClosed().IsCompleted);
        var port = Start();
        var waiting = HTTPWire.ExchangeAsync(port, HTTPWire.Post(port,
            ToolCall("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["text"] = "ls", ["key"] = "enter" })));
        await Eventually(() =>
        {
            lock (requested) return requested.Count == 1;
        }, "the approval request");

        _server.Stop();
        // The connection being answered stays open, and is waited for, until its answer is written.
        var closed = _server.WhenConnectionsClosed();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(closed.IsCompleted);
        await OnMainActor(() => _harness.Approvals.ApproveOnce(requested[0]));
        await closed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await waiting));
        Assert.True(_server.WhenConnectionsClosed().IsCompleted);
        var restarted = Start();
        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(await HTTPWire.ExchangeAsync(restarted, Health(restarted))));
    }

    [Fact]
    public async Task CreatesOneTerminalWhenTheSameNameArrivesAtOnce()
    {
        _harness.Mode = MCPSecurityMode.AutoApprove;
        var port = Start();
        var group = _harness.Store.Groups[0].Name;
        var call = ToolCall("create_terminal",
            new JSONObject { ["unique_name"] = "twin", ["group"] = group, ["kind"] = "local", ["open_now"] = false });

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => HTTPWire.ExchangeAsync(port, HTTPWire.Post(port, call)))));

        var errors = answers.Select(answer => (bool?)JsonNode.Parse(HTTPWire.Body(answer))!["result"]!["isError"]).ToList();
        Assert.Equal(1, errors.Count(isError => isError == false));
        Assert.Equal(7, errors.Count(isError => isError == true));
        var reloaded = new WorkspaceStore(_harness.StorePath, seedDefaultsIfEmpty: false);
        Assert.Single(reloaded.Profiles, profile => profile.UniqueName == "twin");
    }

    [Fact]
    public async Task WorksWithHttpClient()
    {
        var port = Start();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        async Task<HttpResponseMessage> Post(string body, string? sessionId = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/mcp") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            if (sessionId is not null) request.Headers.Add("Mcp-Session-Id", sessionId);
            return await client.SendAsync(request, TestContext.Current.CancellationToken);
        }

        using var initialized = await Post("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.Equal(HttpStatusCode.OK, initialized.StatusCode);
        var sessionId = Assert.Single(initialized.Headers.GetValues("Mcp-Session-Id"));
        Assert.Matches("^[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$", sessionId);
        var result = JsonNode.Parse(await initialized.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["result"]!;
        Assert.Equal(MCPConstants.ProtocolVersion, (string?)result["protocolVersion"]);

        using var tools = await Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", sessionId);
        Assert.Equal(sessionId, Assert.Single(tools.Headers.GetValues("Mcp-Session-Id")));
        Assert.NotEmpty(JsonNode.Parse(await tools.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["result"]!["tools"]!.AsArray());

        using var notified = await Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", sessionId);
        Assert.Equal(HttpStatusCode.Accepted, notified.StatusCode);

        using var health = await client.GetAsync($"http://127.0.0.1:{port}/health", TestContext.Current.CancellationToken);
        Assert.Equal("""{"status":"ok","server":"zdmcpterm"}""", await health.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>The raw requests of the macOS <c>SecurityHardeningTests</c>.</summary>
    [Fact]
    public async Task RefusesBadLengthsRebindingCrossOriginPostsAndAnEmptyToken()
    {
        _server.UpdateAuth("", requireAuthToken: false);
        var port = Start();

        Assert.StartsWith("HTTP/1.1 400", HTTPWire.Status(await HTTPWire.ExchangeAsync(port,
            Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: -5\r\n\r\n"))));
        Assert.StartsWith("HTTP/1.1 403", HTTPWire.Status(await HTTPWire.ExchangeAsync(port,
            Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: attacker.evil.com:{port}\r\nContent-Length: 2\r\n\r\n{{}}"))));
        Assert.StartsWith("HTTP/1.1 403", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, Encoding.ASCII.GetBytes(
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: https://evil.example\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\n{{}}"))));

        _server.UpdateAuth("", requireAuthToken: true);
        Assert.StartsWith("HTTP/1.1 401", HTTPWire.Status(await HTTPWire.ExchangeAsync(port, HTTPWire.Post(port, Ping, token: ""))));
    }

    /// <summary>A router call that throws is answered as a JSON-RPC internal error, and the server goes on.</summary>
    [Fact]
    public async Task AnswersARouterExceptionAsAnInternalError()
    {
        using var harness = new RouterHarness(new FailingSessionManager());
        using var server = new MCPHTTPServer(harness.Router, Token);
        server.Start(0);
        var port = server.BoundPort;

        var answer = await HTTPWire.ExchangeAsync(port, HTTPWire.Post(port, ToolCall("list_terminals", new JSONObject(), id: 7)));

        Assert.Equal("HTTP/1.1 200 OK", HTTPWire.Status(answer));
        Assert.Equal("""{"error":{"code":-32603,"message":"Internal error: session manager failed"},"id":7,"jsonrpc":"2.0"}""",
            HTTPWire.Body(answer));
        Assert.Equal("""{"id":1,"jsonrpc":"2.0","result":{}}""", HTTPWire.Body(await HTTPWire.ExchangeAsync(port, HTTPWire.Post(port, Ping))));
    }

    private sealed class FailingSessionManager : ITerminalSessionManager
    {
        private static InvalidOperationException Failure() => new("session manager failed");

        public TerminalRuntimeInfo RuntimeInfo(Guid profileId) => throw Failure();
        public IReadOnlyList<LiveSessionSummary> LiveSessions(Guid profileId) => throw Failure();
        public IReadOnlyList<LiveSessionSummary> AllLiveSessions() => throw Failure();
        public LiveSessionSummary? LiveSession(Guid sessionId) => throw Failure();
        public Guid OpenSession(TerminalProfile profile, bool focusTab, bool forceNew) => throw Failure();

        public Task<SessionReconnectResult> ReconnectSessionAsync(Guid? sessionId, TerminalProfile profile, bool focusTab, bool force,
            bool waitUntilConnected, double initialDelaySeconds, double timeoutSeconds, double retryIntervalSeconds) => throw Failure();

        public void CloseSession(Guid sessionId) => throw Failure();
        public void CloseSessions(Guid profileId) => throw Failure();
        public void SendInput(Guid sessionId, byte[] data) => throw Failure();

        public Task<CommandRunResult> RunCommandAsync(Guid sessionId, CommandRunRequest request) => throw Failure();
        public TerminalActivity Activity(Guid sessionId) => throw Failure();

        public TerminalScreenSnapshot ReadScreen(Guid sessionId, int maxLines, bool includeANSI) => throw Failure();
        public OutputReadResult ReadOutput(Guid sessionId, ulong sinceSeq, bool stripANSI) => throw Failure();
    }
}
