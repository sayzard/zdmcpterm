using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/SSHConfigParserTests.swift</c>, with the file cases Windows adds.</summary>
public sealed class SSHConfigParserTests
{
    [Fact]
    public void ParsesConcreteHostsAndSkipsWildcards()
    {
        const string sample = """
            # Global defaults
            Host *
                ServerAliveInterval 60
                User defaultuser

            Host prod-web prod-api
                HostName 10.10.0.20
                User deploy
                Port 2222
                IdentityFile ~/.ssh/id_ed25519_prod
                ProxyJump bastion

            Host *.internal !secret-box
                User internal

            Host db-main # inline comment
                HostName=db.example.com
                User="pgadmin"
            """;

        var entries = SSHConfigParser.Parse(sample);
        Assert.Equal(["prod-web", "prod-api", "db-main"], entries.Select(entry => entry.Alias));

        var web = entries[0];
        Assert.Equal("10.10.0.20", web.HostName);
        Assert.Equal("deploy", web.User);
        Assert.Equal(2222, web.Port);
        Assert.Equal("~/.ssh/id_ed25519_prod", web.IdentityFile);
        Assert.Equal("bastion", web.ProxyJump);

        var db = entries[2];
        Assert.Equal("db.example.com", db.HostName);
        Assert.Equal("pgadmin", db.User);
        Assert.Null(db.Port);
    }

    [Fact]
    public void ParsesIncludeDirectives()
    {
        using var temp = new TempDirectory();
        var confD = Path.Combine(temp.Path, "config.d");
        Directory.CreateDirectory(confD);
        File.WriteAllText(Path.Combine(confD, "staging.conf"), "Host staging-k8s\n    HostName 192.168.50.10\n    User k8s\n");
        var main = Path.Combine(temp.Path, "config");
        File.WriteAllText(main, "Include config.d/*.conf\n\nHost prod-edge\n    HostName 10.0.0.99\n");

        var entries = SSHConfigParser.ParseFile(main);
        Assert.Equal(["staging-k8s", "prod-edge"], entries.Select(entry => entry.Alias));
        Assert.Equal("k8s", entries[0].User);
    }

    [Fact]
    public void BuildsOpenSSHArgumentsCorrectly()
    {
        var groupId = Guid.NewGuid();
        var aliasProfile = new TerminalProfile
        {
            UniqueName = "prod-1", GroupId = groupId, Kind = TerminalKind.Ssh,
            Ssh = new SSHConfig { Host = "prod-web", Port = 2222, Username = "ubuntu", UseSSHConfigAlias = true },
        };
        var aliasSpec = SSHCommandBuilder.BuildLaunchSpec(aliasProfile);
        // macOS runs /usr/bin/ssh; here it is the OpenSSH client the resolver finds, by absolute path.
        Assert.Equal(ExecutablePath.Ssh(), aliasSpec.Executable);
        Assert.True(Path.IsPathFullyQualified(aliasSpec.Executable));
        Assert.Equal("prod-web", aliasSpec.Arguments[^1]);
        Assert.DoesNotContain("-p", aliasSpec.Arguments);

        var customProfile = new TerminalProfile
        {
            UniqueName = "custom-1", GroupId = groupId, Kind = TerminalKind.Ssh,
            Ssh = new SSHConfig
            {
                Host = "10.0.0.5", Port = 2200, Username = "admin", IdentityFile = "~/.ssh/id_custom",
                ProxyJump = "jumpbox", ExtraArgs = ["-A"], UseSSHConfigAlias = false,
            },
        };
        var customSpec = SSHCommandBuilder.BuildLaunchSpec(customProfile);
        Assert.Equal(ExecutablePath.Ssh(), customSpec.Executable);
        Assert.Contains("ConnectTimeout=10", customSpec.Arguments);
        Assert.Contains("ServerAliveInterval=15", customSpec.Arguments);
        Assert.Contains("-p", customSpec.Arguments);
        Assert.Contains("2200", customSpec.Arguments);
        Assert.Contains("-J", customSpec.Arguments);
        Assert.Contains("jumpbox", customSpec.Arguments);
        Assert.Contains("-A", customSpec.Arguments);
        Assert.Equal("admin@10.0.0.5", customSpec.Arguments[^1]);
    }

