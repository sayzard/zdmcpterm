using System.Runtime.Versioning;
using System.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// A program in a pseudoconsole wired to a <see cref="TerminalEngine"/>: output feeds the engine, and the
/// engine's answers to terminal queries (device attributes, cursor position) go back to the program.
/// The UI draws <see cref="Engine"/>; MCP reads it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LocalTerminalSession : IDisposable
{
    /// <param name="outputBuffer">
    /// Where the output goes; a session that restarts its program passes the same buffer so sequence numbers carry on.
    /// </param>
    /// <param name="onOutput">Sees every chunk of output after the buffer has it, on the reader thread.</param>
    public LocalTerminalSession(
        ConPtyStartInfo info,
        nuint maxScrollbackLines = 10_000,
        OutputRingBuffer? outputBuffer = null,
        PtyOutputHandler? onOutput = null)
    {
        OutputBuffer = outputBuffer ?? new OutputRingBuffer();
        Engine = new TerminalEngine(info.Cols, info.Rows, maxScrollbackLines) { LegacyKeysOnly = true };
        Process = new ConPtyProcess(info);
        // Write only queues, so answering from inside Feed (on the reader thread) cannot block it.
        Engine.ReplyToPty += reply => Process.Write(reply);
        Process.Output += data =>
        {
            OutputBuffer.Append(data);
            onOutput?.Invoke(data);
            Engine.Feed(data);
            OutputReceived?.Invoke();
        };
        try
        {
            Process.Start();
        }
        catch
        {
            Process.Dispose();
            Engine.Dispose();
            throw;
        }
    }

    public TerminalEngine Engine { get; }

    public ConPtyProcess Process { get; }

    /// <summary>Everything the program wrote, as the pseudoconsole sent it: what MCP reads, as on macOS.</summary>
    public OutputRingBuffer OutputBuffer { get; }

    /// <summary>The engine has new content to draw. Raised on the reader thread.</summary>
    public event Action? OutputReceived;

    public void Send(ReadOnlySpan<byte> input) => Process.Write(input);

    public void Send(string text) => Process.Write(Encoding.UTF8.GetBytes(text));

    public void Resize(ushort cols, ushort rows)
    {
        Engine.Resize(cols, rows);
        Process.Resize(cols, rows);
    }

    public void Dispose()
    {
        // The process first, so the reader stops feeding the engine before the engine goes away.
        Process.Dispose();
        Engine.Dispose();
    }
}
