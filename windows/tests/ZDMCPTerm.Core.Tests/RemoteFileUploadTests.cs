using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of <c>Tests/ZDMCPTermCoreTests/RemoteFileUploadTests.swift</c> without the shared connection, which Windows'
/// OpenSSH lacks. The end-to-end tests run when <c>ZD_E2E_SSH_HOST</c> (<c>user@host</c>, key login) is set, with
/// <c>ZD_E2E_SSH_PORT</c> when the host is not on 22.
/// </summary>
public sealed class RemoteFileUploadTests
{
    private static string? E2EHost => Environment.GetEnvironmentVariable("ZD_E2E_SSH_HOST");

    private static int? E2EPort =>
        int.TryParse(Environment.GetEnvironmentVariable("ZD_E2E_SSH_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;

    private static TerminalProfile Ssh(SSHConfig ssh, string name = "box") =>
        new() { UniqueName = name, GroupId = Guid.NewGuid(), Kind = TerminalKind.Ssh, Ssh = ssh };

    /// <summary>Runs the preparation script with <c>/bin/sh</c> here, as the remote host would, with <paramref name="home"/> as <c>$HOME</c>.</summary>
    private static Task<RemoteFileUploader.CommandResult> RunPreparation(string directory, string[] names, string home) =>
        RemoteFileUploader.RunAsync("/usr/bin/env", [$"HOME={home}", "/bin/sh", "-c", RemoteFileUpload.PreparationScript],
            RemoteFileUpload.PreparationInput(directory, names), TestContext.Current.CancellationToken);

    // ---- Preparation script ----

    [Fact]
    public void PreparationScriptIsTheMacOSScript()
    {
        // SHA-256 of the script the macOS app joins (Sources/ZDMCPTermCore/SSH/RemoteFileUpload.swift).
        Assert.Equal("ab8f7591601e471632839fa277ceb7d3a8da027fe1974ebf17dda1d45899b838",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RemoteFileUpload.PreparationScript))));
    }

    [Fact]
    public void PreparationScriptIsOneLineWithoutCharactersALoginShellWouldChange()
    {
        var script = RemoteFileUpload.PreparationScript;
        Assert.DoesNotContain("'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("!", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreparationCreatesTheDirectoryUnderHomeAndKeepsFreeNames()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "runs the script with a local /bin/sh");
        using var home = new TempDirectory();

        var result = await RunPreparation("~/up loads/한글", ["a b.txt", "notes"], home.Path);

        Assert.True(result.ExitCode == 0, result.ErrorOutput);
        var preparation = RemoteFileUpload.ParsePreparationOutput(result.Output, 2);
        var expected = Path.Combine(home.Path, "up loads", "한글");
        Assert.Equal(new DirectoryInfo(expected).ResolveLinkTarget(true)?.FullName ?? expected,
            new DirectoryInfo(preparation.RemoteDirectory).ResolveLinkTarget(true)?.FullName ?? preparation.RemoteDirectory);
        Assert.Equal(["a b.txt", "notes"], preparation.RemoteNames);
        Assert.True(Directory.Exists(expected));
    }

    [Fact]
    public async Task PreparationNeverPicksATakenName()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "runs the script with a local /bin/sh");
        using var home = new TempDirectory();
        var target = Path.Combine(home.Path, "target");
        Directory.CreateDirectory(target);
        foreach (var existing in new[] { "notes.txt", "notes-1.txt", ".env", "README", "-n" }) File.WriteAllBytes(Path.Combine(target, existing), []);

        string[] names = ["notes.txt", "notes.txt", ".env", "README", "a.tar.gz", "a.tar.gz", "-n", "it's *.md"];
        var result = await RunPreparation(target, names, home.Path);

        Assert.True(result.ExitCode == 0, result.ErrorOutput);
        Assert.Equal(["notes-2.txt", "notes-3.txt", ".env-1", "README-1", "a.tar.gz", "a.tar-1.gz", "-n-1", "it's *.md"],
            RemoteFileUpload.ParsePreparationOutput(result.Output, names.Length).RemoteNames);
    }

    [Fact]
    public void PreparationOutputSkipsLoginNoiseAndRejectsUnsafeResults()
    {
        Assert.Equal(new RemoteFileUpload.Preparation("/home/me/x", ["a.txt"]),
            RemoteFileUpload.ParsePreparationOutput("Welcome to the host\nZDMCPTERM-UPLOAD-1\n/home/me/x\na.txt\n", 1));
        // A login that ends lines with CR LF.
        Assert.Equal(new RemoteFileUpload.Preparation("/x", ["a"]),
            RemoteFileUpload.ParsePreparationOutput("hi\r\nZDMCPTERM-UPLOAD-1\r\n/x\r\na\r\n", 1));

        foreach (var (output, count) in new[]
                 {
                     ("no marker\n", 0),
                     ("ZDMCPTERM-UPLOAD-1\nrelative/dir\na\n", 1),
                     ("ZDMCPTERM-UPLOAD-1\n/x\u001b[2J\na\n", 1),
                     ("ZDMCPTERM-UPLOAD-1\n/x\n../a\n", 1),
                     ("ZDMCPTERM-UPLOAD-1\n/x\na\n", 2),
                 })
        {
            var error = Assert.Throws<RemoteUploadException>(() => RemoteFileUpload.ParsePreparationOutput(output, count));
            Assert.Equal(RemoteUploadError.UnexpectedPreparationOutput, error.Error);
        }
    }

    [Fact]
    public void PreparationInputRejectsLinesThatWouldSplit()
    {
        Assert.Equal(RemoteUploadError.InvalidRemoteDirectory,
            Assert.Throws<RemoteUploadException>(() => RemoteFileUpload.PreparationInput("  ", ["a"])).Error);
        Assert.Equal(RemoteUploadError.InvalidRemoteDirectory,
            Assert.Throws<RemoteUploadException>(() => RemoteFileUpload.PreparationInput("/tmp\n/etc", ["a"])).Error);
        var name = Assert.Throws<RemoteUploadException>(() => RemoteFileUpload.PreparationInput("/tmp", ["a\nb"]));
        Assert.Equal(RemoteUploadError.InvalidFileName, name.Error);
        Assert.Contains("a\nb", name.Message, StringComparison.Ordinal);

        var data = RemoteFileUpload.PreparationInput(" ~/x ", ["a b", "한글"]);
        // UTF-8 without a byte order mark, LF line ends: what sh reads on the host.
        Assert.Equal(Encoding.UTF8.GetBytes("~/x\na b\n한글\n"), data);
    }

    // ---- Commands ----

    [Fact]
    public void ConnectionOfAConfigAliasKeepsTheAliasAndSharedOptions()
    {
        var connection = RemoteFileUpload.Connection.ForProfile(Ssh(new SSHConfig
        {
            Host = "prod-web", Port = 2222, Username = "ignored", ExtraArgs = ["-A", "-p", "2200", "-oUser=deploy"], UseSSHConfigAlias = true,
        }, "prod"));

        Assert.Equal("prod-web", connection.Destination);
        Assert.Equal(2200, connection.Port);
        Assert.Equal(["-o", "User=deploy"], connection.Options);

        var prepare = RemoteFileUpload.PreparationArguments(connection);
        Assert.Equal(["-T", "--", "prod-web", "sh", "-c", $"'{RemoteFileUpload.PreparationScript}'"], prepare.TakeLast(6));
        Assert.Contains("BatchMode=yes", prepare);
        Assert.DoesNotContain(prepare, arg => arg.StartsWith("Control", StringComparison.Ordinal));
        Assert.Equal("2200", prepare[prepare.IndexOf("-p") + 1]);
    }

    [Fact]
    public void ConnectionOfAnExplicitHostUsesItsFields()
    {
        var connection = RemoteFileUpload.Connection.ForProfile(Ssh(new SSHConfig
        {
            Host = "10.0.0.5", Port = 2200, Username = "admin", IdentityFile = @"C:\keys\id", ProxyJump = "jump",
            ExtraArgs = ["-tt", "-L", "8080:localhost:80", "-C"], UseSSHConfigAlias = false,
        }));

        Assert.Equal("admin@10.0.0.5", connection.Destination);
        Assert.Equal(2200, connection.Port);
        Assert.Equal(["-i", @"C:\keys\id", "-J", "jump", "-C"], connection.Options);

        var copy = new RemoteFileUpload.FileCopy(@"C:\Users\me\a b 'q'.png", "a b 'q'.png", false);
        var args = RemoteFileUpload.CopyArguments(connection, copy, "/home/admin/x y");
        Assert.Equal("-p", args[0]);
        Assert.DoesNotContain("-r", args);
        Assert.Equal("2200", args[args.IndexOf("-P") + 1]);
        Assert.Equal(["--", @"C:\Users\me\a b 'q'.png", "admin@10.0.0.5:/home/admin/x y/a b 'q'.png"], args.TakeLast(3));

        var folder = new RemoteFileUpload.FileCopy(@"C:\tmp\dir", "dir", true);
        Assert.Contains("-r", RemoteFileUpload.CopyArguments(connection, folder, "/x/"));
        Assert.Equal("admin@10.0.0.5:/x/dir", RemoteFileUpload.CopyArguments(connection, folder, "/x/")[^1]);
    }

    [Fact]
    public void SshOptionsTranslateToScp()
    {
        var (options, port, user) = RemoteFileUpload.SharedOptions(
            ["-o", "StrictHostKeyChecking=no", "-F", "/cfg", "-l", "bob", "-p2022", "-At", "-4v", "-D", "1080", "-N", "--", "-x"]);
        Assert.Equal(["-o", "StrictHostKeyChecking=no", "-F", "/cfg", "-4v"], options);
        Assert.Equal(2022, port);
        Assert.Equal("bob", user);
    }

    [Fact]
    public void PasteTextEscapesEachPathLikeADroppedFile()
    {
        Assert.Equal(@"/home/me/a\ b.png /x/\(1\).txt", RemoteFileUpload.PasteText(["/home/me/a b.png", "/x/(1).txt"]));
    }

    [Fact]
    public void LocalNameIsTheLastPartOfAFileOrFolder()
    {
        Assert.Equal("a b.txt", RemoteFileUpload.LocalName(Path.Combine(Path.GetTempPath(), "a b.txt")));
        Assert.Equal("dir", RemoteFileUpload.LocalName(Path.Combine(Path.GetTempPath(), "dir") + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void ReadsTheDirectoryOfAWorkingDirectoryReport()
    {
        Assert.Equal("/home/me/a b", RemoteFileUpload.DirectoryFromReport("file://other-host/home/me/a%20b"));
        Assert.Equal("/home/me/한글", RemoteFileUpload.DirectoryFromReport("file://h/home/me/%ED%95%9C%EA%B8%80"));
        Assert.Equal("/srv", RemoteFileUpload.DirectoryFromReport("kitty-shell-cwd://h/srv"));
        Assert.Equal("/tmp", RemoteFileUpload.DirectoryFromReport("/tmp"));
        Assert.Null(RemoteFileUpload.DirectoryFromReport(""));
        Assert.Null(RemoteFileUpload.DirectoryFromReport("file://h"));
        Assert.Null(RemoteFileUpload.DirectoryFromReport("file://h/a%2"));
        Assert.Null(RemoteFileUpload.DirectoryFromReport("file://h/a%0Ab"));
        Assert.Null(RemoteFileUpload.DirectoryFromReport("file://h/%FF"));
        Assert.Null(RemoteFileUpload.DirectoryFromReport("relative/dir"));
    }

    [Fact]
    public void ErrorSummaryKeepsOpenSSHsLastLines()
    {
        var result = new RemoteFileUploader.CommandResult(255, "",
            "** WARNING: connection is not using a post-quantum key exchange algorithm.\r\n** This session may be vulnerable\r\nuser@host: Permission denied (publickey,password).\r\n");
        Assert.Equal("user@host: Permission denied (publickey,password).", result.ErrorSummary);
        Assert.Equal("exit 1", new RemoteFileUploader.CommandResult(1, "", " \n").ErrorSummary);
    }

    // ---- Dropped local paths ----

    [Fact]
    public void LocalShellSyntaxComesFromTheShellsName()
    {
        Assert.Equal(LocalShellSyntax.PowerShell, DroppedPaths.SyntaxOf(@"C:\Program Files\PowerShell\7\pwsh.exe"));
        Assert.Equal(LocalShellSyntax.PowerShell, DroppedPaths.SyntaxOf(@"C:\Windows\System32\WindowsPowerShell\v1.0\PowerShell.exe"));
        Assert.Equal(LocalShellSyntax.Posix, DroppedPaths.SyntaxOf(@"C:\Program Files\Git\bin\bash.exe"));
        Assert.Equal(LocalShellSyntax.Posix, DroppedPaths.SyntaxOf(@"C:\Windows\System32\wsl.exe"));
        Assert.Equal(LocalShellSyntax.Cmd, DroppedPaths.SyntaxOf(@"C:\Windows\System32\cmd.exe"));
        Assert.Equal(LocalShellSyntax.Cmd, DroppedPaths.SyntaxOf(null));
    }

    [Fact]
    public void DroppedPathsAreQuotedForTheShell()
    {
        string[] paths = [@"C:\Users\me\plain.txt", @"C:\Users\me\a b's $x.txt"];
        Assert.Equal(@"C:\Users\me\plain.txt ""C:\Users\me\a b's $x.txt""", DroppedPaths.Text(paths, LocalShellSyntax.Cmd));
        Assert.Equal(@"C:\Users\me\plain.txt 'C:\Users\me\a b''s $x.txt'", DroppedPaths.Text(paths, LocalShellSyntax.PowerShell));
        // A POSIX shell takes a backslash as an escape, so every Windows path is quoted there.
        Assert.Equal(@"'C:\Users\me\plain.txt' 'C:\Users\me\a b'\''s $x.txt'", DroppedPaths.Text(paths, LocalShellSyntax.Posix));
        Assert.Equal("'C:\\a\u2019\u2019b'", DroppedPaths.Quoted("C:\\a\u2019b", LocalShellSyntax.PowerShell));
        Assert.Equal(@"""C:\100%.txt""", DroppedPaths.Quoted(@"C:\100%.txt", LocalShellSyntax.Cmd));
        // A path that would break the line is left out.
        Assert.Equal("C:\\x", DroppedPaths.Text(["C:\\x", "C:\\a\nb"], LocalShellSyntax.Cmd));
    }

    [Fact]
    public void PasteIsBracketedOnlyWhenTheProgramAsked()
    {
        Assert.Equal(Encoding.UTF8.GetBytes("a b"), DroppedPaths.PasteBytes("a b", bracketed: false));
        // An escape in the text cannot end the paste early.
        Assert.Equal(Encoding.UTF8.GetBytes("\u001b[200~/x[201~\u001b[201~"), DroppedPaths.PasteBytes("/x\u001b[201~", bracketed: true));
    }

    // ---- End to end ----

    [Fact]
    public async Task UploadsToARealHost()
    {
        Assert.SkipWhen(E2EHost is null, "set ZD_E2E_SSH_HOST (user@host with key login) to run");
        Assert.SkipWhen(ExecutablePath.Ssh() is null, "no OpenSSH client");
        var token = TestContext.Current.CancellationToken;
        using var local = new TempDirectory();
        var file = Path.Combine(local.Path, "a b 한글 'q'.txt");
        File.WriteAllText(file, "hello");
        var folder = Path.Combine(local.Path, "dir x");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "in.txt"), "1");

        var remoteDirectory = $"/tmp/zdmcpterm-e2e-{Guid.NewGuid().ToString("N")[..8]}";
        var connection = RemoteFileUpload.Connection.ForProfile(Ssh(new SSHConfig
        {
            Host = E2EHost!, Port = E2EPort ?? 22, ExtraArgs = ValueList<string>.Empty, UseSSHConfigAlias = false,
        }));
        var uploader = RemoteFileUploader.ForTerminals();
        List<int> counts = [];

        var first = await uploader.UploadAsync([file, folder], remoteDirectory, connection, counts.Add, token);
        var second = await uploader.UploadAsync([file], remoteDirectory, connection, null, token);

        Assert.Equal([$"{remoteDirectory}/a b 한글 'q'.txt", $"{remoteDirectory}/dir x"], first);
        Assert.Equal([$"{remoteDirectory}/a b 한글 'q'-1.txt"], second);
        Assert.Equal([1, 2], counts);
        var check = await RemoteFileUploader.RunAsync(uploader.SshPath,
            [.. connection.CommonOptions(), "-p", (E2EPort ?? 22).ToString(CultureInfo.InvariantCulture), "--", connection.Destination,
             $"cat '{remoteDirectory}/dir x/in.txt'; echo; ls '{remoteDirectory}' | wc -l; rm -rf '{remoteDirectory}'"],
            null, token);
        Assert.True(check.ExitCode == 0, check.ErrorOutput);
        Assert.Equal(["1", "3"], check.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()));
    }

    [Fact]
    public async Task AHostThatRefusesTheKeyFailsWithOpenSSHsMessage()
    {
        Assert.SkipWhen(E2EHost is null, "set ZD_E2E_SSH_HOST (user@host with key login) to run");
        Assert.SkipWhen(ExecutablePath.Ssh() is null, "no OpenSSH client");
        var connection = RemoteFileUpload.Connection.ForProfile(Ssh(new SSHConfig
        {
            Host = E2EHost!, Port = E2EPort ?? 22, UseSSHConfigAlias = false,
            ExtraArgs = ["-o", "PubkeyAuthentication=no", "-o", "IdentityAgent=none"],
        }));
        using var local = new TempDirectory();
        var file = Path.Combine(local.Path, "a.txt");
        File.WriteAllText(file, "x");

        var error = await Assert.ThrowsAsync<RemoteUploadException>(() =>
            RemoteFileUploader.ForTerminals().UploadAsync([file], "/tmp", connection, null, TestContext.Current.CancellationToken));

        Assert.Equal(RemoteUploadError.PreparationFailed, error.Error);
        Assert.Contains("Permission denied", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A working directory a remote shell reports (OSC 7) reaches the engine through the pseudoconsole, so the upload
    /// dialog can start in the remote shell's folder.
    /// </summary>
    [Theory]
    [InlineData(ConPtyFlavor.Bundled)]
    [InlineData(ConPtyFlavor.Inbox)]
    [SupportedOSPlatform("windows")]
    public async Task ARemoteWorkingDirectoryReportReachesTheEngine(ConPtyFlavor flavor)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");
        Assert.SkipWhen(E2EHost is null, "set ZD_E2E_SSH_HOST (user@host with key login) to run");
        var ssh = ExecutablePath.Ssh();
        Assert.SkipWhen(ssh is null, "no OpenSSH client");
        var spec = new ProcessLaunchSpec(ssh!,
            ["-o", "BatchMode=yes", "-p", (E2EPort ?? 22).ToString(CultureInfo.InvariantCulture), "-tt", "--", E2EHost!,
             @"printf '\033]7;file://remote-host/tmp/zd%%20osc7\007'; sleep 2"],
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? "", StringComparer.OrdinalIgnoreCase),
            null);
        using var engine = new TerminalEngine(80, 24);
        using var process = new ConPtyProcess(ConPtyStartInfo.ForLaunch(spec) with { Cols = 80, Rows = 24, Flavor = flavor });
        var gate = new object();
        var raw = new StringBuilder();
        process.Output += data =>
        {
            lock (gate)
            {
                engine.Feed(data);
                raw.Append(Encoding.UTF8.GetString(data).Replace("\u001b", "\\e", StringComparison.Ordinal).Replace("\u0007", "\\a", StringComparison.Ordinal));
            }
        };
        // As in the app: the engine answers the pseudoconsole's queries (device attributes), which it waits for.
        engine.ReplyToPty += reply => process.Write(reply);
        process.Start();
        var exitCode = await process.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        string uri;
        lock (gate) uri = engine.WorkingDirectoryUri;
        lock (gate) TestContext.Current.TestOutputHelper?.WriteLine($"{flavor}: exit {exitCode}, '{uri}' raw: {raw}");
        Assert.Equal("/tmp/zd osc7", RemoteFileUpload.DirectoryFromReport(uri));
    }
}
