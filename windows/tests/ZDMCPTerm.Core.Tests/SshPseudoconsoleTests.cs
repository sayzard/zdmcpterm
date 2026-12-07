using System.Runtime.Versioning;
using System.Text;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// An SSH terminal end to end, without a server: the launch spec runs Windows' ssh.exe in a narrow pseudoconsole,
/// and what comes out is read the way the app reads it (the output buffer and the connection state detector).
/// The detector looks for phrases in lines, so this shows whether the pseudoconsole breaks a long line where the
/// window wraps it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SshPseudoconsoleTests
{
    private static ITestOutputHelper? Log => TestContext.Current.TestOutputHelper;

    [Theory]
    [InlineData(ConPtyFlavor.Bundled)]
    [InlineData(ConPtyFlavor.Inbox)]
    public async Task AnUnknownHostIsReportedAsAFatalError(ConPtyFlavor flavor)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");
        Assert.SkipUnless(ExecutablePath.Ssh() is not null, "no OpenSSH client");

        // Longer than the 30-column window: the error line wraps twice.
        var host = $"zdmcpterm-{new string('x', 40)}.invalid";
        var spec = SSHCommandBuilder.BuildLaunchSpec(new TerminalProfile
        {
            UniqueName = "unresolvable", Kind = TerminalKind.Ssh,
            Ssh = new SSHConfig { Host = host, ExtraArgs = ["-F", "none"], UseSSHConfigAlias = false },
        });
        var buffer = new OutputRingBuffer();
        var raw = new MemoryStream();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outputTimes = new List<string>();
        using var process = new ConPtyProcess(ConPtyStartInfo.ForLaunch(spec) with { Cols = 30, Rows = 10, Flavor = flavor });
        process.Output += data =>
        {
            buffer.Append(data);
            lock (raw)
            {
                raw.Write(data);
                outputTimes.Add($"{clock.ElapsedMilliseconds} ms: {data.Length} bytes");
            }
        };
        process.Start();

        var exitCode = await process.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var text = buffer.Read().Text;
        byte[] bytes;
        lock (raw) bytes = raw.ToArray();
        Log?.WriteLine($"bundled ConPTY: {process.UsesBundledConPty}, exit {exitCode} after {clock.ElapsedMilliseconds} ms");
        lock (raw) Log?.WriteLine($"output: {string.Join(", ", outputTimes)}");
        Log?.WriteLine($"raw: {Escape(bytes)}");
        Log?.WriteLine($"text: {Escape(Encoding.UTF8.GetBytes(text))}");

        Assert.Equal(255, exitCode);
        Assert.Equal(SSHFatalErrorKind.CouldNotResolveHostname, SSHConnectionStateDetector.DetectFatalError(text));
        Assert.False(SSHConnectionStateDetector.HasEstablishedSession(bytes), "the error output was taken for a remote shell");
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
}
