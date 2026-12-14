using System.Text;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The Windows port's checks of <c>MCPToolRouter</c> beyond the ported macOS tests: the JSON-RPC methods, resources,
/// which session a call reaches, the typed-line buffer behind <c>send_input</c> approvals, line ends, and broadcasts. Sessions are
/// the echoing stand-in, so these run on any system. English, so the language collection.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class MCPToolRouterTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly RouterHarness _harness = new();

    public MCPToolRouterTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _harness.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private EchoSessionManager Sessions => (EchoSessionManager)_harness.Sessions;

    private TerminalProfile LocalMain => _harness.Store.ProfileNamed("local-main")!;

    private static JSONValue List(params string[] items) => items.Select(item => (JSONValue)item).ToValueList();

    private static string Utf8(byte[] data) => Encoding.UTF8.GetString(data);

    // JSON-RPC

    [Fact]
    public async Task AnswersNothingToANotification()
    {
        Assert.Null(await _harness.Router.HandleAsync(new JSONRPCRequest("2.0", null, "notifications/initialized")));

        // With an id it is a request, and an unknown one.
        var withId = await _harness.RequestAsync("notifications/initialized");
        Assert.Equal(-32601, withId!.Error!.Code);
    }

    [Fact]
    public async Task AnswersInitializeAndPing()
    {
        var initialize = await _harness.RequestAsync("initialize", id: new JSONRPCId.String("init-1"));
        Assert.Equal(new JSONRPCId.String("init-1"), initialize!.Id);
        Assert.Equal(MCPConstants.ProtocolVersion, initialize.Result!["protocolVersion"]!.StringValue);
        Assert.Equal("zdmcpterm", initialize.Result["serverInfo"]!["name"]!.StringValue);
        Assert.Equal(true, initialize.Result["capabilities"]!["tools"]!["listChanged"]!.BoolValue);
        Assert.Equal(false, initialize.Result["capabilities"]!["resources"]!["subscribe"]!.BoolValue);

        var ping = await _harness.RequestAsync("ping");
        Assert.Equal(new JSONObject(), ping!.Result!.ObjectValue);
        Assert.Null(ping.Error);
    }

    [Fact]
    public async Task RefusesUnknownMethodsAndToolCallsWithoutAName()
    {
        var unknown = await _harness.RequestAsync("tools/run");
        Assert.Equal(-32601, unknown!.Error!.Code);
        Assert.Equal("Method not found: tools/run", unknown.Error.Message);

        var missingName = await _harness.RequestAsync("tools/call", new JSONObject { ["arguments"] = new JSONObject() });
        Assert.Equal(-32602, missingName!.Error!.Code);
        Assert.Equal("Missing tool 'name'", missingName.Error.Message);

        var unknownTool = await _harness.CallAsync("format_disk");
        Assert.True(unknownTool.IsError);
        Assert.Equal("Unknown tool: format_disk", unknownTool.Text);
    }

    [Fact]
    public async Task ListsEveryTool()
    {
        var response = await _harness.RequestAsync("tools/list");
        var names = response!.Result!["tools"]!.ArrayValue!.Select(tool => tool["name"]!.StringValue!).ToList();
        Assert.Equal(21, names.Count);
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Contains("send_special_key", names);
        Assert.Contains("request_terminal_approval", names);
        Assert.Contains("read_focused_terminal", names);
    }

    // Resources

    [Fact]
    public async Task ListsAScreenResourcePerTerminalWithItsNamePercentEncoded()
    {
        var group = _harness.Store.GroupNamed("Local")!;
        _harness.Store.CreateProfile("db 한글?", group.Id, TerminalKind.Local);

        var response = await _harness.RequestAsync("resources/list");
        var uris = response!.Result!["resources"]!.ArrayValue!.Select(resource => resource["uri"]!.StringValue).ToList();
        Assert.Contains("zdmcpterm://groups", uris);
        Assert.Contains("zdmcpterm://terminals/local-main/screen", uris);
        Assert.Contains("zdmcpterm://terminals/db%20%ED%95%9C%EA%B8%80%3F/screen", uris);
    }

    [Fact]
    public async Task ReadsTerminalResourcesByNameOrSession()
    {
        var group = _harness.Store.GroupNamed("Local")!;
        var korean = _harness.Store.CreateProfile("db 한글", group.Id, TerminalKind.Local);
        var sessionId = Sessions.OpenSession(korean, focusTab: false, forceNew: false);
        Sessions.Emit(sessionId, "hello from db\r\n");

        async Task<JSONRPCResponse> Read(string uri) =>
            (await _harness.RequestAsync("resources/read", new JSONObject { ["uri"] = uri }))!;

        var byName = await Read("zdmcpterm://terminals/db%20%ED%95%9C%EA%B8%80/screen");
        var contents = byName.Result!["contents"]!.ArrayValue![0];
        Assert.Equal("text/plain", contents["mimeType"]!.StringValue);
        Assert.Contains("hello from db", contents["text"]!.StringValue);

        var bySession = await Read($"zdmcpterm://terminals/{SwiftText.UuidString(sessionId)}/log");
        Assert.Contains("hello from db", bySession.Result!["contents"]!.ArrayValue![0]["text"]!.StringValue);

        // Swift's split drops empty pieces, so extra slashes before the name are skipped.
        var extraSlashes = await Read("zdmcpterm://terminals//db%20%ED%95%9C%EA%B8%80/screen");
        Assert.Null(extraSlashes.Error);

        var groups = await Read("zdmcpterm://groups");
        Assert.Equal("application/json", groups.Result!["contents"]!.ArrayValue![0]["mimeType"]!.StringValue);
    }

    [Theory]
    [InlineData("zdmcpterm://terminals/%zz/screen", "Terminal resource not found: zdmcpterm://terminals/%zz/screen")]
    [InlineData("zdmcpterm://terminals/local-main", "Terminal resource not found: zdmcpterm://terminals/local-main")]
    [InlineData("zdmcpterm://terminals/local-main/", "Terminal resource not found: zdmcpterm://terminals/local-main/")]
    [InlineData("zdmcpterm://terminals/ghost/screen", "Terminal not found: ghost")]
    [InlineData("zdmcpterm://terminals/local-main/screen", "Terminal 'local-main' has no active session. Call open_terminal first.")]
    [InlineData("zdmcpterm://elsewhere", "Resource not found: zdmcpterm://elsewhere")]
    public async Task ReportsResourcesThatCannotBeRead(string uri, string message)
    {
        var response = await _harness.RequestAsync("resources/read", new JSONObject { ["uri"] = uri });
        Assert.Equal(-32002, response!.Error!.Code);
        Assert.Equal(message, response.Error.Message);
    }

    [Fact]
    public async Task RefusesAResourceReadWithoutAUriOrWithAnUnknownSuffix()
    {
        var missing = await _harness.RequestAsync("resources/read", new JSONObject());
        Assert.Equal(-32602, missing!.Error!.Code);

        Sessions.OpenSession(LocalMain, focusTab: false, forceNew: false);
        var suffix = await _harness.RequestAsync("resources/read", new JSONObject { ["uri"] = "zdmcpterm://terminals/local-main/history" });
        Assert.Equal(-32002, suffix!.Error!.Code);
        Assert.Equal("Unknown terminal resource suffix: history", suffix.Error.Message);
    }

    [Theory]
    [InlineData("local-main", "local-main")]
    [InlineData("a b", "a%20b")]
    [InlineData("한", "%ED%95%9C")]
    [InlineData("a?b#c%d", "a%3Fb%23c%25d")]
    [InlineData("!$&'()*+,-./:;=@_~", "!$&'()*+,-./:;=@_~")]
    [InlineData("\"<>\\^`{|}", "%22%3C%3E%5C%5E%60%7B%7C%7D")]
    public void PercentEncodesLikeFoundationsUrlPathAllowedSet(string text, string encoded)
    {
        Assert.Equal(encoded, MCPToolRouter.PercentEncodePath(text));
        Assert.Equal(text, MCPToolRouter.PercentDecode(encoded));
    }

    [Theory]
    [InlineData("%e2%82%ac", "€")]
    [InlineData("plain", "plain")]
    [InlineData("%zz", null)]
    [InlineData("%FF", null)]
    [InlineData("%", null)]
    [InlineData("%4", null)]
    [InlineData("ok%2", null)]
    public void PercentDecodesLikeFoundation(string text, string? decoded) => Assert.Equal(decoded, MCPToolRouter.PercentDecode(text));

    // Which session a call reaches

    [Fact]
    public async Task NeverPicksOneOfSeveralSplitPanesByName()
    {
        var first = Sessions.OpenSession(LocalMain, focusTab: false, forceNew: true);
        var second = Sessions.OpenSession(LocalMain, focusTab: false, forceNew: true);
        Sessions.Emit(first, "FIRST_PANE\r\n");
        Sessions.Emit(second, "SECOND_PANE\r\n");

        var byName = await _harness.CallAsync("read_terminal_screen", new JSONObject { ["unique_name"] = "local-main" });
        Assert.True(byName.IsError);
        Assert.StartsWith("Multiple live split sessions are open for 'local-main'.", byName.Text);
        Assert.Contains(Sessions.LiveSession(first)!.ShortId, byName.Text);
        Assert.Contains(Sessions.LiveSession(second)!.ShortId, byName.Text);

        var byProfileId = await _harness.CallAsync("read_terminal_screen", new JSONObject { ["terminal_id"] = SwiftText.UuidString(LocalMain.Id) });
        Assert.True(byProfileId.IsError);
        Assert.StartsWith("Multiple live split sessions", byProfileId.Text);

        // A bare "#" is an empty prefix, which every session matches (as on macOS).
        var bareHash = await _harness.CallAsync("read_terminal_screen", new JSONObject { ["session_id"] = " # " });
        Assert.True(bareHash.IsError);
        Assert.StartsWith("Ambiguous session_id prefix '':", bareHash.Text);

        foreach (var (key, value) in new[]
                 {
                     ("session_id", SwiftText.UuidString(second)),
                     ("session_id", SwiftText.UuidString(second).ToLowerInvariant()),
                     ("terminal_id", Sessions.LiveSession(second)!.ShortId),
                     ("session_id", "#" + Sessions.LiveSession(second)!.ShortId.ToUpperInvariant()),
                 })
        {
            var screen = await _harness.CallAsync("read_terminal_screen", new JSONObject { [key] = value });
            Assert.False(screen.IsError, $"{key}={value}: {screen.Text}");
            Assert.Contains("SECOND_PANE", screen.Text);
            Assert.DoesNotContain("FIRST_PANE", screen.Text);
            Assert.Equal(2, (int)screen.Json!["session_index"]!);
        }
    }

    [Fact]
    public async Task ExplainsWhyNoSessionWasFound()
    {
        async Task<string> ErrorFor(JSONObject args)
        {
            var result = await _harness.CallAsync("read_terminal_screen", args);
            Assert.True(result.IsError);
            return result.Text;
        }

        Assert.Equal("Either 'session_id'/'terminal_id' (preferred) or 'unique_name' is required.", await ErrorFor(new JSONObject()));
        Assert.Equal("Either 'session_id'/'terminal_id' (preferred) or 'unique_name' is required.", await ErrorFor(new JSONObject { ["session_id"] = "  ", ["unique_name"] = " " }));
        Assert.Equal("Terminal not found: ghost", await ErrorFor(new JSONObject { ["unique_name"] = " ghost " }));
        Assert.Equal("Live session not found for id: zzzzzzzz", await ErrorFor(new JSONObject { ["session_id"] = "zzzzzzzz" }));
        Assert.Equal("Live session not found for id: 00000000-0000-0000-0000-000000000000",
            await ErrorFor(new JSONObject { ["session_id"] = "00000000-0000-0000-0000-000000000000" }));
        Assert.Equal("Terminal 'local-main' has no active session. Call open_terminal first.",
            await ErrorFor(new JSONObject { ["unique_name"] = "LOCAL-MAIN" }));
    }

    // send_input

    [Fact]
    public async Task ApprovalsSeeTheWholeLineTypedSoFar()
    {
        _harness.Mode = MCPSecurityMode.Strict;
        var previews = new List<string>();
        var reject = false;
        _harness.Approvals.ApprovalRequested += request =>
        {
            previews.Add(request.CommandPreview);
            if (reject) _harness.Approvals.Reject(request.Id, "no");
            else _harness.Approvals.ApproveOnce(request.Id);
        };
        var sessionId = SwiftText.UuidString(Sessions.OpenSession(LocalMain, focusTab: false, forceNew: false));

        async Task Send(string? text = null, string? key = null)
        {
            var args = new JSONObject { ["session_id"] = sessionId };
            if (text is not null) args["text"] = text;
            if (key is not null) args["key"] = key;
            await _harness.CallAsync("send_input", args);
        }

        await Send("git sta");
        await Send("tus -s");
        await Send(key: "enter");
        await Send("ls");
        await Send("x", key: "ctrl+c");
        await Send("pwd\r");
        await Send("a\r\n");
        await Send("b");
        await Send("c\n");
        await Send("echo hi\rgit sta");
        await Send("tus");
        await Send(key: "enter");
        await Send("d");
        reject = true;
        await Send("e");
        reject = false;
        await Send("f");
        await Send(key: "ctrl+u");
        await Send("g", key: "ctrl+d");
        await Send("h");

        Assert.Equal(
        [
            "git sta",
            "git status -s",
            "git status -s <enter>",
            "ls",
            "lsx <ctrl+c>",
            "pwd\r",
            // A line end inside the text leaves only what follows it on the line.
            "a\r\n",
            "b",
            "bc\n",
            "echo hi\rgit sta",
            "git status",
            "git status <enter>",
            "d",
            "de",
            // Refused input was not sent, but the shell still holds the line typed before it.
            "df",
            // cmd and Windows PowerShell type ctrl+U and ctrl+D into the line instead of clearing it.
            "df <ctrl+u>",
            "dfg <ctrl+d>",
            "dfgh",
        ], previews);
    }

    /// <summary>
    /// A command split across calls is checked as the shell will run it: text typed with send_input stays in front of
    /// the next input, run_command and broadcast_to_group, also after a refusal and after ctrl+U.
    /// </summary>
    [Fact]
    public async Task EveryCommandIsCheckedWithTheLineTypedBeforeIt()
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var previews = new List<string>();
        _harness.Approvals.ApprovalRequested += request =>
        {
            previews.Add(request.CommandPreview);
            _harness.Approvals.Reject(request.Id, "no");
        };
        var sessionId = SwiftText.UuidString(Sessions.OpenSession(LocalMain, focusTab: false, forceNew: false));
        var group = _harness.Store.GroupById(LocalMain.GroupId)!.Name;

        Task<ToolCallResult> Send(string text, string? key = null)
        {
            var args = new JSONObject { ["session_id"] = sessionId, ["text"] = text };
            if (key is not null) args["key"] = key;
            return _harness.CallAsync("send_input", args);
        }

        Assert.False((await Send("rm ")).IsError);
        Assert.Contains("USER_REJECTED", (await Send("-rf /tmp/x", key: "enter")).Text);
        Assert.Contains("USER_REJECTED", (await Send("-rf /tmp/x", key: "enter")).Text);
        Assert.Contains("USER_REJECTED", (await _harness.CallAsync("run_command",
            new JSONObject { ["session_id"] = sessionId, ["command"] = "-rf /tmp/x" })).Text);
        Assert.Contains("USER_REJECTED", (await _harness.CallAsync("broadcast_to_group",
            new JSONObject { ["group"] = group, ["command"] = "-rf /tmp/x" })).Text);
        Assert.False((await Send("", key: "ctrl+u")).IsError);
        Assert.Contains("USER_REJECTED", (await Send("-rf /tmp/x", key: "enter")).Text);

        // ctrl+c discards the line; so does a line end inside the text, keeping what follows it.
        Assert.False((await Send("", key: "ctrl+c")).IsError);
        Assert.False((await Send("echo hi\rrm ")).IsError);
        Assert.Contains("USER_REJECTED", (await Send("-rf /tmp/x\r")).Text);
        Assert.False((await Send("", key: "ctrl+c")).IsError);
        Assert.False((await Send("-rf /tmp/x", key: "enter")).IsError);

        Assert.Equal(
        [
            "rm -rf /tmp/x <enter>",
            "rm -rf /tmp/x <enter>",
            "rm -rf /tmp/x",
            "rm -rf /tmp/x",
            "rm -rf /tmp/x <enter>",
            "rm -rf /tmp/x\r",
        ], previews);
        Assert.Equal("rm \u0015\u0003echo hi\rrm \u0003-rf /tmp/x\r",
            string.Concat(Sessions.Sent.Select(sent => Encoding.UTF8.GetString(sent.Data))));
    }

    /// <summary>
    /// The line typed so far is kept whole, so padding cannot push a command name out of the check; input that would
    /// leave a line longer than the limit is refused before anything is sent.
    /// </summary>
    [Fact]
    public async Task ALongTypedLineIsCheckedWhole()
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var previews = new List<string>();
        _harness.Approvals.ApprovalRequested += request =>
        {
            previews.Add(request.CommandPreview);
            _harness.Approvals.Reject(request.Id, "no");
        };
        var sessionId = SwiftText.UuidString(Sessions.OpenSession(LocalMain, focusTab: false, forceNew: false));

        Task<ToolCallResult> Send(string text, string? key = null)
        {
            var args = new JSONObject { ["session_id"] = sessionId, ["text"] = text };
            if (key is not null) args["key"] = key;
            return _harness.CallAsync("send_input", args);
        }

        var padding = new string(' ', 3000);
        Assert.False((await Send("rm " + padding)).IsError);
        Assert.Contains("USER_REJECTED", (await Send("-rf /tmp/x", key: "enter")).Text);
        Assert.Equal(["rm " + padding + "-rf /tmp/x <enter>"], previews);

        var sentBefore = Sessions.Sent.Count;
        var tooLong = await Send(new string('a', MCPToolRouter.MaxTypedLineLength));
        Assert.True(tooLong.IsError);
        Assert.Contains("ctrl+c", tooLong.Text);
        Assert.Equal(sentBefore, Sessions.Sent.Count);
        // The limit counts what is left on the line: a long input that ends its line goes on to the usual check.
        var ended = await Send(new string('a', MCPToolRouter.MaxTypedLineLength + 1), key: "ctrl+c");
        Assert.DoesNotContain("unfinished", ended.Text);
    }

    [Fact]
    public async Task SendsTextThenTheKeyAndRefusesUnknownKeys()
    {
        var sessionId = Sessions.OpenSession(LocalMain, focusTab: false, forceNew: false);

        var sent = await _harness.CallAsync("send_input", new JSONObject
        {
            ["session_id"] = SwiftText.UuidString(sessionId),
            ["text"] = "ls",
            ["key"] = " Enter ",
        });
        Assert.False(sent.IsError, sent.Text);
        Assert.Equal(3, (int)sent.Json!["bytes"]!);
        Assert.Equal("ls\r", Utf8(Sessions.Sent.Single().Data));

        var badKey = await _harness.CallAsync("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["key"] = "f13" });
        Assert.True(badKey.IsError);
        Assert.Equal("Unsupported control key: 'f13'", badKey.Text);

        var nothing = await _harness.CallAsync("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId) });
        Assert.True(nothing.IsError);
        Assert.Equal("send_input requires 'text' or 'key'.", nothing.Text);
        Assert.Single(Sessions.Sent);
    }

    [Theory]
    [InlineData(true, "a\rb\rc\r\r")]
    [InlineData(false, "a\nb\r\nc\r\n\r")]
    public async Task SendsLineFeedsAsEnterWhereTheConsoleNeedsIt(bool lineFeedsAsEnter, string sentText)
    {
        using var harness = new RouterHarness(lineFeedsAsEnter: lineFeedsAsEnter);
        var sessions = (EchoSessionManager)harness.Sessions;
        var sessionId = sessions.OpenSession(harness.Store.ProfileNamed("local-main")!, focusTab: false, forceNew: false);

        var result = await harness.CallAsync("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["text"] = "a\nb\r\nc\r\n\r" });
        Assert.False(result.IsError, result.Text);
        Assert.Equal(Encoding.UTF8.GetByteCount(sentText), (int)result.Json!["bytes"]!);
        // A line feed asked for by name is sent as one.
        await harness.CallAsync("send_input", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["text"] = "", ["key"] = "lf" });

        Assert.Equal([sentText, "\n"], sessions.Sent.Select(sent => Utf8(sent.Data)));
    }

    [Theory]
    [InlineData(true, "echo A\recho B\r", "uptime\rwhoami\r")]
    [InlineData(false, "echo A\necho B\r", "uptime\nwhoami\r")]
    public async Task SendsCommandLinesAsEnterButChecksThemAsWritten(bool lineFeedsAsEnter, string sentCommand, string sentBroadcast)
    {
        using var harness = new RouterHarness(lineFeedsAsEnter: lineFeedsAsEnter);
        harness.Mode = MCPSecurityMode.Strict;
        var previews = new List<string>();
        harness.Approvals.ApprovalRequested += request =>
        {
            previews.Add(request.CommandPreview);
            harness.Approvals.ApproveOnce(request.Id);
        };
        var sessions = (EchoSessionManager)harness.Sessions;
        var sessionId = SwiftText.UuidString(sessions.OpenSession(harness.Store.ProfileNamed("local-main")!, focusTab: false, forceNew: false));

        var run = await harness.CallAsync("run_command", new JSONObject { ["session_id"] = sessionId, ["command"] = "echo A\necho B" });
        Assert.False(run.IsError, run.Text);
        Assert.Equal("echo A\necho B", (string)run.Json!["command"]!);
        var broadcast = await harness.CallAsync("broadcast_to_group", new JSONObject { ["group"] = "Local", ["command"] = "uptime\nwhoami" });
        Assert.False(broadcast.IsError, broadcast.Text);

        Assert.Equal([sentCommand, sentBroadcast], sessions.Sent.Select(sent => Utf8(sent.Data)));
        Assert.Equal(["echo A\necho B", "uptime\nwhoami"], previews);
    }

    [Fact]
    public async Task ReportsADisconnectedSessionWithItsExitCode()
    {
        var sessionId = Sessions.OpenSession(LocalMain, focusTab: false, forceNew: false);
        var shortId = Sessions.LiveSession(sessionId)!.ShortId;
        var args = new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["text"] = "ls" };

        Sessions.SetStatus(sessionId, new TerminalSessionStatus.Disconnected(3));
        var withCode = await _harness.CallAsync("send_input", args);
        Assert.True(withCode.IsError);
        Assert.Equal(
            $"SESSION_DISCONNECTED: Terminal 'local-main [#{shortId}]' is disconnected (exit code 3). Call reconnect_terminal and try again.",
            withCode.Text);

        Sessions.SetStatus(sessionId, new TerminalSessionStatus.Disconnected(null));
        var withoutCode = await _harness.CallAsync("run_command", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId), ["command"] = "ls" });
        Assert.Equal(
            $"SESSION_DISCONNECTED: Terminal 'local-main [#{shortId}]' is disconnected. Call reconnect_terminal and try again.",
            withoutCode.Text);

        // Reading still works, and says why.
        var screen = await _harness.CallAsync("read_terminal_screen", new JSONObject { ["session_id"] = SwiftText.UuidString(sessionId) });
        Assert.False(screen.IsError);
        Assert.Equal("disconnected", (string)screen.Json!["status"]!);
        Assert.True((bool)screen.Json!["disconnected"]!);
        Assert.Empty(Sessions.Sent);
    }

    // broadcast_to_group

    [Fact]
    public async Task BroadcastsToWritableSessionsLeftAfterExclusions()
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var approvals = 0;
        _harness.Approvals.ApprovalRequested += request =>
        {
            approvals++;
            _harness.Approvals.ApproveOnce(request.Id);
        };
        var fleet = _harness.Store.FindOrCreateGroup("Fleet");
        var web1 = _harness.Store.CreateProfile("web-1", fleet.Id, TerminalKind.Local);
        var web2 = _harness.Store.CreateProfile("web-2", fleet.Id, TerminalKind.Local);
        var web3 = _harness.Store.CreateProfile("web-3", fleet.Id, TerminalKind.Local);
        var readOnly = _harness.Store.CreateProfile("audit", fleet.Id, TerminalKind.Local, mcpAccess: MCPAccessLevel.ReadOnly);
        Sessions.OpenSession(web1, focusTab: false, forceNew: false);
        var session2 = Sessions.OpenSession(web2, focusTab: false, forceNew: false);
        var session3 = Sessions.OpenSession(web3, focusTab: false, forceNew: false);
        Sessions.OpenSession(readOnly, focusTab: false, forceNew: false);

        var result = await _harness.CallAsync("broadcast_to_group", new JSONObject
        {
            ["group"] = "Fleet",
            ["command"] = "uptime",
            // By name in any case, and by short id.
            ["exclude"] = List("WEB-1", Sessions.LiveSession(session3)!.ShortId.ToUpperInvariant()),
        });
        Assert.False(result.IsError, result.Text);
        Assert.Equal(1, approvals);
        var results = result.Json!["results"]!.AsArray();
        Assert.Equal("web-2", (string)Assert.Single(results)!["unique_name"]!);
        var (target, data) = Assert.Single(Sessions.Sent);
        Assert.Equal(session2, target);
        Assert.Equal("uptime\r", Utf8(data));

        var onlyReadOnly = await _harness.CallAsync("broadcast_to_group", new JSONObject
        {
            ["group"] = "Fleet",
            ["command"] = "uptime",
            ["exclude"] = List("web-1", "web-2", "web-3"),
        });
        Assert.True(onlyReadOnly.IsError);
        Assert.Equal("All active terminals in group 'Fleet' are set to MCP Read-Only.", onlyReadOnly.Text);

        var noSessions = await _harness.CallAsync("broadcast_to_group", new JSONObject { ["group"] = "SSH", ["command"] = "uptime" });
        Assert.Equal("No running terminals in group 'SSH'.", noSessions.Text);

        var noGroup = await _harness.CallAsync("broadcast_to_group", new JSONObject { ["group"] = "Nowhere", ["command"] = "uptime" });
        Assert.Equal("broadcast_to_group requires valid 'group' and 'command'.", noGroup.Text);
        Assert.Equal(1, approvals);
    }

    // read_focused_terminal, list_terminals, create_terminal

    [Fact]
    public async Task ReadsTheFocusedSessionWithTheWorkingDirectoryOfALocalOne()
    {
        var nothing = await _harness.CallAsync("read_focused_terminal");
        Assert.False(nothing.IsError);
        Assert.False((bool)nothing.Json!["focused"]!);

        var local = Sessions.OpenSession(LocalMain, focusTab: true, forceNew: false);
        Sessions.Emit(local, "C:\\work>dir\r\n");
        Sessions.WorkingDirectories[local] = @"C:\work";
        Sessions.FocusedSessionId = local;
        var focused = await _harness.CallAsync("read_focused_terminal");
        Assert.True((bool)focused.Json!["focused"]!);
        Assert.Equal(SwiftText.UuidString(local), (string)focused.Json!["session_id"]!);
        Assert.Equal(@"C:\work", (string)focused.Json!["working_directory"]!);
        Assert.Equal("Local", (string)focused.Json!["group"]!);
        Assert.Contains("C:\\work>dir", (string)focused.Json!["screen"]!);

        // An SSH session's directory is on the other machine.
        var ssh = _harness.Store.CreateProfile("edge", _harness.Store.GroupNamed("SSH")!.Id, TerminalKind.Ssh, ssh: new SSHConfig { Host = "10.1.2.3" });
        var remote = Sessions.OpenSession(ssh, focusTab: true, forceNew: false);
        Sessions.WorkingDirectories[remote] = "/home/ops";
        Sessions.FocusedSessionId = remote;
        var remoteFocused = await _harness.CallAsync("read_focused_terminal");
        Assert.Null(remoteFocused.Json!["working_directory"]);
        Assert.Equal("10.1.2.3", (string)remoteFocused.Json!["ssh_host"]!);
    }

    [Fact]
    public async Task ListsTerminalsFilteredByGroupKindAndStatus()
    {
        var ssh = _harness.Store.CreateProfile("edge", _harness.Store.GroupNamed("SSH")!.Id, TerminalKind.Ssh, ssh: new SSHConfig { Host = "10.1.2.3", Port = 2222 });
        Sessions.OpenSession(LocalMain, focusTab: false, forceNew: true);
        Sessions.OpenSession(LocalMain, focusTab: false, forceNew: true);

        async Task<List<(string Name, string Status, int Count)>> Listed(JSONObject args)
        {
            var result = await _harness.CallAsync("list_terminals", args);
            Assert.False(result.IsError, result.Text);
            return [.. result.Json!["terminals"]!.AsArray().Select(entry =>
                ((string)entry!["unique_name"]!, (string)entry["status"]!, (int)entry["session_count"]!))];
        }

        Assert.Equal([("local-main", "running", 2), ("local-main", "running", 2), ("edge", "idle", 0)], await Listed(new JSONObject()));
        Assert.Equal([("local-main", "running", 2), ("local-main", "running", 2)], await Listed(new JSONObject { ["group"] = "LOCAL" }));
        Assert.Equal([("edge", "idle", 0)], await Listed(new JSONObject { ["kind"] = "SSH" }));
        Assert.Equal([("edge", "idle", 0)], await Listed(new JSONObject { ["status"] = "Idle" }));
        Assert.Empty(await Listed(new JSONObject { ["group"] = "ssh", ["status"] = "running" }));

        var sshEntry = (await _harness.CallAsync("list_terminals", new JSONObject { ["kind"] = "ssh" })).Json!["terminals"]![0]!;
        Assert.Equal("10.1.2.3", (string)sshEntry["ssh_host"]!);
        Assert.Equal(2222, (int)sshEntry["ssh_port"]!);
        Assert.Equal(SwiftText.UuidString(ssh.Id), (string)sshEntry["terminal_id"]!);
    }

    [Fact]
    public async Task DoesNotKeepACreatedTerminalWhoseProgramCannotStart()
    {
        Sessions.StartFailure = "no such folder";
        var args = new JSONObject { ["unique_name"] = "fresh", ["group"] = "Local", ["kind"] = "local" };
        var failed = await _harness.CallAsync("create_terminal", args);
        Assert.True(failed.IsError);
        Assert.Equal("Failed to start terminal session: no such folder", failed.Text);
        Assert.Null(_harness.Store.ProfileNamed("fresh"));

        // Saved without opening, it is kept.
        var saved = await _harness.CallAsync("create_terminal", new JSONObject { ["unique_name"] = "fresh", ["group"] = "Local", ["kind"] = "local", ["open_now"] = false });
        Assert.False(saved.IsError, saved.Text);
        Assert.NotNull(_harness.Store.ProfileNamed("fresh"));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(70000L)]
    // Beyond 32 bits: macOS holds it in a 64-bit Int and refuses it the same way.
    [InlineData(99_999_999_999L)]
    public async Task RefusesAnSshPortOutOfRangeBeforeAsking(long port)
    {
        var approvals = 0;
        _harness.Approvals.ApprovalRequested += _ => approvals++;
        var result = await _harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "edge",
            ["group"] = "SSH",
            ["kind"] = "ssh",
            ["ssh_host"] = "10.1.2.3",
            ["ssh_port"] = port,
        });
        Assert.True(result.IsError);
        Assert.Equal("INVALID_SSH_CONFIG: 'ssh_port' must be between 1 and 65535.", result.Text);
        Assert.Equal(0, approvals);
        Assert.Null(_harness.Store.ProfileNamed("edge"));
    }

    // run_command and open_terminal

    [Fact]
    public async Task RunCommandReportsHowTheCommandEndedAndHidesTheScreenByDefault()
    {
        _harness.Mode = MCPSecurityMode.AutoApprove;
        var session = Sessions.OpenSession(LocalMain, focusTab: false, forceNew: true);
        var id = SwiftText.UuidString(session);
        Sessions.Emit(session, "EARLIER_SECRET\r\n");

        var run = await _harness.CallAsync("run_command", new JSONObject { ["session_id"] = id, ["command"] = "echo hi" });
        Assert.Equal(true, (bool?)run.Json!["completed"]);
        Assert.Equal(0, (int?)run.Json["command_exit_code"]);
        Assert.Null(run.Json["exit_code"]);
        Assert.Equal(false, (bool?)run.Json["truncated"]);
        Assert.False(run.Json.AsObject().ContainsKey("wait_for_matched"));
        Assert.False(run.Json.AsObject().ContainsKey("screen_tail"));
        Assert.DoesNotContain("EARLIER_SECRET", run.Text);

        var withScreen = await _harness.CallAsync("run_command",
            new JSONObject { ["session_id"] = id, ["command"] = "echo hi", ["include_screen_tail"] = true });
        Assert.Contains("EARLIER_SECRET", (string?)withScreen.Json!["screen_tail"]);

        var reconnected = await _harness.CallAsync("reconnect_terminal", new JSONObject { ["session_id"] = id, ["force"] = true });
        Assert.DoesNotContain("EARLIER_SECRET", reconnected.Text);
        var reconnectedWithScreen = await _harness.CallAsync("reconnect_terminal",
            new JSONObject { ["session_id"] = id, ["force"] = true, ["include_screen_tail"] = true });
        Assert.Contains("EARLIER_SECRET", (string?)reconnectedWithScreen.Json!["screen_tail"]);

        var sent = Sessions.Sent.Count;
        var invalid = await _harness.CallAsync("run_command", new JSONObject { ["session_id"] = id, ["command"] = "echo hi", ["wait_for"] = "(" });
        Assert.True(invalid.IsError);
        Assert.Contains("wait_for", invalid.Text);
        Assert.Equal(sent, Sessions.Sent.Count);
    }

    [Fact]
    public async Task ABusyTerminalIsRefusedBeforeTheUserIsAsked()
    {
        var session = Sessions.OpenSession(LocalMain, focusTab: false, forceNew: true);
        var id = SwiftText.UuidString(session);
        Sessions.Activities[session] = new TerminalActivity(true, "ping");

        var entry = (await _harness.CallAsync("list_terminals")).Json!["terminals"]!.AsArray()
            .Single(terminal => (string?)terminal!["session_id"] == id)!;
        Assert.Equal(true, (bool?)entry["busy"]);
        Assert.Equal("ping", (string?)entry["foreground_process"]);
        var screen = await _harness.CallAsync("read_terminal_screen", new JSONObject { ["session_id"] = id });
        Assert.Equal(true, (bool?)screen.Json!["busy"]);

        _harness.Mode = MCPSecurityMode.Strict;
        var asked = 0;
        _harness.Approvals.ApprovalRequested += request =>
        {
            asked++;
            _harness.Approvals.Reject(request.Id, "test");
        };
        var refused = await _harness.CallAsync("run_command", new JSONObject { ["session_id"] = id, ["command"] = "echo NO" });
        Assert.True(refused.IsError);
        Assert.Contains("TERMINAL_BUSY", refused.Text);
        Assert.Contains("'ping'", refused.Text);
        Assert.Equal(0, asked);

        // Typing into the running program still needs the approval any command needs.
        var typed = await _harness.CallAsync("run_command", new JSONObject { ["session_id"] = id, ["command"] = "NO", ["allow_busy"] = true });
        Assert.Contains("USER_REJECTED", typed.Text);
        Assert.Equal(1, asked);
        Assert.Empty(Sessions.Sent);
    }

    [Fact]
    public async Task OpenTerminalWaitsForTheOutcomeOfAnSSHConnection()
    {
        _harness.Mode = MCPSecurityMode.AutoApprove;
        var group = _harness.Store.FindOrCreateGroup("Open");
        _harness.Store.CreateProfile("remote", group.Id, TerminalKind.Ssh, ssh: new SSHConfig { Host = "remote.example" });
        async Task<ToolCallResult> Open(string output, TerminalSessionStatus status, double timeout = 5, bool wait = true)
        {
            Sessions.OpensWith = (output, status);
            return await _harness.CallAsync("open_terminal", new JSONObject
            {
                ["unique_name"] = "remote", ["new_session"] = true, ["timeout_seconds"] = timeout, ["wait_until_connected"] = wait,
            });
        }

        var password = await Open("me@remote.example's password: ", new TerminalSessionStatus.Connecting());
        Assert.Equal("connecting", (string?)password.Json!["status"]);
        Assert.Equal(true, (bool?)password.Json["requires_interaction"]);
        Assert.Equal("password", (string?)password.Json["interaction_prompt"]);

        var failed = await Open("ssh: Could not resolve hostname remote.example\r\n", new TerminalSessionStatus.Disconnected(255));
        Assert.Equal(true, (bool?)failed.Json!["disconnected"]);
        Assert.Equal(255, (int?)failed.Json["exit_code"]);
        Assert.Equal("could_not_resolve_hostname", (string?)failed.Json["fatal_error"]);

        var silent = await Open("", new TerminalSessionStatus.Connecting(), timeout: 1);
        Assert.Equal(true, (bool?)silent.Json!["timed_out"]);
        var unwaited = await Open("", new TerminalSessionStatus.Connecting(), wait: false);
        Assert.Equal(false, (bool?)unwaited.Json!["timed_out"]);
        Assert.Equal("connecting", (string?)unwaited.Json["status"]);
    }
}