    [Fact]
    public void DetectsSSHConnectingVsEstablishedSession()
    {
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession(""));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession(
            "The authenticity of host '192.0.2.30' can't be established.\nAre you sure you want to continue connecting (yes/no/[fingerprint])?"));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession("deploy@192.0.2.30's password: "));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession("Permission denied, please try again.\ndeploy@192.0.2.30's password: "));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession(
            "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\nWARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!\nHost key verification failed."));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession("Connection to 192.0.2.31 closed.\n[zdmcpterm: Connection closed (exit code 255)]"));
        Assert.True(SSHConnectionStateDetector.HasEstablishedSession("Welcome to Ubuntu 24.04.1 LTS (GNU/Linux 6.8.0)\ndeploy@db-primary:~$ "));
        Assert.True(SSHConnectionStateDetector.HasEstablishedSession("Last login: Thu Nov 26 16:40:00 2026 from 198.51.100.10"));
    }

    [Fact]
    public void DetectsInteractivePromptsAndFatalSSHErrors()
    {
        Assert.Equal(SSHInteractivePromptKind.Password, SSHConnectionStateDetector.DetectInteractivePrompt("root@192.0.2.31's password: "));
        Assert.Equal(SSHInteractivePromptKind.HostKeyVerification,
            SSHConnectionStateDetector.DetectInteractivePrompt("Are you sure you want to continue connecting (yes/no/[fingerprint])?"));
        Assert.Equal(SSHInteractivePromptKind.Passphrase,
            SSHConnectionStateDetector.DetectInteractivePrompt("Enter passphrase for key '/Users/test/.ssh/id_ed25519':"));
        Assert.Equal(SSHInteractivePromptKind.Otp, SSHConnectionStateDetector.DetectInteractivePrompt("Verification code:"));
        Assert.Null(SSHConnectionStateDetector.DetectInteractivePrompt("root@ubuntu:~# "));

        Assert.Equal(SSHFatalErrorKind.HostKeyChanged,
            SSHConnectionStateDetector.DetectFatalError("WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!\nHost key verification failed."));
        Assert.Equal(SSHFatalErrorKind.PermissionDenied,
            SSHConnectionStateDetector.DetectFatalError("Permission denied (publickey,keyboard-interactive)."));
        Assert.Equal(SSHFatalErrorKind.CouldNotResolveHostname,
            SSHConnectionStateDetector.DetectFatalError("ssh: Could not resolve hostname bad.local: nodename nor servname provided"));
        Assert.Null(SSHConnectionStateDetector.DetectFatalError("ssh: connect to host 192.0.2.31 port 22: Connection refused"));
    }

    // Windows port.

    [Fact]
    public void ReadsFilesAsFoundationDoes()
    {
        using var temp = new TempDirectory();
        var withBom = Path.Combine(temp.Path, "bom");
        File.WriteAllBytes(withBom, [0xEF, 0xBB, 0xBF, .. "Host bom\r\n  HostName bom.example\r\n"u8]);
        var notUtf8 = Path.Combine(temp.Path, "latin1");
        File.WriteAllBytes(notUtf8, [.. "Host a\n User "u8, 0xFF, (byte)'\n']);

        var entry = Assert.Single(SSHConfigParser.ParseFile(withBom));
        Assert.Equal(("bom", "bom.example"), (entry.Alias, entry.HostName));
        Assert.Empty(SSHConfigParser.ParseFile(notUtf8));
        Assert.Empty(SSHConfigParser.ParseFile(temp.Path));
        Assert.Empty(SSHConfigParser.ParseFile(Path.Combine(temp.Path, "missing")));
    }

    [Fact]
    public void FollowsIncludesWithWindowsPaths()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows path syntax");
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "conf.d"));
        File.WriteAllText(Path.Combine(temp.Path, "conf.d", "b.conf"), "Host relative\n");
        var absolute = Path.Combine(temp.Path, "abs.conf");
        File.WriteAllText(absolute, "Host absolute\n");
        var main = Path.Combine(temp.Path, "config");
        File.WriteAllText(main, $"Include conf.d\\*.conf \"{absolute}\"\r\nInclude config\r\nHost main\r\n");

        Assert.Equal(["relative", "absolute", "main"], SSHConfigParser.ParseFile(main).Select(entry => entry.Alias));
    }
}
