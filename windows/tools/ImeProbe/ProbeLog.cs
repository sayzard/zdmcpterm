using System.Diagnostics;
using System.IO;
using System.Text;

namespace ZDMCPTerm.Tools.ImeProbe;

/// <summary>Timestamped lines to a UTF-8 file, flushed per line, and the last lines for the window.</summary>
internal sealed class ProbeLog : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly StreamWriter _file;
    private readonly Queue<string> _recent = new();

    public ProbeLog(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _file = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public event Action? Changed;

    public void Write(string source, string text)
    {
        string line;
        lock (_gate)
        {
            line = $"{_clock.Elapsed.TotalMilliseconds,9:0.0} {source,-4} {text}";
            _file.WriteLine(line);
            _recent.Enqueue(line);
            while (_recent.Count > 60) _recent.Dequeue();
        }
        Changed?.Invoke();
    }

    public string[] Recent()
    {
        lock (_gate) return [.. _recent];
    }

    public static string Show(string? text)
    {
        if (text is null) return "null";
        var builder = new StringBuilder("\"");
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7f) builder.Append($"\\x{(int)c:x2}");
            else builder.Append(c);
        }
        return builder.Append('"').ToString();
    }

    public void Dispose()
    {
        lock (_gate) _file.Dispose();
    }
}
