using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// <c>zdmcpterm-mcp</c> run as MCP clients run it, with standard input and output as pipes and no console window.
/// Port of the macOS <c>stdioBridgeForwardsJSONRPCOverStdinStdout</c>, with Korean text, which must come through as
/// UTF-8 whatever the console code page; then the ways the bridge answers when it cannot, and Focus Context.
/// Sessions are the in-memory ones, so this runs on every system.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class StdioBridgeTests : IDisposable
{
    private const string Token = "stdio-test-token";

    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly RouterHarness _harness = new();
    private readonly MCPHTTPServer _server;
    private readonly TempDirectory _temp = new();

    public StdioBridgeTests()
    {
        L10n.SetLanguage(AppLanguage.English);
        _harness.Mode = MCPSecurityMode.AutoApprove;
        _server = new MCPHTTPServer(_harness.Router, Token, requireAuthToken: true);
        _server.Start(0);
    }

    public void Dispose()
    {
        _server.Dispose();
        _harness.Dispose();
        _temp.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private string Endpoint => $"http://127.0.0.1:{_server.BoundPort}/mcp";

    private static string BridgePath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "zdmcpterm-mcp.exe" : "zdmcpterm-mcp");

    private sealed record BridgeRun(int ExitCode, byte[] Output, string Error)
    {
        /// <summary>The output read as strict UTF-8, one line each.</summary>
        public List<string> Lines =>
            [.. new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(Output).Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }

    /// <summary>Runs the bridge with <paramref name="input"/> as its standard input, without the caller's MCP settings.</summary>
    private static async Task<BridgeRun> RunAsync(string input, IEnumerable<string> arguments, Dictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(BridgePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in (string[])["ZDMCPTERM_URL", "ZDMCPTERM_TOKEN", "MCPTERM_URL", "MCPTERM_TOKEN"]) start.Environment.Remove(name);
        foreach (var (name, value) in environment ?? []) start.Environment[name] = value;

        using var process = Process.Start(start)!;
        var cancel = TestContext.Current.CancellationToken;
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output, cancel);
        var errors = process.StandardError.ReadToEndAsync(cancel);
        await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input), cancel);
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        await reading;
        return new BridgeRun(process.ExitCode, output.ToArray(), await errors);
    }

    private static string Request(int? id, string method, JSONObject? parameters = null)
    {
        var request = new JSONObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (id is { } number) request["id"] = number;
        if (parameters is not null) request["params"] = parameters;
        return request.ToString();
    }

    private static string ToolCall(int id, string name, JSONObject arguments) =>
        Request(id, "tools/call", new JSONObject { ["name"] = name, ["arguments"] = arguments });

    [Fact]
    public async Task ForwardsJSONRPCOverStdinStdout()
    {
        var input = string.Join("\n",
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"stdio-test","version":"1.0"}}}""",
            Request(null, "notifications/initialized"),
            "",
            ToolCall(2, "list_groups", new JSONObject()),
            ToolCall(3, "create_terminal", new JSONObject
            {
                ["unique_name"] = "운영-서버", ["group"] = "운영 서버", ["kind"] = "local", ["open_now"] = false,
            }),
            // The last line has no line break, and CR LF is read as one.
            ToolCall(4, "list_groups", new JSONObject()) + "\r\n" + Request(5, "ping")) ;

        var run = await RunAsync(input, ["--url", Endpoint, "--token", Token]);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.Error);
        var lines = run.Lines;
        Assert.Equal(5, lines.Count);
        Assert.Contains("\"zdmcpterm\"", lines[0]);
        Assert.Contains("Local", lines[1]);
        Assert.Equal(false, (bool?)JsonNode.Parse(lines[2])!["result"]!["isError"]);
        Assert.Contains("운영 서버", (string?)JsonNode.Parse(lines[3])!["result"]!["content"]![0]!["text"]);
        Assert.Contains("운영 서버", lines[3]);
        Assert.Equal("""{"id":5,"jsonrpc":"2.0","result":{}}""", lines[4]);
        Assert.Equal([1, 2, 3, 4, 5], lines.Select(line => (int)JsonNode.Parse(line)!["id"]!));
    }

    [Fact]
    public async Task TakesTheAddressAndTokenFromTheEnvironmentAndTheArgumentsOverThem()
    {
        var environment = new Dictionary<string, string> { ["ZDMCPTERM_URL"] = Endpoint, ["ZDMCPTERM_TOKEN"] = Token };
        var fromEnvironment = await RunAsync(Request(1, "ping"), [], environment);
        Assert.Equal(["""{"id":1,"jsonrpc":"2.0","result":{}}"""], fromEnvironment.Lines);

        // A wrong token: the request gets an error, a notification nothing.
        var refused = await RunAsync(Request(7, "ping") + "\n" + Request(null, "notifications/initialized"), ["--token", "wrong"], environment);
        Assert.Equal(0, refused.ExitCode);
        Assert.Equal(
            ["""{"error":{"code":-32001,"message":"zdmcpterm authentication failed (401). Check MCP token."},"id":7,"jsonrpc":"2.0"}"""],
            refused.Lines);
    }

    [Fact]
    public async Task AnswersWithAnErrorWhenTheAppIsNotRunningAndRefusesABadAddress()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var url = $"http://127.0.0.1:{closedPort}/mcp";

        var unreachable = await RunAsync(Request(3, "ping") + "\n" + Request(null, "notifications/initialized"), ["--url", url, "--token", Token]);
        Assert.Equal(0, unreachable.ExitCode);
        var line = Assert.Single(unreachable.Lines);
        var error = JsonNode.Parse(line)!;
        Assert.Equal(3, (int?)error["id"]);
        Assert.Equal(-32000, (int?)error["error"]!["code"]);
        Assert.StartsWith($"Cannot reach running zdmcpterm at {url}: ", (string?)error["error"]!["message"]);

        var invalid = await RunAsync(Request(1, "ping"), ["--url", "http://[bad"]);
        Assert.Equal(1, invalid.ExitCode);
        Assert.Empty(invalid.Output);
        Assert.Equal("zdmcpterm-mcp: invalid URL http://[bad", invalid.Error.TrimEnd());
    }

    [Fact]
    public async Task PrintsTheFocusContext()
    {
        var request = """{"protocol":"focus-context","version":1,"purpose":"dictation","maxCharacters":3000}""";
        var arguments = (string[])["--url", Endpoint, "--token", Token, "focus-context"];

        var idle = await RunAsync(request, arguments);
        Assert.Equal(0, idle.ExitCode);
        Assert.Equal("""{"error":{"code":"no_focus","message":"No terminal tab is open."},"ok":false}""", Encoding.UTF8.GetString(idle.Output));

        var repository = Path.Combine(_temp.Path, "배포");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        File.WriteAllText(Path.Combine(repository, ".git", "HEAD"), "ref: refs/heads/fix/login\n");
        var sessions = (EchoSessionManager)_harness.Sessions;
        var sessionId = sessions.OpenSession(_harness.Store.ProfileNamed("local-main")!, focusTab: false, forceNew: false);
        sessions.WorkingDirectories[sessionId] = repository;
        sessions.SetCustomTitle(sessionId, "운영 로그");
        sessions.FocusedSessionId = sessionId;

        var focused = await RunAsync(request, arguments);
        Assert.Equal(0, focused.ExitCode);
        var context = JsonNode.Parse(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(focused.Output))!;
        Assert.Equal(true, (bool?)context["ok"]);
        Assert.Equal("운영 로그 \u2014 배포", (string?)context["result"]!["title"]);
        var project = (string)context["result"]!["sections"]![0]!["text"]!;
        Assert.Contains($"Working directory: {repository}", project);
        Assert.Contains("Git branch: fix/login", project);

        var refused = await RunAsync(request, ["--url", Endpoint, "--token", "wrong", "focus-context"]);
        Assert.Equal("not_running", (string?)JsonNode.Parse(refused.Output)!["error"]!["code"]);
    }
}
