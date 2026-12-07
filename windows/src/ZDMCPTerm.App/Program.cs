using System.Diagnostics;
using System.Windows;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var options = AppOptions.Parse(args);
        if (options.Headless is { } grid) return RunHeadless(options, grid.Cols, grid.Rows);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        MainWindow window;
        try
        {
            window = new MainWindow(options);
        }
        catch (TerminalSessionException error)
        {
            MessageBox.Show(error.Message, "zdmcpterm", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
        return app.Run(window);
    }

    /// <summary>The program in the terminal engine with nothing drawn: the baseline for the window's timings.</summary>
    private static int RunHeadless(AppOptions options, ushort cols, ushort rows)
    {
        var stats = new RenderStats(options.LogPath);
        var clock = Stopwatch.StartNew();
        using var session = new LocalTerminalSession(new ConPtyStartInfo(options.CommandLine) { Cols = cols, Rows = rows });
        var code = session.Process.Completion.GetAwaiter().GetResult();
        stats.Write($"headless {cols}x{rows}: {options.CommandLine} exited {code} after {clock.Elapsed.TotalSeconds:F2} s; {RenderStats.CpuSummary(0)}");
        return code;
    }
}
