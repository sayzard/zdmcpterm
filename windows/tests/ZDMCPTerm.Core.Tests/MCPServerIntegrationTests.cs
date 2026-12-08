using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of the macOS <c>MCPServerIntegrationTests</c> with real <c>cmd.exe</c> sessions in a pseudoconsole, so
/// Windows only, run against each session manager. Commands get 10 seconds where macOS gives 3, for a console starting
/// on a loaded machine; <c>/bin/sh</c> lines are written for cmd.
/// </summary>
[SupportedOSPlatform("windows")]
public abstract class MCPServerIntegrationScenarios : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly RouterHarness _harness;

    private protected MCPServerIntegrationScenarios(RouterHarness harness)
    {
        L10n.SetLanguage(AppLanguage.English);
        _harness = harness;
    }

    public void Dispose()
    {
        DisposeHarness(_harness);
        L10n.SetLanguage(_previousLanguage);
        GC.SuppressFinalize(this);
    }

    /// <summary>Runs a test body where the manager's calls belong.</summary>
    private protected abstract Task OnSessionThread(Func<Task> body);

    /// <summary>Where the HTTP server runs router calls; <c>null</c> for its own.</summary>
    private protected abstract TaskScheduler? RouterScheduler();

    /// <summary>The user renaming a tab.</summary>
    private protected abstract void SetCustomTitle(string? title, Guid sessionId);

    private protected abstract void DisposeHarness(RouterHarness harness);

    private async Task Run(Func<Task> body)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");
        await OnSessionThread(body);
    }

    private protected RouterHarness Harness => _harness;

    private Task<ToolCallResult> Call(string name, JSONObject arguments) => _harness.CallAsync(name, arguments);

    [Fact]
    public Task FullStreamableHTTPFlowWithAuthAndRealConsole() => Run(async () =>
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var rejecting = true;
        _harness.Approvals.ApprovalRequested += request =>
        {
            if (rejecting) _harness.Approvals.Reject(request.Id, "Blocked in integration test");
            else _harness.Approvals.ApproveOnce(request.Id);
        };
        var token = $"test-secret-token-{Guid.NewGuid()}";
        using var server = new MCPHTTPServer(_harness.Router, token, requireAuthToken: true, RouterScheduler());
        server.Start(0);
        var endpoint = $"http://127.0.0.1:{server.BoundPort}/mcp";
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        async Task<HttpResponseMessage> Send(JSONObject payload, bool authorized = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new JSONValue.Object(payload).ToJson())),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (authorized) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request, TestContext.Current.CancellationToken);
        }

        async Task<JsonNode> Rpc(int id, string method, JSONObject? parameters = null)
        {
            var payload = new JSONObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) payload["params"] = parameters;
            using var response = await Send(payload);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["result"]!;
        }

        Task<JsonNode> Tool(int id, string name, JSONObject arguments) =>
            Rpc(id, "tools/call", new JSONObject { ["name"] = name, ["arguments"] = arguments });

        static string TextOf(JsonNode result) => (string?)result["content"]?[0]?["text"] ?? "";

        // 1. Unauthorized request rejected with 401
        using (var unauthorized = await Send(new JSONObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "ping" }, authorized: false))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }

        // 2. initialize
        var initPayload = new JSONObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JSONObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JSONObject(),
                ["clientInfo"] = new JSONObject { ["name"] = "test", ["version"] = "1.0" },
            },
        };
        using (var initialized = await Send(initPayload))
        {
            Assert.Equal(HttpStatusCode.OK, initialized.StatusCode);
            Assert.True(initialized.Headers.Contains("Mcp-Session-Id"));
            var body = JsonNode.Parse(await initialized.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
            Assert.Equal("zdmcpterm", (string?)body["result"]!["serverInfo"]!["name"]);
        }

        // 3. tools/list -> all 21 tools
        var tools = (await Rpc(2, "tools/list"))["tools"]!.AsArray().Select(tool => (string?)tool!["name"]).ToList();
        Assert.Equal(21, tools.Count);
        foreach (var name in new[]
                 {
                     "read_focused_terminal", "reconnect_terminal", "list_special_keys", "send_special_key", "request_terminal_approval",
                     "request_special_key_approval", "list_terminal_snapshots", "export_terminals", "import_terminals", "reset_terminals",
                 })
        {
            Assert.Contains(name, tools);
        }

        // 4. create_terminal -> a real cmd.exe console
        var created = await Tool(3, "create_terminal", new JSONObject
        {
            ["unique_name"] = "mcp-runner", ["group"] = "Automation", ["kind"] = "local", ["shell"] = TestSessions.Shell, ["open_now"] = true,
        });
        Assert.Equal(false, (bool?)created["isError"]);
        var profile = _harness.Store.ProfileNamed("mcp-runner")!;
        var terminalId = SwiftText.UuidString(profile.Id);

        var duplicate = await Tool(4, "create_terminal", new JSONObject { ["unique_name"] = "MCP-RUNNER", ["group"] = "Automation", ["kind"] = "local" });
        Assert.Equal(true, (bool?)duplicate["isError"]);

        // 5. run_command by terminal_id alone
        var run = await Tool(5, "run_command", new JSONObject
        {
            ["terminal_id"] = terminalId, ["command"] = "echo HELLO_FROM_MCP_INTEGRATION", ["timeout_seconds"] = 10,
        });
        Assert.Equal(false, (bool?)run["isError"]);
        Assert.Contains("HELLO_FROM_MCP_INTEGRATION", TextOf(run));
        Assert.Contains(terminalId, TextOf(run));

        // 6. read_terminal_screen by #short_id
        var screen = await Tool(6, "read_terminal_screen", new JSONObject { ["terminal_id"] = $"#{profile.ShortId}", ["lines"] = 50 });
        Assert.Contains("HELLO_FROM_MCP_INTEGRATION", TextOf(screen));

        // 7. A dangerous command asks first; rejected
        var danger = await Tool(7, "run_command", new JSONObject { ["unique_name"] = "mcp-runner", ["command"] = @"rd /s /q C:\zdmcpterm-nonexistent" });
        Assert.Equal(true, (bool?)danger["isError"]);
        Assert.Contains("USER_REJECTED", TextOf(danger));

        // 8. broadcast_to_group across two consoles, approved
        var second = await Tool(8, "create_terminal", new JSONObject
        {
            ["unique_name"] = "mcp-runner-2", ["group"] = "Automation", ["kind"] = "local", ["shell"] = TestSessions.Shell, ["open_now"] = true,
        });
        Assert.Equal(false, (bool?)second["isError"]);
        rejecting = false;
        var broadcast = await Tool(9, "broadcast_to_group", new JSONObject { ["group"] = "Automation", ["command"] = "echo BROADCAST_OK_99" });
        Assert.Equal(false, (bool?)broadcast["isError"]);
        var clock = Stopwatch.StartNew();
        string screen2;
        do
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            screen2 = TextOf(await Tool(10, "read_terminal_screen", new JSONObject { ["unique_name"] = "mcp-runner-2", ["lines"] = 50 }));
        }
        while (!screen2.Contains("BROADCAST_OK_99", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Contains("BROADCAST_OK_99", screen2);

        // 9. close_terminal ends both consoles
        Assert.Equal(false, (bool?)(await Tool(11, "close_terminal", new JSONObject { ["unique_name"] = "mcp-runner" }))["isError"]);
        Assert.Equal(false, (bool?)(await Tool(12, "close_terminal", new JSONObject { ["unique_name"] = "mcp-runner-2" }))["isError"]);
    });

    [Fact]
    public Task ListTerminalsReportsRenamedTabTitles() => Run(async () =>
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var create = await Call("create_terminal", new JSONObject
        {
            ["unique_name"] = "titled-host", ["group"] = "TitleTest", ["kind"] = "local", ["shell"] = TestSessions.Shell, ["open_now"] = true,
        });
        Assert.False(create.IsError, create.Text);
        var session1 = (string)create.Json!["session_id"]!;
        var open2 = await Call("open_terminal", new JSONObject { ["unique_name"] = "titled-host", ["new_session"] = true });
        Assert.False(open2.IsError, open2.Text);
        var session2 = (string)open2.Json!["session_id"]!;

        // The user renames the second tab.
        SetCustomTitle("  log tail  ", Guid.Parse(session2));
        var items = (await Call("list_terminals", new JSONObject { ["group"] = "TitleTest" })).Json!["terminals"]!.AsArray();
        var first = items.Single(item => (string?)item!["session_id"] == session1)!;
        var renamed = items.Single(item => (string?)item!["session_id"] == session2)!;
        Assert.Equal("titled-host", (string?)first["title"]);
        Assert.Null(first["custom_title"]);
        Assert.Equal("log tail", (string?)renamed["title"]);
        Assert.Equal("log tail", (string?)renamed["custom_title"]);

        // Ambiguity errors name each pane by its tab title.
        var ambiguous = await Call("run_command", new JSONObject { ["unique_name"] = "titled-host", ["command"] = "echo SHOULD_NOT_RUN" });
        Assert.True(ambiguous.IsError);
        Assert.Contains("\"log tail\"", ambiguous.Text);
        Assert.Contains("\"titled-host\"", ambiguous.Text);

        // Clearing the title restores the default name.
        SetCustomTitle("", Guid.Parse(session2));
        var relisted = (await Call("list_terminals", new JSONObject { ["group"] = "TitleTest" })).Json!["terminals"]!.AsArray()
            .Single(item => (string?)item!["session_id"] == session2)!;
        Assert.Equal("titled-host #2", (string?)relisted["title"]);
        Assert.Null(relisted["custom_title"]);

        _harness.Sessions.CloseSessions(_harness.Store.ProfileNamed("titled-host")!.Id);
    });

    [Fact]
    public Task MultipleSplitSessionsForSameProfileRouteStrictlyBySessionId() => Run(async () =>
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var create = await Call("create_terminal", new JSONObject
        {
            ["unique_name"] = "shared-host", ["group"] = "SplitTest", ["kind"] = "local", ["shell"] = TestSessions.Shell, ["open_now"] = true,
        });
        Assert.False(create.IsError, create.Text);
        var session1 = (string)create.Json!["session_id"]!;
        var short1 = (string)create.Json!["short_id"]!;

        var open2 = await Call("open_terminal", new JSONObject { ["unique_name"] = "shared-host", ["new_session"] = true });
        Assert.False(open2.IsError, open2.Text);
        var session2 = (string)open2.Json!["session_id"]!;
        var short2 = (string)open2.Json!["short_id"]!;
        Assert.NotEqual(session1, session2);
        Assert.Equal(2, (int?)open2.Json!["session_index"]);

        var items = (await Call("list_terminals", new JSONObject { ["group"] = "SplitTest" })).Json!["terminals"]!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Equal(new HashSet<string?> { session1, session2 }, items.Select(item => (string?)item!["session_id"]).ToHashSet());
        Assert.Equal(new HashSet<int?> { 1, 2 }, items.Select(item => (int?)item!["session_index"]).ToHashSet());

        var ambiguous = await Call("run_command", new JSONObject { ["unique_name"] = "shared-host", ["command"] = "echo SHOULD_NOT_MIX" });
        Assert.True(ambiguous.IsError);
        Assert.Contains(session1, ambiguous.Text);
        Assert.Contains(session2, ambiguous.Text);

        var run1 = await Call("run_command", new JSONObject { ["session_id"] = session1, ["command"] = "echo PANE_ONE_ONLY", ["timeout_seconds"] = 10 });
        Assert.False(run1.IsError, run1.Text);
        Assert.Contains("PANE_ONE_ONLY", run1.Text);
        var run2 = await Call("run_command", new JSONObject { ["terminal_id"] = $"#{short2}", ["command"] = "echo PANE_TWO_ONLY", ["timeout_seconds"] = 10 });
        Assert.False(run2.IsError, run2.Text);
        Assert.Contains("PANE_TWO_ONLY", run2.Text);

        var screen1 = await Call("read_terminal_screen", new JSONObject { ["session_id"] = $"#{short1}", ["lines"] = 50 });
        var screen2 = await Call("read_terminal_screen", new JSONObject { ["session_id"] = session2, ["lines"] = 50 });
        Assert.Contains("PANE_ONE_ONLY", screen1.Text);
        Assert.DoesNotContain("PANE_TWO_ONLY", screen1.Text);
        Assert.Contains("PANE_TWO_ONLY", screen2.Text);
        Assert.DoesNotContain("PANE_ONE_ONLY", screen2.Text);

        Assert.False((await Call("close_terminal", new JSONObject { ["session_id"] = session1 })).IsError);
        var remaining = (await Call("list_terminals", new JSONObject { ["group"] = "SplitTest" })).Json!["terminals"]!.AsArray();
        var left = Assert.Single(remaining)!;
        Assert.Equal(session2, (string?)left["session_id"]);
        Assert.Equal("running", (string?)left["status"]);

        await Call("close_terminal", new JSONObject { ["session_id"] = session2 });
    });

    [Fact]
    public Task DisconnectDetectionAndInPlaceReconnectAcrossSimulatedReboot() => Run(async () =>
    {
        _harness.Mode = MCPSecurityMode.AutoApprove;
        var create = await Call("create_terminal", new JSONObject
        {
            ["unique_name"] = "reboot-box", ["group"] = "InstallTest", ["kind"] = "local", ["shell"] = TestSessions.Shell, ["open_now"] = true,
        });
        Assert.False(create.IsError, create.Text);
        var sessionId = (string)create.Json!["session_id"]!;

        // A remote reboot ends the shell with exit code 255.
        var reboot = await Call("run_command", new JSONObject
        {
            ["session_id"] = sessionId, ["command"] = "echo REBOOTING_NOW & exit 255", ["timeout_seconds"] = 10,
        });
        Assert.False(reboot.IsError, reboot.Text);
        Assert.Equal("disconnected", (string?)reboot.Json!["status"]);
        Assert.Equal(true, (bool?)reboot.Json!["disconnected"]);
        Assert.Equal(false, (bool?)reboot.Json!["connected"]);
        Assert.Equal(255, (int?)reboot.Json!["exit_code"]);
        Assert.Contains("reconnect_terminal", (string?)reboot.Json!["hint"] ?? "");

        var screen = await Call("read_terminal_screen", new JSONObject { ["session_id"] = sessionId });
        Assert.False(screen.IsError);
        Assert.Equal(true, (bool?)screen.Json!["disconnected"]);
        Assert.Equal(255, (int?)screen.Json!["exit_code"]);
        var output = await Call("read_terminal_output", new JSONObject { ["session_id"] = sessionId, ["since_seq"] = 0 });
        Assert.False(output.IsError);
        Assert.Equal(true, (bool?)output.Json!["disconnected"]);
        Assert.Equal(255, (int?)output.Json!["exit_code"]);
        var listed = Assert.Single((await Call("list_terminals", new JSONObject { ["group"] = "InstallTest" })).Json!["terminals"]!.AsArray())!;
        Assert.Equal("disconnected", (string?)listed["status"]);
        Assert.Equal(true, (bool?)listed["disconnected"]);
        Assert.Equal(255, (int?)listed["exit_code"]);

        var blockedRun = await Call("run_command", new JSONObject { ["session_id"] = sessionId, ["command"] = "ver" });
        Assert.True(blockedRun.IsError);
        Assert.Contains("SESSION_DISCONNECTED", blockedRun.Text);
        Assert.Contains("reconnect_terminal", blockedRun.Text);
        var blockedSend = await Call("send_input", new JSONObject { ["session_id"] = sessionId, ["text"] = "dir\n" });
        Assert.True(blockedSend.IsError);
        Assert.Contains("SESSION_DISCONNECTED", blockedSend.Text);

        // reconnect_terminal reconnects in place, keeping the session id.
        var reconnected = await Call("reconnect_terminal", new JSONObject
        {
            ["session_id"] = sessionId, ["wait_until_connected"] = true, ["timeout_seconds"] = 10,
        });
        Assert.False(reconnected.IsError, reconnected.Text);
        Assert.Equal(true, (bool?)reconnected.Json!["reconnected"]);
        Assert.Equal(true, (bool?)reconnected.Json!["connected"]);
        Assert.Equal("running", (string?)reconnected.Json!["status"]);
        Assert.Equal(sessionId, (string?)reconnected.Json!["session_id"]);
        Assert.Equal(1, (int?)reconnected.Json!["attempts"]);

        var already = await Call("reconnect_terminal", new JSONObject { ["session_id"] = sessionId });
        Assert.False(already.IsError);
        Assert.Equal(true, (bool?)already.Json!["already_connected"]);
        Assert.Equal(true, (bool?)already.Json!["connected"]);

        var after = await Call("run_command", new JSONObject
        {
            ["session_id"] = sessionId, ["command"] = "echo POST_REBOOT_INSTALL_OK", ["timeout_seconds"] = 10,
        });
        Assert.False(after.IsError, after.Text);
        Assert.Equal(false, (bool?)after.Json!["disconnected"]);
        Assert.Equal("running", (string?)after.Json!["status"]);
        Assert.Contains("POST_REBOOT_INSTALL_OK", after.Text);

        await Call("close_terminal", new JSONObject { ["session_id"] = sessionId });
    });
}

