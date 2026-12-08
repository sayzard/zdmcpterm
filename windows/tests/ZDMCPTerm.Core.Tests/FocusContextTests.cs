using System.Text;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of the macOS <c>FocusContextTests</c>. The two that follow a real shell's directory run <c>cmd.exe</c> in a
/// pseudoconsole, so Windows only; Windows adds paths with <c>\</c>, a <c>gitdir:</c> file in CR LF and Git for
/// Windows' <c>C:/…</c> form, and reading a process's directory (<see cref="ProcessWorkingDirectory"/>).
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class FocusContextTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly RouterHarness _harness = new(TestSessions.Create());
    private readonly List<TempDirectory> _folders = [];

    public FocusContextTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _harness.Dispose();
        foreach (var folder in _folders) folder.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    private string TemporaryFolder()
    {
        var folder = new TempDirectory();
        _folders.Add(folder);
        return folder.Path;
    }

    private static JsonNode Decode(byte[] data) => JsonNode.Parse(data)!;

    private async Task<JsonNode> CallToolAsync(string name, JSONObject? arguments = null)
    {
        var result = await _harness.CallAsync(name, arguments);
        Assert.False(result.IsError, result.Text);
        return result.Json!;
    }

    private static void WriteHead(string gitDirectory, string head)
    {
        Directory.CreateDirectory(gitDirectory);
        File.WriteAllText(Path.Combine(gitDirectory, "HEAD"), head);
    }

    // read_focused_terminal

    [Fact]
    public async Task ReadFocusedTerminalReturnsTheFocusedSessionAndItsDirectory()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        var sessions = (HeadlessSessionManager)_harness.Sessions;
        var project = TemporaryFolder();
        _harness.Mode = MCPSecurityMode.Smart;

        // No pane has focus yet.
        var unfocused = await CallToolAsync("read_focused_terminal");
        Assert.Equal(false, (bool?)unfocused["focused"]);

        var created = await CallToolAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "focus-host", ["group"] = "FocusTest", ["kind"] = "local", ["shell"] = TestSessions.Shell,
            ["working_dir"] = project, ["open_now"] = true,
        });
        var sessionText = (string)created["session_id"]!;
        var sessionId = Guid.Parse(sessionText);
        sessions.FocusedSessionId = sessionId;
        sessions.SetCustomTitle("build log", sessionId);

        await CallToolAsync("run_command", new JSONObject
        {
            ["session_id"] = sessionText, ["command"] = "echo FOCUS_MARKER_42", ["timeout_seconds"] = 10,
        });
        var focused = await CallToolAsync("read_focused_terminal", new JSONObject { ["lines"] = 50 });
        Assert.Equal(true, (bool?)focused["focused"]);
        Assert.Equal(SwiftText.UuidString(sessionId), (string?)focused["session_id"]);
        Assert.Equal("build log", (string?)focused["title"]);
        Assert.Equal("FocusTest", (string?)focused["group"]);
        Assert.Equal(project, (string?)focused["working_directory"]);
        Assert.Contains("FOCUS_MARKER_42", (string?)focused["screen"]);

        // The directory follows the shell's `cd`.
        var nested = Path.Combine(project, "nested");
        Directory.CreateDirectory(nested);
        await CallToolAsync("run_command", new JSONObject
        {
            ["session_id"] = sessionText, ["command"] = "cd nested && echo MOVED", ["timeout_seconds"] = 10,
        });
        var moved = await CallToolAsync("read_focused_terminal");
        Assert.Equal(nested, (string?)moved["working_directory"]);
    }

    // zdmcpterm-mcp focus-context over HTTP

    [Fact]
    public async Task ProviderReadsTheFocusedTerminalThroughTheMCPServer()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        var sessions = (HeadlessSessionManager)_harness.Sessions;
        var repository = TemporaryFolder();
        WriteHead(Path.Combine(repository, ".git"), "ref: refs/heads/fix/login\n");
        _harness.Mode = MCPSecurityMode.Smart;
        var token = $"focus-token-{Guid.NewGuid()}";
        using var server = new MCPHTTPServer(_harness.Router, token, requireAuthToken: true);
        server.Start(0);
        var endpoint = new Uri($"http://127.0.0.1:{server.BoundPort}/mcp");
        var request = """{"protocol":"focus-context","version":1,"purpose":"dictation","maxCharacters":3000}"""u8.ToArray();

        var idle = Decode(await FocusContextProvider.RunAsync(request, endpoint, token));
        Assert.Equal("no_focus", (string?)idle["error"]?["code"]);

        var created = await CallToolAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "focus-http", ["group"] = "FocusHTTP", ["kind"] = "local", ["shell"] = TestSessions.Shell,
            ["working_dir"] = repository, ["open_now"] = true,
        });
        var sessionText = (string)created["session_id"]!;
        sessions.FocusedSessionId = Guid.Parse(sessionText);
        await CallToolAsync("run_command", new JSONObject
        {
            ["session_id"] = sessionText, ["command"] = "echo HTTP_FOCUS_MARKER", ["timeout_seconds"] = 10,
        });

        var context = Decode(await FocusContextProvider.RunAsync(request, endpoint, token));
        Assert.Equal(true, (bool?)context["ok"]);
        var sections = context["result"]!["sections"]!.AsArray();
        var project = (string)sections[0]!["text"]!;
        Assert.Contains($"Working directory: {repository}", project);
        Assert.Contains("Git branch: fix/login", project);
        Assert.Contains("HTTP_FOCUS_MARKER", (string?)sections[^1]!["text"]);
        Assert.Equal($"focus-http \u2014 {Path.GetFileName(repository)}", (string?)context["result"]!["title"]);

        var refused = Decode(await FocusContextProvider.RunAsync(request, endpoint, "wrong"));
        Assert.Equal("not_running", (string?)refused["error"]?["code"]);
    }

    // Provider response

    [Theory]
    [InlineData("/Users/me/src/api")]
    [InlineData(@"C:\Users\me\src\api")]
    [InlineData("C:/Users/me/src/api")]
    public void BuildsTheProtocolResponseFromTheFocusedTerminal(string directory)
    {
        var screen = string.Join("\n", Enumerable.Range(1, 300).Select(index => $"line {index}")) + "\n\n";
        var terminal = new JSONObject
        {
            ["focused"] = true, ["title"] = "zdmcpterm", ["custom_title"] = "dev server", ["group"] = "Work",
            ["kind"] = "local", ["working_directory"] = directory, ["screen"] = screen,
        };
        var response = Decode(FocusContextProvider.Response(terminal, 800, _ => "fix/login"));
        Assert.Equal(true, (bool?)response["ok"]);
        Assert.Equal("dev server \u2014 api", (string?)response["result"]!["title"]);
        var sections = response["result"]!["sections"]!.AsArray();
        var project = (string)sections[0]!["text"]!;
        Assert.Contains("Terminal: dev server (group Work)", project);
        Assert.Contains($"Working directory: {directory}", project);
        Assert.Contains("Git branch: fix/login", project);
        var recent = (string)sections[^1]!["text"]!;
        Assert.Equal("terminal", (string?)sections[^1]!["kind"]);
        Assert.EndsWith("line 300", recent);
        Assert.StartsWith("line ", recent);
        Assert.True(project.Length + recent.Length <= 800);
    }

    [Fact]
    public void DescribesSSHSessionsWithoutADirectory()
    {
        var terminal = new JSONObject
        {
            ["focused"] = true, ["title"] = "prod", ["group"] = "Servers", ["kind"] = "ssh", ["ssh_host"] = "db.example.com",
            ["ssh_user"] = "deploy", ["working_directory"] = JSONValue.Null.Instance, ["screen"] = "$ uptime",
        };
        var sections = Decode(FocusContextProvider.Response(terminal, 6000))["result"]!["sections"]!.AsArray();
        Assert.Equal("Terminal: prod (group Servers, SSH deploy@db.example.com)", (string?)sections[0]!["text"]);
    }

    [Fact]
    public void ReportsNoFocusAndUnreadableResponses()
    {
        var none = Decode(FocusContextProvider.Response(new JSONObject { ["focused"] = false }, 6000));
        Assert.Equal(false, (bool?)none["ok"]);
        Assert.Equal("no_focus", (string?)none["error"]?["code"]);

        Assert.Null(FocusContextProvider.FocusedTerminal(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"Unknown tool"}],"isError":true}}"""u8));
        var success = FocusContextProvider.FocusedTerminal(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":false}"}],"isError":false}}"""u8);
        Assert.Equal(false, success?.GetValueOrDefault("focused")?.BoolValue);
    }

    [Fact]
    public void ReadsTheCharacterLimitFromTheRequest()
    {
        Assert.Equal(FocusContextProvider.DefaultMaxCharacters, FocusContextProvider.RequestedMaxCharacters(null));
        Assert.Equal(12000, FocusContextProvider.RequestedMaxCharacters("""{"maxCharacters":12000}"""u8.ToArray()));
        Assert.Equal(500, FocusContextProvider.RequestedMaxCharacters("""{"maxCharacters":10}"""u8.ToArray()));
        Assert.Equal(FocusContextProvider.DefaultMaxCharacters, FocusContextProvider.RequestedMaxCharacters("not json"u8.ToArray()));
    }

    // Git branch

    [Fact]
    public void ReadsTheBranchFromAnyFolderInTheRepository()
    {
        var repository = TemporaryFolder();
        var git = Path.Combine(repository, ".git");
        WriteHead(git, "ref: refs/heads/feature/focus-context\n");
        var deep = Path.Combine(repository, "Sources", "App");
        Directory.CreateDirectory(deep);

        Assert.Equal("feature/focus-context", FocusContextProvider.GitBranch(repository));
        Assert.Equal("feature/focus-context", FocusContextProvider.GitBranch(deep));

        File.WriteAllText(Path.Combine(git, "HEAD"), "3f2a9c1d0e\n");
        Assert.Equal("detached at 3f2a9c1", FocusContextProvider.GitBranch(repository));
    }

    /// <summary>
    /// The <c>gitdir:</c> file of a linked worktree, with the path as macOS writes it, as Git for Windows writes it
    /// (<c>C:/…</c>), with <c>\</c>, relative to the folder, and in a file with CR LF line ends.
    /// </summary>
    [Theory]
    [InlineData("native", "\n")]
    [InlineData("slashes", "\n")]
    [InlineData("relative", "\n")]
    [InlineData("native", "\r\n")]
    public void FollowsTheGitdirFileOfALinkedWorktree(string form, string lineEnd)
    {
        var parent = TemporaryFolder();
        var main = Path.Combine(parent, "main");
        var worktreeGit = Path.Combine(main, ".git", "worktrees", "review");
        WriteHead(worktreeGit, "ref: refs/heads/review\n");
        var worktree = Path.Combine(parent, "review");
        Directory.CreateDirectory(worktree);
        var gitdir = form switch
        {
            "slashes" => worktreeGit.Replace('\\', '/'),
            "relative" => Path.Combine("..", "main", ".git", "worktrees", "review"),
            _ => worktreeGit,
        };
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {gitdir}{lineEnd}");

        Assert.Equal("review", FocusContextProvider.GitBranch(worktree));
    }

    [Fact]
    public void HasNoBranchOutsideARepository() => Assert.Null(FocusContextProvider.GitBranch(TemporaryFolder()));

    // A process's directory

    [Fact]
    public void ReadsTheDirectoryOfAProcess()
    {
        RequireWindows();
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory), ProcessWorkingDirectory.PathOf(Environment.ProcessId));
        Assert.Null(ProcessWorkingDirectory.PathOf(0));
        Assert.Null(ProcessWorkingDirectory.PathOf(-1));
        // No process has an id this high.
        Assert.Null(ProcessWorkingDirectory.PathOf(int.MaxValue));
    }
}
