using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// What a terminal runs: the program is one absolute path to an existing file, found without the current directory
/// or relative PATH entries, and the shell trust check judges that same file.
/// </summary>
public sealed class LaunchSpecTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static TerminalProfile Local(string? shell) => new() { UniqueName = "local-1", LocalShell = shell };

    [Fact]
    public void LocalShellIsResolvedToAnAbsolutePath()
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            foreach (var shell in new[] { "cmd.exe", "cmd", "  cmd.exe  ", cmd })
            {
                var spec = SSHCommandBuilder.BuildLaunchSpec(Local(shell));
                Assert.Equal(cmd, spec.Executable, ignoreCase: true);
                Assert.Empty(spec.Arguments);
            }
        }
        else
        {
            var spec = SSHCommandBuilder.BuildLaunchSpec(Local("sh"));
            Assert.Equal(ExecutablePath.Resolve("sh"), spec.Executable);
            Assert.Equal(["-l"], spec.Arguments);
            Assert.Equal("/bin/sh", SSHCommandBuilder.BuildLaunchSpec(Local("/bin/sh")).Executable);
        }

        var fallback = SSHCommandBuilder.BuildLaunchSpec(Local(null));
        Assert.True(Path.IsPathFullyQualified(fallback.Executable));
        Assert.True(File.Exists(fallback.Executable));
        Assert.Equal(Home, fallback.WorkingDirectory);
        Assert.Equal(Path.Combine(Home, "work"),
            SSHCommandBuilder.BuildLaunchSpec(Local(null) with { WorkingDirectory = "~/work" }).WorkingDirectory?.Replace('/', Path.DirectorySeparatorChar));
    }

    [Fact]
    public void RefusesAShellThatIsNotOneExistingProgram()
    {
        string[] refused = OperatingSystem.IsWindows()
            ? ["cmd.exe /k echo", "cmd.exe -c", "pwsh -NoLogo", @".\cmd.exe", @"System32\cmd.exe", "C:cmd.exe", @"C:\no-such-dir\shell.exe"]
            : ["sh -l", "./sh", "bin/sh", "/no-such-dir/sh"];
        foreach (var shell in refused)
        {
            Assert.Throws<FileNotFoundException>(() => SSHCommandBuilder.BuildLaunchSpec(Local(shell)));
            Assert.Null(ExecutablePath.Resolve(shell));
        }
    }

    [Fact]
    public void TrustsOnlyStandardShellsByTheFileThatWouldRun()
    {
        Assert.True(SSHCommandBuilder.IsStandardTrustedShell(null));
        Assert.True(SSHCommandBuilder.IsStandardTrustedShell("  "));

        using var temp = new TempDirectory();
        string standard;
        if (OperatingSystem.IsWindows())
        {
            standard = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Assert.True(SSHCommandBuilder.IsStandardTrustedShell("cmd.exe"));
            Assert.True(SSHCommandBuilder.IsStandardTrustedShell("CMD"));
            Assert.True(SSHCommandBuilder.IsStandardTrustedShell(standard.ToUpperInvariant()));
            Assert.True(SSHCommandBuilder.IsStandardTrustedShell(Path.Combine(Environment.SystemDirectory, "..", "System32", "cmd.exe")));
            Assert.False(SSHCommandBuilder.IsStandardTrustedShell("notepad.exe"));
            Assert.False(SSHCommandBuilder.IsStandardTrustedShell("cmd.exe /c calc"));
        }
        else
        {
            standard = "/bin/sh";
            Assert.True(SSHCommandBuilder.IsStandardTrustedShell("/bin/sh"));
            Assert.True(SSHCommandBuilder.IsStandardTrustedShell("/bin/../bin/sh"));
            Assert.False(SSHCommandBuilder.IsStandardTrustedShell("/bin/sh -c"));
        }

        // The same program somewhere a user could have written it.
        var copy = Path.Combine(temp.Path, Path.GetFileName(standard));
        File.Copy(standard, copy);
        Assert.False(SSHCommandBuilder.IsStandardTrustedShell(copy));
        Assert.False(SSHCommandBuilder.IsStandardTrustedShell(Path.Combine(temp.Path, "missing", Path.GetFileName(standard))));
    }

    [Fact]
    public void SshIsWindowsOwnOpenSshClient()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows' System32 OpenSSH");
        var bundled = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        Assert.SkipUnless(File.Exists(bundled), $"no {bundled}");

        Assert.Equal(bundled, ExecutablePath.Ssh());
        var spec = SSHCommandBuilder.BuildLaunchSpec(new TerminalProfile { UniqueName = "web", Kind = TerminalKind.Ssh });
        Assert.Equal(bundled, spec.Executable);
        Assert.Equal(Home, spec.WorkingDirectory);
    }

    [Fact]
    public void EnvironmentNamesFollowThePlatform()
    {
        Dictionary<string, string> baseEnvironment = new(StringComparer.Ordinal)
        {
            ["Path"] = "p", ["term"] = "dumb", ["lang"] = "ko_KR.UTF-8",
        };
        var spec = SSHCommandBuilder.BuildLaunchSpec(Local(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh"), baseEnvironment);

        Assert.Equal("xterm-256color", spec.Environment["TERM"]);
        Assert.Equal("truecolor", spec.Environment["COLORTERM"]);
        Assert.Equal("zdmcpterm", spec.Environment["TERM_PROGRAM"]);
        if (OperatingSystem.IsWindows())
        {
            // One variable however it is spelled, as Windows treats it: "term" is replaced, "lang" counts as set.
            Assert.Single(spec.Environment.Keys, name => name.Equals("TERM", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("ko_KR.UTF-8", spec.Environment["LANG"]);
            Assert.Equal("p", spec.Environment["PATH"]);
        }
        else
        {
            Assert.Equal("dumb", spec.Environment["term"]);
            Assert.Equal("en_US.UTF-8", spec.Environment["LANG"]);
        }
    }

    [Fact]
    public void ExpandsTheHomeFolder()
    {
        Assert.Equal(Home, SSHCommandBuilder.ExpandTilde("~"));
        Assert.Equal(Home + "/x", SSHCommandBuilder.ExpandTilde("~/x"));
        Assert.Equal(OperatingSystem.IsWindows() ? Home + @"\x" : @"~\x", SSHCommandBuilder.ExpandTilde(@"~\x"));
        Assert.Equal("~other/x", SSHCommandBuilder.ExpandTilde("~other/x"));
        Assert.Equal("a/~/b", SSHCommandBuilder.ExpandTilde("a/~/b"));
    }

    [Fact]
    public void NoProfileValueCanBecomeAnSshOption()
    {
        var alias = SSHCommandBuilder.BuildLaunchSpec(new TerminalProfile
        {
            UniqueName = "x", Kind = TerminalKind.Ssh,
            Ssh = new SSHConfig { Host = "-oProxyCommand=calc", UseSSHConfigAlias = true },
        });
        Assert.Equal(["--", "oProxyCommand=calc"], alias.Arguments.TakeLast(2));

        var custom = SSHCommandBuilder.BuildLaunchSpec(new TerminalProfile
        {
            UniqueName = "y", Kind = TerminalKind.Ssh,
            Ssh = new SSHConfig
            {
                Host = "--evil", Username = "-l", IdentityFile = "-oX", ProxyJump = "-J", UseSSHConfigAlias = false,
            },
        });
        Assert.Equal(["-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", "--", "evil"],
            custom.Arguments);
    }

    [Fact]
    public void StartInfoRunsExactlyTheSpec()
    {
        var spec = new ProcessLaunchSpec(
            OperatingSystem.IsWindows() ? @"C:\Program Files\x\a.exe" : "/opt/x y/a",
            ["a b", "c"],
            new Dictionary<string, string> { ["ZD_ONLY"] = "1" },
            Home);

        var info = ConPtyStartInfo.ForLaunch(spec);

        Assert.Equal(WindowsCommandLine.Build(spec.Executable, spec.Arguments), info.CommandLine);
        Assert.StartsWith("\"", info.CommandLine, StringComparison.Ordinal);
        Assert.Equal(Home, info.WorkingDirectory);
        // Everything this process has is removed, so the program sees only the spec's environment.
        Assert.Equal("ZD_ONLY=1\0\0", WindowsCommandLine.BuildEnvironmentBlock(info.Environment!));
    }
}

/// <summary>
/// Changes the process's PATH and current directory, so it runs alone (other tests resolve programs through PATH).
/// </summary>
[CollectionDefinition(nameof(ProcessStateCollection), DisableParallelization = true)]
public sealed class ProcessStateCollection;

[Collection(nameof(ProcessStateCollection))]
public sealed class ExecutablePathSearchTests
{
    [Fact]
    public void SkipsTheCurrentDirectoryAndRelativePathEntries()
    {
        using var temp = new TempDirectory();
        var name = $"zdmcpterm-fake-{Guid.NewGuid():N}"[..23];
        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var file = Path.Combine(temp.Path, fileName);
        File.WriteAllBytes(file, []);
        Directory.CreateDirectory(Path.Combine(temp.Path, "relative"));
        File.WriteAllBytes(Path.Combine(temp.Path, "relative", fileName), []);

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalDirectory = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = temp.Path;
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, ".", "relative", originalPath));
            Assert.Null(ExecutablePath.Resolve(name));
            Assert.Null(ExecutablePath.Resolve(fileName));
            Assert.Null(ExecutablePath.Resolve("." + Path.DirectorySeparatorChar + fileName));

            var entry = OperatingSystem.IsWindows() ? $"\"{temp.Path}\"" : temp.Path;
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, entry, originalPath));
            Assert.Equal(file, ExecutablePath.Resolve(name));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }
}
