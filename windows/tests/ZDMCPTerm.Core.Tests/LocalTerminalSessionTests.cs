using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The headless Windows terminal: a real program in a pseudoconsole, read back through libghostty-vt.
/// Skipped on other platforms.
/// </summary>
[SupportedOSPlatform("windows")]
public partial class LocalTerminalSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static readonly string Cmd = Path.Combine(System32, "cmd.exe");
    private static readonly string WindowsPowerShell = Path.Combine(System32, @"WindowsPowerShell\v1.0\powershell.exe");
    private static readonly string Ssh = Path.Combine(System32, @"OpenSSH\ssh.exe");

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    private static ITestOutputHelper? Log => TestContext.Current.TestOutputHelper;

    private static LocalTerminalSession Start(string commandLine, ConPtyFlavor flavor = ConPtyFlavor.Auto, ushort cols = 80, ushort rows = 24)
    {
        var session = new LocalTerminalSession(new ConPtyStartInfo(commandLine)
        {
            Flavor = flavor,
            Cols = cols,
            Rows = rows,
            // PowerShell 7 (which may run this test) puts its own module paths here, and Windows PowerShell
            // then fails to load PSReadLine. The app starts from Explorer and never sees this.
            Environment = new Dictionary<string, string?> { ["PSModulePath"] = null },
        });
        Log?.WriteLine($"started pid {session.Process.ProcessId}, bundled ConPTY: {session.Process.UsesBundledConPty}"
            + (session.Process.BundledFallbackReason is { } reason ? $" (fallback: {reason})" : ""));
        return session;
    }

    private static async Task<string> WaitForScreen(LocalTerminalSession session, Func<string, bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        var screen = "";
        while (clock.Elapsed < Timeout)
        {
            // Unwrapped, so a prompt that wraps at the right edge is still one line.
            screen = session.Engine.ReadAllText(unwrap: true);
            if (condition(screen)) return screen;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"timed out waiting for {what}; the screen was:\n{screen}");
        return screen;
    }

    private static Task<int> WaitForExit(LocalTerminalSession session) => WaitForExit(session.Process);

    private static async Task<int> WaitForExit(ConPtyProcess process)
    {
        try
        {
            return await process.Completion.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail("the program did not exit");
            throw;
        }
    }

    private static bool HasLine(string screen, string line) =>
        screen.Split('\n').Any(candidate => candidate.TrimEnd() == line);

    [Theory]
    [InlineData(ConPtyFlavor.Bundled)]
    [InlineData(ConPtyFlavor.Inbox)]
    public async Task CmdOutputReachesTheScreen(ConPtyFlavor flavor)
    {
        RequireWindows();
        // Wired by hand (as LocalTerminalSession does) to tap the raw bytes from the very first one.
        var raw = new MemoryStream();
        using var engine = new TerminalEngine(80, 24);
        using var process = new ConPtyProcess(new ConPtyStartInfo($"\"{Cmd}\" /d /c echo hello-conpty") { Flavor = flavor });
        engine.ReplyToPty += reply => process.Write(reply);
        process.Output += data =>
        {
            lock (raw) raw.Write(data);
            engine.Feed(data);
        };
        process.Start();

        Assert.Equal(0, await WaitForExit(process));
        var screen = engine.ReadAllText();
        Assert.True(HasLine(screen, "hello-conpty"), $"screen:\n{screen}");
        Assert.Equal(flavor == ConPtyFlavor.Bundled, process.UsesBundledConPty);

        lock (raw)
        {
            // What each ConPTY sends, recorded in docs/WINDOWS_PORT.ko.md.
            Log?.WriteLine($"{flavor} raw output ({raw.Length} bytes): {Escape(raw.ToArray())}");
        }
    }

    [Fact]
    public async Task BundledConPtyRunsOpenConsole()
    {
        RequireWindows();
        var before = Process.GetProcessesByName("OpenConsole").Select(process => process.Id).ToHashSet();
        using var session = Start($"\"{Cmd}\" /d /k", ConPtyFlavor.Bundled);
        await WaitForScreen(session, screen => screen.Contains('>'), "the cmd prompt");
        var started = Process.GetProcessesByName("OpenConsole").Where(process => !before.Contains(process.Id)).ToList();
        foreach (var process in started) Log?.WriteLine($"OpenConsole pid {process.Id}: {TryGetPath(process)}");
        Assert.NotEmpty(started);
        Assert.Contains(started, process =>
            string.Equals(TryGetPath(process), ConPtyProcess.BundledOpenConsolePath, StringComparison.OrdinalIgnoreCase));
        session.Send("exit\r");
        Assert.Equal(0, await WaitForExit(session));
    }

    [Fact]
    public async Task ReportsTheExitCode()
    {
        RequireWindows();
        using var session = Start($"\"{Cmd}\" /d /c exit 7");
        Assert.Equal(7, await WaitForExit(session));
    }

    [Fact]
    public async Task RunsAnInteractivePowerShellCommand()
    {
        RequireWindows();
        using var session = Start($"\"{WindowsPowerShell}\" -NoLogo -NoProfile");
        await WaitForScreen(session, screen => Regex.IsMatch(screen, @"PS [A-Z]:\\[^\n]*> *$"), "the PowerShell prompt");

        session.Send("Write-Output ('zd' + 'term' + 42)\r");
        await WaitForScreen(session, screen => HasLine(screen, "zdterm42"), "the command's output");

        session.Send("exit 3\r");
        Assert.Equal(3, await WaitForExit(session));
    }

    [Fact]
    public async Task KoreanTextRoundTripsThroughThePseudoConsole()
    {
        RequireWindows();
        using var session = Start($"\"{WindowsPowerShell}\" -NoLogo -NoProfile");
        await WaitForScreen(session, screen => Regex.IsMatch(screen, @"PS [A-Z]:\\[^\n]*> *$"), "the PowerShell prompt");
        // Typed as UTF-8 keyboard input, echoed by PSReadLine and printed by the command.
        session.Send("[Console]::OutputEncoding = [Text.Encoding]::UTF8; Write-Output ('한글' + '입력')\r");
        await WaitForScreen(session, screen => HasLine(screen, "한글입력"), "the Korean output");
        session.Send("exit\r");
        await WaitForExit(session);
    }

    /// <summary>
    /// What the engine encodes for a key reaches a console program as that key: ConPTY parses the VT input
    /// back into console key events.
    /// </summary>
    [Theory]
    [InlineData(ConPtyFlavor.Bundled)]
    [InlineData(ConPtyFlavor.Inbox)]
    public async Task ConsoleProgramsReceiveEncodedKeys(ConPtyFlavor flavor)
    {
        RequireWindows();
        const string script = """
            [Console]::TreatControlCAsInput = $true
            Write-Host 'ready'
            $n = 0
            while ($true) {
                $k = [Console]::ReadKey($true)
                $n++
                Write-Host ('K{0}={1}/{2}/{3}' -f $n, $k.Key, [int]$k.KeyChar, ($k.Modifiers -replace ', ', '+'))
            }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var session = Start($"\"{WindowsPowerShell}\" -NoLogo -NoProfile -EncodedCommand {encoded}", flavor);
        await WaitForScreen(session, screen => HasLine(screen, "ready"), "the key reader");

        (KeyInput Key, string Expected)[] keys =
        [
            (new KeyInput(TerminalKey.ArrowUp), "UpArrow/0/0"),
            (new KeyInput(TerminalKey.ArrowRight, KeyModifiers.Control), "RightArrow/0/Control"),
            (new KeyInput(TerminalKey.F5), "F5/0/0"),
            (new KeyInput(TerminalKey.Delete), "Delete/0/0"),
            (new KeyInput(TerminalKey.C, KeyModifiers.Control, "c", 'c'), "C/3/Control"),
            (new KeyInput(TerminalKey.X, KeyModifiers.Alt, "x", 'x'), "X/120/Alt"),
            (new KeyInput(TerminalKey.Enter), "Enter/13/0"),
            (new KeyInput(TerminalKey.Backspace), "Backspace/8/0"),
            (new KeyInput(TerminalKey.Escape), "Escape/27/0"),
            (new KeyInput(TerminalKey.BracketLeft, KeyModifiers.Control, "[", '['), "Escape/27/0"),
        ];
        for (var i = 0; i < keys.Length; i++)
        {
            var line = $"K{i + 1}=";
            session.Send(session.Engine.EncodeKey(keys[i].Key));
            var screen = await WaitForScreen(session, screen => screen.Contains(line), $"key {i + 1} ({keys[i].Key.Key})");
            var got = screen.Split('\n').First(candidate => candidate.StartsWith(line))[line.Length..].TrimEnd();
            Log?.WriteLine($"{keys[i].Key.Key} {keys[i].Key.Modifiers}: sent {Show(session.Engine.EncodeKey(keys[i].Key))}, got {got}");
            Assert.Equal(keys[i].Expected, got);
        }

        // Not asserted, the reason for TerminalEngine.LegacyKeysOnly: what a CSI u sequence (libghostty-vt's
        // own Ctrl+[) turns into. The bundled ConPTY passes on its characters one by one; the inbox one drops it.
        var csiU = "\u001b[91;5u"u8.ToArray();
        session.Send(csiU);
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        var after = session.Engine.ReadAllText(unwrap: true).Split('\n').Where(l => l.StartsWith('K')).Skip(keys.Length);
        Log?.WriteLine($"Ctrl+[ sent {Show(csiU)}, got: {string.Join(" | ", after.Select(l => l.TrimEnd()))}");
        session.Process.Kill();
        await WaitForExit(session);
    }

    private static string Show(byte[] bytes) =>
        string.Concat(bytes.Select(b => b is >= 0x20 and < 0x7f ? ((char)b).ToString() : $"\\x{b:x2}"));

    [Fact]
    public async Task ResizeReachesTheProgram()
    {
        RequireWindows();
        using var session = Start($"\"{WindowsPowerShell}\" -NoLogo -NoProfile", cols: 80, rows: 24);
        await WaitForScreen(session, screen => Regex.IsMatch(screen, @"PS [A-Z]:\\[^\n]*> *$"), "the PowerShell prompt");

        session.Resize(101, 31);
        Assert.Equal(((ushort)101, (ushort)31), session.Engine.Size);
        session.Send("Write-Output \"size=$([Console]::WindowWidth)x$([Console]::WindowHeight)\"\r");
        await WaitForScreen(session, screen => HasLine(screen, "size=101x31"), "the new size");
        session.Send("exit\r");
        await WaitForExit(session);
    }

    [Fact]
    public async Task KillEndsTheWholeProcessTree()
    {
        RequireWindows();
        // cmd starts PowerShell, which prints its own process id and then sleeps.
        using var session = Start($"\"{Cmd}\" /d /c \"\"{WindowsPowerShell}\" -NoLogo -NoProfile -Command \"Write-Output ('child=' + $PID); Start-Sleep 120\"\"");
        var screen = await WaitForScreen(session, screen => ChildPid().IsMatch(screen), "the child's process id");
        var childPid = int.Parse(ChildPid().Match(screen).Groups[1].Value);
        using var child = Process.GetProcessById(childPid);

        session.Process.Kill();
        Assert.Equal(1, await WaitForExit(session));
        await child.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DisposingASessionEndsItsProgram()
    {
        RequireWindows();
        var session = Start($"\"{Cmd}\" /d /k");
        await WaitForScreen(session, screen => screen.Contains('>'), "the cmd prompt");
        using var shell = Process.GetProcessById(session.Process.ProcessId);
        var clock = Stopwatch.StartNew();
        session.Dispose();
        Log?.WriteLine($"dispose took {clock.ElapsedMilliseconds} ms");
        await shell.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// While ssh waits at the host key prompt the terminal is still connecting. macOS decides that a session is
    /// established from each output chunk (a line no pre-authentication phrase explains), so a chunk that splits
    /// a line, or a repaint after a resize that breaks lines at the new width, would end "connecting" too early.
    /// </summary>
    [Theory]
    [InlineData(ConPtyFlavor.Bundled)]
    [InlineData(ConPtyFlavor.Inbox)]
    public async Task SshHostKeyPromptStaysAPromptThroughResizes(ConPtyFlavor flavor)
    {
        RequireWindows();
        Assert.SkipUnless(File.Exists(Ssh), $"no {Ssh}");
        Assert.SkipUnless(CanConnect("127.0.0.1", 22), "no sshd on 127.0.0.1:22");

        // A throwaway known_hosts, so the host key is always new.
        var knownHosts = Path.Combine(Path.GetTempPath(), $"zdmcpterm-known-hosts-{Guid.NewGuid():N}");
        try
        {
            var commandLine = WindowsCommandLine.Build(Ssh,
            [
                "-F", "none",
                "-o", $"UserKnownHostsFile={knownHosts}",
                "-o", $"GlobalKnownHostsFile={knownHosts}",
                "-o", "StrictHostKeyChecking=ask",
                "-o", "BatchMode=no",
                "-p", "22",
                $"{Environment.UserName}@127.0.0.1",
            ]);
            using var session = Start(commandLine, flavor, cols: 60);
            List<(string Chunk, bool Established)> chunks = [];
            // ssh prints nothing before its TCP connection and key exchange, so no chunk comes before this.
            session.Process.Output += data =>
            {
                var established = SSHConnectionStateDetector.HasEstablishedSession(data);
                var escaped = Escape(data.ToArray());
                lock (chunks) chunks.Add((escaped, established));
            };

            await WaitForScreen(session,
                screen => screen.Contains("Are you sure you want to continue connecting", StringComparison.Ordinal),
                "the host key prompt");
            await WaitForQuiet(session);
            AssertStillConnecting(session, chunks, "at the prompt");

            foreach (ushort cols in new ushort[] { 30, 100 })
            {
                var before = session.OutputBuffer.LatestSeq;
                session.Resize(cols, 24);
                await WaitForQuiet(session);
                Log?.WriteLine($"after resizing to {cols}: {Escape(Encoding.UTF8.GetBytes(session.OutputBuffer.Read(before, stripANSI: false).Text))}");
                AssertStillConnecting(session, chunks, $"after resizing to {cols} columns");
            }

            session.Send("no\r");
            Assert.Equal(255, await WaitForExit(session));
            Assert.False(File.Exists(knownHosts) && File.ReadAllText(knownHosts).Contains("127.0.0.1"), "the key was saved after answering no");
        }
        finally
        {
            File.Delete(knownHosts);
        }
    }

    private static void AssertStillConnecting(LocalTerminalSession session, List<(string Chunk, bool Established)> chunks, string when)
    {
        var text = session.OutputBuffer.Read().Text;
        string chunkList;
        lock (chunks) chunkList = string.Join("\n", chunks.Select((chunk, i) => $"  {i} {(chunk.Established ? "ESTABLISHED" : "pre-auth")}: {chunk.Chunk}"));
        Log?.WriteLine($"{when}, chunks:\n{chunkList}");
        Assert.Equal(SSHInteractivePromptKind.HostKeyVerification, SSHConnectionStateDetector.DetectInteractivePrompt(text));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession(text), $"{when}: the output so far was taken for a remote shell");
        lock (chunks) Assert.False(chunks.Any(chunk => chunk.Established), $"{when}: a chunk was taken for a remote shell:\n{chunkList}");
    }

    /// <summary>Waits until the program has written nothing for half a second (at most five seconds).</summary>
    private static async Task WaitForQuiet(LocalTerminalSession session)
    {
        var clock = Stopwatch.StartNew();
        var last = session.OutputBuffer.LatestSeq;
        var quietSince = clock.Elapsed;
        while (clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            var seq = session.OutputBuffer.LatestSeq;
            if (seq != last)
            {
                last = seq;
                quietSince = clock.Elapsed;
            }
            else if (clock.Elapsed - quietSince >= TimeSpan.FromMilliseconds(500))
            {
                return;
            }
        }
    }

    private static bool CanConnect(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(2)) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? TryGetPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Escape(byte[] bytes)
    {
        var builder = new StringBuilder();
        foreach (var rune in Encoding.UTF8.GetString(bytes).EnumerateRunes())
        {
            if (rune.Value == 0x1b) builder.Append("\\e");
            else if (rune.Value == '\r') builder.Append("\\r");
            else if (rune.Value == '\n') builder.Append("\\n");
            else if (rune.Value < 0x20 || rune.Value == 0x7f) builder.Append($"\\x{rune.Value:x2}");
            else builder.Append(rune.ToString());
        }
        return builder.ToString();
    }

    [GeneratedRegex(@"child=(\d+)")]
    private static partial Regex ChildPid();
}
