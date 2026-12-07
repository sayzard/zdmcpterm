using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The window's MCP part: the server with its token beside the workspace, and the approval queues' events brought to
/// the UI thread, with real <c>cmd.exe</c> consoles and HTTP clients on a stand-in UI thread. The macOS
/// <c>AppCoordinator</c> has no tests; these pin what its code does, and the Windows-only paths (a token file that
/// cannot be read, closing with clients still waiting). Windows only.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class MCPCoordinatorTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly TestUIThread _ui = new();
    private readonly TempDirectory _temp = new();

    public MCPCoordinatorTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _ui.Dispose();
        _temp.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    /// <summary>A coordinator pair over a new workspace, and what the MCP part told the window, with the thread it
    /// told it on.</summary>
    private sealed class Rig(AppCoordinator app, MCPCoordinator mcp)
    {
        public AppCoordinator App => app;

        public MCPCoordinator Mcp => mcp;

        public int UIThreadId { get; } = Environment.CurrentManagedThreadId;

        public int ChangedCount { get; set; }

        public int AttentionCount { get; set; }

        public List<int> EventThreads { get; } = [];

        public string Endpoint => $"http://127.0.0.1:{mcp.Server.BoundPort}/mcp";
    }

    /// <summary>Runs a test body on the UI thread; the window's closing order disposes the MCP part first.</summary>
    private Task OnUIThread(Func<Rig, Task> body, ushort port = 0) => _ui.RunAsync(async () =>
    {
        var store = new WorkspaceStore(_temp.NewStorePath(), seedDefaultsIfEmpty: true);
        using var sessions = new SessionManager(SynchronizationContext.Current!);
        using var app = new AppCoordinator(store, sessions);
        using var mcp = new MCPCoordinator(app, port);
        var rig = new Rig(app, mcp);
        mcp.Changed += () =>
        {
            rig.ChangedCount++;
            rig.EventThreads.Add(Environment.CurrentManagedThreadId);
        };
        mcp.AttentionRequested += () =>
        {
            rig.AttentionCount++;
            rig.EventThreads.Add(Environment.CurrentManagedThreadId);
        };
        await body(rig);
    });

    private static async Task<TerminalSessionController> OpenCmd(Rig rig, string name, MCPAccessLevel access = MCPAccessLevel.InheritPolicy)
    {
        var store = rig.App.Store;
        var profile = store.CreateProfile(name, store.FindOrCreateGroup("Local").Id, TerminalKind.Local, localShell: Cmd);
        if (access != MCPAccessLevel.InheritPolicy) store.UpdateProfile(profile with { McpAccess = access });
        rig.App.OpenProfileInTab(store.ProfileById(profile.Id)!);
        var controller = Assert.Single(rig.App.Sessions.Controllers(profile.Id));
        await Until(() => controller.Status is TerminalSessionStatus.Running, "the console to start");
        return controller;
    }

    private static async Task Until(Func<bool> done, string what, double seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private static HttpClient Client() => new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(90) };

    private static HttpRequestMessage ToolCall(string endpoint, string? token, string name, JSONObject arguments)
    {
        var payload = new JSONObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JSONObject { ["name"] = name, ["arguments"] = arguments },
        };
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new JSONValue.Object(payload).ToJson())),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>A <c>tools/call</c> as a client makes it; the endpoint and token are taken when it is made.</summary>
    private static Task<(bool IsError, string Text)> Call(Rig rig, string name, JSONObject arguments) =>
        Call(rig.Endpoint, rig.Mcp.Auth!.Token, name, arguments);

    private static async Task<(bool IsError, string Text)> Call(string endpoint, string token, string name, JSONObject arguments)
    {
        using var client = Client();
        using var request = ToolCall(endpoint, token, name, arguments);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["result"]!;
        return ((bool?)result["isError"] ?? false, (string?)result["content"]?[0]?["text"] ?? "");
    }

    [Fact]
    public async Task StartingListensWithTheTokenBesideTheWorkspace()
    {
        RequireWindows();
        await OnUIThread(async rig =>
        {
            var mcp = rig.Mcp;
            Assert.IsType<MCPHTTPServerState.Stopped>(mcp.State);
            mcp.Start();

            var running = Assert.IsType<MCPHTTPServerState.Running>(mcp.State);
            Assert.NotEqual(0, running.Port);
            Assert.Equal(Path.Combine(Path.GetDirectoryName(rig.App.Store.StoragePath)!, "mcp-auth.json"), mcp.AuthPath);
            Assert.Equal(mcp.Auth!.Token, MCPAuthStore.Load(mcp.AuthPath)!.Token);
            Assert.True(rig.ChangedCount > 0);

            using (var client = Client())
            using (var anonymous = ToolCall(rig.Endpoint, token: null, "list_terminals", new JSONObject()))
            using (var refused = await client.SendAsync(anonymous, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            }
            Assert.False((await Call(rig, "list_terminals", new JSONObject())).IsError);

            var endpoint = rig.Endpoint;
            var token = mcp.Auth.Token;
            mcp.Stop();
            Assert.IsType<MCPHTTPServerState.Stopped>(mcp.State);
            using (var client = Client())
            using (var late = ToolCall(endpoint, token, "list_terminals", new JSONObject()))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(late, TestContext.Current.CancellationToken));
            }

            // A restart keeps the saved token, and the server's own events, posted before, do not undo it.
            mcp.Restart();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.IsType<MCPHTTPServerState.Running>(mcp.State);
            Assert.Equal(token, mcp.Auth.Token);
            Assert.False((await Call(rig, "list_terminals", new JSONObject())).IsError);
            Assert.All(rig.EventThreads, thread => Assert.Equal(rig.UIThreadId, thread));
        });
    }

    [Fact]
    public async Task APortTakenByAnotherProgramShowsAsFailed()
    {
        RequireWindows();
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        other.Listen(1);
        var taken = (ushort)((IPEndPoint)other.LocalEndPoint!).Port;

        await OnUIThread(async rig =>
        {
            rig.Mcp.Start();
            Assert.IsType<MCPHTTPServerState.Failed>(rig.Mcp.State);
            Assert.NotNull(rig.Mcp.Auth);
            Assert.Null(rig.App.AlertMessage);

            other.Dispose();
            rig.Mcp.Start();
            Assert.Equal(new MCPHTTPServerState.Running(taken), rig.Mcp.State);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.Equal(new MCPHTTPServerState.Running(taken), rig.Mcp.State);
        }, port: taken);
    }

    [Fact]
    public async Task ATokenFileThatCannotBeReadKeepsTheServerOffWithAnAlert()
    {
        RequireWindows();
        await OnUIThread(async rig =>
        {
            var mcp = rig.Mcp;
            mcp.Start();
            var saved = File.ReadAllBytes(mcp.AuthPath);
            mcp.Stop();

            using (new FileStream(mcp.AuthPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                mcp.Start();
                Assert.IsType<MCPHTTPServerState.Failed>(mcp.State);
                Assert.Null(mcp.Auth);
                Assert.Equal(0, mcp.Server.BoundPort);
                Assert.Contains(mcp.AuthPath, rig.App.AlertMessage);
                // The server's own Stopped event, posted by the start that failed, does not hide the failure.
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.IsType<MCPHTTPServerState.Failed>(mcp.State);
            }

            // The clients' token is still the one saved, once the file can be read again.
            Assert.Equal(saved, File.ReadAllBytes(mcp.AuthPath));
            rig.App.DismissAlert();
            mcp.Start();
            Assert.IsType<MCPHTTPServerState.Running>(mcp.State);
            Assert.False((await Call(rig, "list_terminals", new JSONObject())).IsError);
        });
    }

    [Fact]
    public async Task AWaitingRequestMarksItsTerminalUntilTheUserAnswers()
    {
        RequireWindows();
        await OnUIThread(async rig =>
        {
            var mcp = rig.Mcp;
            mcp.UpdateSecurityPolicy(rig.App.Store.SecurityPolicy with { Mode = MCPSecurityMode.Strict });
            mcp.Start();
            var controller = await OpenCmd(rig, "approver");
            rig.ChangedCount = 0;

            var run = Call(rig, "run_command", new JSONObject
            {
                ["session_id"] = controller.SessionId.ToString(),
                ["command"] = "echo APPROVED_RUN",
                ["timeout_seconds"] = 10,
            });
            await Until(() => mcp.PendingCount == 1, "the request to wait");
            await Until(() => controller.Status is TerminalSessionStatus.AwaitingApproval, "the terminal to show it waits");
            Assert.Equal(1, rig.AttentionCount);
            Assert.True(rig.ChangedCount > 0);

            var request = Assert.Single(mcp.Approvals.PendingRequests);
            mcp.ApproveAlways(request);
            var (isError, text) = await run;
            Assert.False(isError, text);
            Assert.Contains("APPROVED_RUN", text);
            Assert.Equal(MCPAccessLevel.AutoApprove, rig.App.Store.ProfileById(request.TargetTerminalId!.Value)!.McpAccess);
            await Until(() => controller.Status is TerminalSessionStatus.Running, "the mark to go");
            Assert.Equal(0, mcp.PendingCount);
            Assert.All(rig.EventThreads, thread => Assert.Equal(rig.UIThreadId, thread));
        });
    }

    [Fact]
    public async Task ARequestThatTimesOutIsTakenBackOnTheUIThread()
    {
        RequireWindows();
        await OnUIThread(async rig =>
        {
            var mcp = rig.Mcp;
            mcp.UpdateSecurityPolicy(rig.App.Store.SecurityPolicy with { ApprovalTimeoutSeconds = 1 });
            mcp.Start();
            var controller = await OpenCmd(rig, "waiter");

            var ask = Call(rig, "request_terminal_approval", new JSONObject { ["unique_name"] = "waiter" });
            await Until(() => controller.Status is TerminalSessionStatus.AwaitingApproval, "the terminal to show it waits");

            // The queue's timer answers on its own thread.
            var (isError, text) = await ask;
            Assert.True(isError);
            Assert.Equal(L10n.Tr("router.pre_term.timeout_err", "waiter", 1), text);
            await Until(() => controller.Status is TerminalSessionStatus.Running, "the mark to go");
            Assert.Equal(0, mcp.PendingCount);
            Assert.All(rig.EventThreads, thread => Assert.Equal(rig.UIThreadId, thread));
        });
    }

    [Fact]
    public async Task ClosingAnswersEveryClientStillWaiting()
    {
        RequireWindows();
        await OnUIThread(async rig =>
        {
            var mcp = rig.Mcp;
            mcp.UpdateSecurityPolicy(rig.App.Store.SecurityPolicy with { Mode = MCPSecurityMode.Strict });
            mcp.Start();
            var controller = await OpenCmd(rig, "closing");
            mcp.SpecialKeys.Update(1, "sudo", "not-a-real-secret", appendEnter: true);

            var endpoint = rig.Endpoint;
            var token = mcp.Auth!.Token;
            // The clients run off this thread, which stops below as the app's does once its window is gone.
            var calls = new[]
            {
                Task.Run(() => Call(endpoint, token, "run_command", new JSONObject { ["session_id"] = controller.SessionId.ToString(), ["command"] = "echo SHOULD_NOT_RUN" })),
                Task.Run(() => Call(endpoint, token, "request_terminal_approval", new JSONObject { ["unique_name"] = "closing" })),
                Task.Run(() => Call(endpoint, token, "request_special_key_approval", new JSONObject { ["slot"] = 1, ["unique_name"] = "closing" })),
            };
            await Until(() => mcp.PendingCount == 3, "the three requests to wait");

            mcp.Dispose();
            await mcp.WhenClientsAnswered().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            // This thread runs nothing more while the clients read: their answers must not need it any longer.
            var all = Task.WhenAll(calls);
            Assert.True(SpinWait.SpinUntil(() => all.IsCompleted, TimeSpan.FromSeconds(10)), "an answer was still waiting for the UI thread");
            var answers = await all;
            Assert.All(answers, answer =>
            {
                Assert.True(answer.IsError);
                Assert.Equal("USER_REJECTED: The request was cancelled because zdmcpterm is closing.", answer.Text);
            });
            Assert.DoesNotContain("SHOULD_NOT_RUN", controller.OutputBuffer.Read(0, stripANSI: true).Text);
            Assert.Equal(0, mcp.PendingCount);
            using (var client = Client())
            using (var late = ToolCall(endpoint, token, "list_terminals", new JSONObject()))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(late, TestContext.Current.CancellationToken));
            }
            Assert.Throws<ObjectDisposedException>(mcp.Start);
        });
    }
}
