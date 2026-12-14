using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of the router part of the macOS <c>SecurityHardeningTests</c> (its raw HTTP part is in
/// <see cref="MCPHTTPServerTests"/>, its file modes in <see cref="MCPAuthStoreTests"/> and the store tests). Real
/// <c>cmd.exe</c> sessions on Windows, echoing ones elsewhere. A non-standard shell is <c>notepad.exe</c>; the
/// half-typed line is dropped with ctrl+c, since the Windows console types ctrl+u into the line.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class SecurityHardeningTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly RouterHarness _harness = new(TestSessions.Create());

    public SecurityHardeningTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _harness.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private async Task WaitForPromptAsync(Guid sessionId)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!_harness.Sessions.ReadScreen(sessionId, 200, includeANSI: false).Text.TrimEnd().EndsWith('>')
               && clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private async Task WaitForNextPromptAsync(Guid sessionId, ulong sinceSeq)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!_harness.Sessions.ReadOutput(sessionId, sinceSeq, stripANSI: false).Text.Contains(ShellIntegration.PromptEndAwaitingLine, StringComparison.Ordinal)
               && clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task SshOptionInjectionAndRouterPrivilegeEscalationAreBlocked()
    {
        _harness.Mode = MCPSecurityMode.Smart;
        var store = _harness.Store;

        // 1. ssh options smuggled in as a host or jump host are refused before anything runs.
        var proxyCommandHost = await _harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "evil-ssh", ["group"] = "SSH", ["kind"] = "ssh", ["ssh_host"] = "-oProxyCommand=sh -c 'id'", ["open_now"] = false,
        });
        Assert.True(proxyCommandHost.IsError);
        Assert.Contains("INVALID_SSH_CONFIG", proxyCommandHost.Text);
        var proxyCommandJump = await _harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "evil-jump", ["group"] = "SSH", ["kind"] = "ssh", ["ssh_host"] = "192.0.2.10",
            ["ssh_proxy_jump"] = "-oLocalCommand=id", ["open_now"] = false,
        });
        Assert.True(proxyCommandJump.IsError);
        Assert.Contains("INVALID_SSH_CONFIG", proxyCommandJump.Text);

        var safe = new TerminalProfile
        {
            UniqueName = "safe-ssh", GroupId = Guid.NewGuid(), Kind = TerminalKind.Ssh,
            Ssh = new SSHConfig { Host = "192.0.2.10", Username = "deploy" },
        };
        Assert.Equal(["--", "deploy@192.0.2.10"], SSHCommandBuilder.BuildLaunchSpec(safe).Arguments.TakeLast(2));

        // 2. A shell that is not a standard one asks first in Smart mode.
        var prompts = 0;
        _harness.Approvals.ApprovalRequested += request =>
        {
            prompts++;
            _harness.Approvals.Reject(request.Id, "Untrusted shell denied");
        };
        var customShell = await _harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "untrusted-bin", ["group"] = "Local", ["kind"] = "local", ["shell"] = "notepad.exe", ["open_now"] = false,
        });
        Assert.True(customShell.IsError);
        Assert.Contains("USER_REJECTED", customShell.Text);
        Assert.Equal(1, prompts);

        // 3. Nothing is created in a read-only group.
        var readOnly = store.CreateGroup("ProdReadOnly", defaultMCPAccess: MCPAccessLevel.ReadOnly);
        var createInReadOnly = await _harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "ro-attempt", ["group"] = "ProdReadOnly", ["kind"] = "local", ["open_now"] = false,
        });
        Assert.True(createInReadOnly.IsError);
        Assert.Contains("MCP_ACCESS_DENIED", createInReadOnly.Text);

        // 4. A read-only terminal cannot be moved out to an auto-approve group; another one asks first.
        var locked = store.CreateProfile("prod-audit", readOnly.Id, TerminalKind.Local);
        store.CreateGroup("TrustedAuto", defaultMCPAccess: MCPAccessLevel.AutoApprove);
        var escape = await _harness.CallAsync("rename_terminal", new JSONObject
        {
            ["terminal_id"] = SwiftText.UuidString(locked.Id), ["new_group"] = "TrustedAuto",
        });
        Assert.True(escape.IsError);
        Assert.Contains("MCP_ACCESS_DENIED", escape.Text);

        var normal = store.CreateProfile("dev-shell", store.GroupNamed("Local")!.Id, TerminalKind.Local, localShell: TestSessions.Shell);
        var elevate = await _harness.CallAsync("rename_terminal", new JSONObject
        {
            ["terminal_id"] = SwiftText.UuidString(normal.Id), ["new_group"] = "TrustedAuto",
        });
        Assert.True(elevate.IsError);
        Assert.Contains("USER_REJECTED", elevate.Text);
        Assert.Equal(2, prompts);

        // 5. A command split over several send_input calls is checked whole before Enter is sent.
        var session = _harness.Sessions.OpenSession(normal, focusTab: false, forceNew: true);
        var sessionId = SwiftText.UuidString(session);
        // A ctrl+c that reaches cmd.exe before it is up ends it (as SIGINT can end /bin/sh on macOS), so wait for its prompt.
        if (OperatingSystem.IsWindows()) await WaitForPromptAsync(session);
        var chunk1 = await _harness.CallAsync("send_input", new JSONObject { ["session_id"] = sessionId, ["text"] = "rm " });
        Assert.False(chunk1.IsError, chunk1.Text);
        var chunk2 = await _harness.CallAsync("send_input", new JSONObject
        {
            ["session_id"] = sessionId, ["text"] = "-rf /tmp/nonexistent_sec_test", ["key"] = "enter",
        });
        Assert.True(chunk2.IsError);
        Assert.Contains("USER_REJECTED", chunk2.Text);
        Assert.Equal(3, prompts);
        var cancelledAt = _harness.Sessions.ReadOutput(session, 0, stripANSI: false).NextSeq;
        await _harness.CallAsync("send_input", new JSONObject { ["session_id"] = sessionId, ["key"] = "ctrl+c" });
        // Until cmd.exe shows its next prompt, run_command answers TERMINAL_BUSY.
        if (OperatingSystem.IsWindows()) await WaitForNextPromptAsync(session, cancelledAt);

        // 6. Special key values are hidden in what run_command and read_terminal_output return.
        const string secret = "ULTRA_SECRET_TOKEN_889900";
        _harness.SpecialKeys.Update(2, "deploy-token", secret, appendEnter: false);
        var echo = await _harness.CallAsync("run_command", new JSONObject
        {
            ["session_id"] = sessionId, ["command"] = $"echo LEAK_{secret}_END", ["timeout_seconds"] = 10,
        });
        Assert.False(echo.IsError, echo.Text);
        Assert.DoesNotContain(secret, echo.Text);
        Assert.Contains("LEAK_[REDACTED_SPECIAL_KEY_#2]_END", echo.Text);

        var output = await _harness.CallAsync("read_terminal_output", new JSONObject { ["session_id"] = sessionId, ["since_seq"] = 0 });
        Assert.DoesNotContain(secret, output.Text);
        Assert.Contains("[REDACTED_SPECIAL_KEY_#2]", output.Text);

        _harness.Sessions.CloseSession(Guid.Parse(sessionId));
    }
}
