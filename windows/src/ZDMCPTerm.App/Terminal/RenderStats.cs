using System.Diagnostics;
using System.IO;
using System.Text;

namespace ZDMCPTerm.App.Terminal;

/// <summary>
/// Frame timings on the UI thread: copying the screen (capture) and rebuilding row drawings (draw). WPF's
/// render thread, which rasterizes the glyphs, is not in them; the process and per-thread CPU times in the
/// summary are. Written to a log, for deciding whether retained-mode drawing is fast enough or the terminal
/// needs its own glyph-atlas surface.
/// </summary>
internal sealed partial class RenderStats(string? logPath)
{
    private readonly List<double> _frames = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _capture;
    private double _draw;
    private long _rowsDrawn;
    private int _fullFrames;
    private int _slowest;
    private string _grid = "";

    /// <summary>The OS thread that created this: the UI thread.</summary>
    private readonly uint _uiThread = GetCurrentThreadId();

    /// <summary>
    /// CPU time of this whole process (UI, WPF render and reader threads), for comparing against <c>--headless</c>,
    /// and of its busiest threads, the UI thread marked.
    /// </summary>
    public string ProcessCpu() => CpuSummary(_uiThread);

    public static string CpuSummary(uint uiThread)
    {
        using var process = Process.GetCurrentProcess();
        var threads = process.Threads.Cast<ProcessThread>()
            .Select(t => (t.Id, Seconds: Seconds(t)))
            .OrderByDescending(t => t.Seconds)
            .Take(4)
            .Select(t => $"{(t.Id == uiThread ? "ui" : "#" + t.Id)} {t.Seconds:F2}");
        return $"process cpu {process.TotalProcessorTime.TotalSeconds:F2} s (threads {string.Join(", ", threads)})";

        static double Seconds(ProcessThread thread)
        {
            try { return thread.TotalProcessorTime.TotalSeconds; }
            catch (InvalidOperationException) { return 0; } // the thread ended
        }
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    public void Record(long captureTicks, long drawTicks, int rowsDrawn, int cols, int rows)
    {
        var capture = Stopwatch.GetElapsedTime(0, captureTicks).TotalMilliseconds;
        var draw = Stopwatch.GetElapsedTime(0, drawTicks).TotalMilliseconds;
        if (_frames.Count == 0 || capture + draw > _frames[_slowest]) _slowest = _frames.Count;
        _frames.Add(capture + draw);
        _capture += capture;
        _draw += draw;
        _rowsDrawn += rowsDrawn;
        if (rowsDrawn == rows) _fullFrames++;
        _grid = $"{cols}x{rows}";
    }

    public string Summary()
    {
        if (_frames.Count == 0) return "no frames";
        var sorted = _frames.Order().ToArray();
        double Percentile(double p) => sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
        var seconds = _clock.Elapsed.TotalSeconds;
        return new StringBuilder()
            .Append($"grid {_grid}, {_frames.Count} frames in {seconds:F1} s ({_frames.Count / seconds:F1}/s), ")
            .Append($"{_fullFrames} full; rows drawn {_rowsDrawn}; ")
            .Append($"ms/frame avg {_frames.Average():F2} p50 {Percentile(0.5):F2} p95 {Percentile(0.95):F2} ")
            .Append($"max {sorted[^1]:F2} (frame #{_slowest + 1}); ")
            .Append($"capture avg {_capture / _frames.Count:F2}, draw avg {_draw / _frames.Count:F2}; {ProcessCpu()}")
            .ToString();
    }

    public void Write(string line)
    {
        if (logPath is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
        File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
    }
}
