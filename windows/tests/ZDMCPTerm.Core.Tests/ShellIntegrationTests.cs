using System.Runtime.Versioning;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary><see cref="ShellIntegration"/>: what it changes in a launch, and (Windows only) real shells with it.</summary>
public sealed class ShellIntegrationTests
{
    private static ProcessLaunchSpec Spec(string executable, Dictionary<string, string>? environment = null, params string[] arguments) =>
        new(executable, [.. arguments], environment ?? [], null);

    [Fact]
    public void ChangesOnlyTheShellsItKnows()
    {
        var powerShell = ShellIntegration.Applied(Spec("/x/pwsh.exe"));
        Assert.Equal(["-NoExit", "-Command", ShellIntegration.PowerShellCommand], powerShell!.Arguments);
        Assert.DoesNotContain('"', ShellIntegration.PowerShellCommand);

        var cmd = ShellIntegration.Applied(Spec("/x/CMD.EXE"));
        Assert.Equal(@"$e]133;D$e\$P$G$e]133;B;zdmcpterm=line$e\", cmd!.Environment["PROMPT"]);
        var ownPrompt = ShellIntegration.Applied(Spec("/x/cmd.exe", new() { ["PROMPT"] = "$T$G" }));
        Assert.Equal(@"$e]133;D$e\$T$G$e]133;B;zdmcpterm=line$e\", ownPrompt!.Environment["PROMPT"]);

        var bash = ShellIntegration.Applied(Spec("/x/bash.exe", new() { ["PROMPT_COMMAND"] = "history -a" }));
        Assert.EndsWith("; history -a", bash!.Environment["PROMPT_COMMAND"]);
        Assert.Equal(@"\e]133;C\a", bash.Environment["PS0"]);

        Assert.Null(ShellIntegration.Applied(Spec("/x/wsl.exe")));
        Assert.Null(ShellIntegration.Applied(Spec("/x/cmd.exe", null, "/k", "dir")));
    }

    private static string? Find(string shell) => ExecutablePath.Resolve(shell switch
    {
        "cmd" => "cmd.exe",
        "pwsh" => "pwsh.exe",
        "powershell" => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        _ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Git\bin\bash.exe"),
    });

    [Theory]
    [InlineData("cmd", ConPtyFlavor.Bundled)]
    [InlineData("cmd", ConPtyFlavor.Inbox)]
    [InlineData("pwsh", ConPtyFlavor.Bundled)]
    [InlineData("pwsh", ConPtyFlavor.Inbox)]
    [InlineData("powershell", ConPtyFlavor.Bundled)]
    [InlineData("powershell", ConPtyFlavor.Inbox)]
    [InlineData("bash", ConPtyFlavor.Bundled)]
    [InlineData("bash", ConPtyFlavor.Inbox)]
    [SupportedOSPlatform("windows")]
    public async Task ARealShellTellsWhenACommandEnds(string shell, ConPtyFlavor flavor)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");
        var path = Find(shell);
        Assert.SkipWhen(path is null, $"{shell} is not installed");
        using var manager = new HeadlessSessionManager { Flavor = flavor };
        var id = manager.OpenSession(
            new TerminalProfile { UniqueName = shell, Kind = TerminalKind.Local, LocalShell = path }, focusTab: false, forceNew: true);
        Task<CommandRunResult> Run(string command, double timeout = 20, string? waitFor = null) =>
            manager.RunCommandAsync(id, new CommandRunRequest(command) { TimeoutSeconds = timeout, WaitForPattern = waitFor });

        async Task UntilIdle()
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            for (var i = 0; i < 200 && manager.Activity(id).Busy != false; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        // Right after the start, with no wait for the prompt here.
        var paused = await Run("ping -n 3 127.0.0.1");
        Assert.True(paused.Completed, paused.Output);
        Assert.False(paused.TimedOut);
        Assert.Equal(new TerminalActivity(false, null), manager.Activity(id));

        // cmd cannot report an exit code.
        var isCmd = shell == "cmd";
        Assert.Equal(isCmd ? null : 0, paused.CommandExitCode);
        var failed = await Run(shell == "bash" ? "(exit 5)" : "cmd /c exit 5");
        Assert.True(failed.Completed);
        Assert.Equal(isCmd ? null : 5, failed.CommandExitCode);
        if (shell is "pwsh" or "powershell")
        {
            // $LASTEXITCODE is still 5.
            Assert.Equal(1, (await Run(@"Get-Item C:\no-such-item")).CommandExitCode);
            Assert.Equal(1, (await Run("no-such-command-here")).CommandExitCode);
            Assert.Equal(0, (await Run("Get-Location")).CommandExitCode);
            // Null with PSReadLine; without it (it can be missing in a test environment) the shell seems to run the line.
            Assert.NotEqual(true, (await Run("if (1) {", timeout: 3)).Completed);
            manager.SendInput(id, "1\r"u8.ToArray());
            manager.SendInput(id, "}\r\r"u8.ToArray());
            await UntilIdle();
        }

        var lines = await Run("echo ONE\rping -n 2 127.0.0.1\recho TWO");
        Assert.True(lines.Completed, lines.Output);
        Assert.Contains("TWO", lines.Output);

        var slow = await Run("ping -n 5 127.0.0.1", timeout: 1);
        Assert.False(slow.Completed);
        Assert.True(manager.Activity(id).Busy);
        var refused = await Assert.ThrowsAsync<TerminalSessionException>(() => Run("echo NO"));
        Assert.Equal("ping", Assert.IsType<TerminalSessionError.Busy>(refused.Error).Process, ignoreCase: true);
        await UntilIdle();

        // The echoed command has the text too, and does not count.
        var matched = await Run("echo MARK-TEXT", waitFor: "echo MARK");
        Assert.False(matched.WaitForMatched);
        Assert.True((await Run("echo MARK-TEXT", waitFor: "^MARK-TEXT")).WaitForMatched);
    }
}