/// <summary>The scenarios with the CLI's manager, which takes calls from any thread.</summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class MCPServerIntegrationTests() : MCPServerIntegrationScenarios(
    new RouterHarness(OperatingSystem.IsWindows() ? new HeadlessSessionManager() : new EchoSessionManager()))
{
    private protected override Task OnSessionThread(Func<Task> body) => body();

    private protected override TaskScheduler? RouterScheduler() => null;

    private protected override void SetCustomTitle(string? title, Guid sessionId) =>
        ((HeadlessSessionManager)Harness.Sessions).SetCustomTitle(title, sessionId);

    private protected override void DisposeHarness(RouterHarness harness) => harness.Dispose();
}

/// <summary>
/// The scenarios with the app's manager on a UI thread, the router and the HTTP server's calls posted to it, as in
/// the app: any call that leaves the thread fails the test. The app's coordinator is attached, so the scenarios also
/// run with its tab bookkeeping answering the manager's callbacks.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class SessionManagerMCPTests : MCPServerIntegrationScenarios
{
    private readonly TestUIThread _ui;
    private readonly AppCoordinator? _coordinator;

    public SessionManagerMCPTests()
        : this(new TestUIThread())
    {
    }

    private SessionManagerMCPTests(TestUIThread ui)
        : base(HarnessOn(ui))
    {
        _ui = ui;
        if (OperatingSystem.IsWindows())
        {
            AppCoordinator? coordinator = null;
            _ui.Invoke(() => coordinator = new AppCoordinator(Harness.Store, (SessionManager)Harness.Sessions));
            _coordinator = coordinator;
        }
    }

    private protected override Task OnSessionThread(Func<Task> body) => _ui.RunAsync(body);

    private protected override TaskScheduler? RouterScheduler() => TaskScheduler.FromCurrentSynchronizationContext();

    private protected override void SetCustomTitle(string? title, Guid sessionId) =>
        ((SessionManager)Harness.Sessions).SetCustomTitle(title, sessionId);

    private protected override void DisposeHarness(RouterHarness harness)
    {
        try
        {
            _ui.Invoke(() =>
            {
                _coordinator?.Dispose();
                harness.Dispose();
            });
        }
        finally
        {
            _ui.Dispose();
        }
    }

    private static RouterHarness HarnessOn(TestUIThread ui)
    {
        RouterHarness? harness = null;
        ui.Invoke(() => harness = new RouterHarness(
            OperatingSystem.IsWindows() ? new SessionManager(ui.Context) : new EchoSessionManager()));
        return harness!;
    }

    /// <summary>
    /// Terminals the tools open get tabs without taking the user's focus; <c>read_focused_terminal</c> follows the tab
    /// the user selects; a closed session leaves its tab. A move by <c>rename_terminal</c> leaves the tab in the old
    /// group, as on macOS, where the router changes the store without telling the coordinator.
    /// </summary>
    [Fact]
    public Task ToolOpenedTerminalsGetTabsThatFocusOnlyWhenSelected() => OnSessionThread(async () =>
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");
        var coordinator = _coordinator!;
        var focusRequests = new List<Guid>();
        coordinator.FocusRequested += focusRequests.Add;
        Harness.Mode = MCPSecurityMode.Smart;

        var create = await Harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "tabbed-host", ["group"] = "TabTest", ["kind"] = "local", ["shell"] = TestSessions.Shell, ["open_now"] = true,
        });
        Assert.False(create.IsError, create.Text);
        var session1 = Guid.Parse((string)create.Json!["session_id"]!);
        var open2 = await Harness.CallAsync("open_terminal", new JSONObject { ["unique_name"] = "tabbed-host", ["new_session"] = true });
        Assert.False(open2.IsError, open2.Text);
        var session2 = Guid.Parse((string)open2.Json!["session_id"]!);

        var groupId = Harness.Store.GroupNamed("TabTest")!.Id;
        var tabs = coordinator.TabsIn(groupId);
        Assert.Equal(2, tabs.Count);
        Assert.Equal([session1], tabs[0].RootNode.AllSessionIds);
        Assert.Equal([session2], tabs[1].RootNode.AllSessionIds);
        Assert.Equal(tabs[0].Id, coordinator.SelectedTabId(groupId));
        Assert.NotEqual(groupId, coordinator.ActiveGroupId);
        Assert.Empty(focusRequests);
        Assert.Equal(false, (bool?)(await Harness.CallAsync("read_focused_terminal")).Json!["focused"]);

        coordinator.SelectTab(tabs[1].Id);
        Assert.Equal([session2], focusRequests);
        var focused = (await Harness.CallAsync("read_focused_terminal")).Json!;
        Assert.Equal(true, (bool?)focused["focused"]);
        Assert.Equal(session2.ToString().ToUpperInvariant(), ((string)focused["session_id"]!).ToUpperInvariant());

        Assert.False((await Harness.CallAsync("close_terminal", new JSONObject { ["session_id"] = session2.ToString() })).IsError);
        var left = Assert.Single(coordinator.TabsIn(groupId));
        Assert.Equal([session1], left.RootNode.AllSessionIds);
        Assert.Equal(session1, coordinator.FocusedSessionId);

        var move = await Harness.CallAsync("rename_terminal", new JSONObject { ["unique_name"] = "tabbed-host", ["new_group"] = "MovedTabTest" });
        Assert.False(move.IsError, move.Text);
        Assert.Equal(Harness.Store.GroupNamed("MovedTabTest")!.Id, Harness.Store.ProfileNamed("tabbed-host")!.GroupId);
        Assert.Single(coordinator.TabsIn(groupId));
        Assert.Empty(coordinator.TabsIn(Harness.Store.GroupNamed("MovedTabTest")!.Id));

        Harness.Sessions.CloseSessions(Harness.Store.ProfileNamed("tabbed-host")!.Id);
        Assert.Empty(coordinator.TabsIn(groupId));
    });
}
