using System.Windows;
using System.Windows.Media;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App;

/// <summary>One window with one terminal: the GUI spike (no tabs, no settings).</summary>
internal sealed class MainWindow : Window
{
    private const string AppTitle = "zdmcpterm";
    private readonly TerminalView _view;
    private readonly RenderStats _stats;

    public MainWindow(AppOptions options)
    {
        Title = AppTitle;
        Width = options.Width;
        Height = options.Height;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TextOptions.SetTextRenderingMode(this, options.TextRendering);
        TextOptions.SetTextHintingMode(this, options.TextHinting);

        _stats = new RenderStats(options.LogPath);
        var fonts = new FontSet(options.FontFamily, options.FontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        // A first guess at the grid; the view fits it to its real size once laid out.
        var session = new LocalTerminalSession(new ConPtyStartInfo(options.CommandLine)
        {
            Cols = (ushort)Math.Max(2, (options.Width - 16) / fonts.CellWidth),
            Rows = (ushort)Math.Max(1, (options.Height - 40) / fonts.CellHeight),
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        });
        _stats.Write($"start: {options.CommandLine}; font {fonts.FamilyName} {options.FontSize} dip, cell {fonts.CellWidth:F2}x{fonts.CellHeight:F2}, "
            + $"bundled ConPTY {session.Process.UsesBundledConPty}, WPF render tier {RenderCapability.Tier >> 16}, text {options.TextRendering}/{options.TextHinting}");

        _view = new TerminalView(session, options.FontFamily, options.FontSize, _stats) { Trace = options.Trace };
        _view.TitleChanged += title => Title = string.IsNullOrWhiteSpace(title) ? AppTitle : title;
        _view.Exited += code =>
        {
            Title = $"{Title} [exited {code}]";
            _stats.Write($"exit {code}: {_stats.Summary()}");
            if (options.ExitOnEnd) Close();
        };
        Content = _view;
        Loaded += (_, _) => _view.Focus();
        Closed += (_, _) =>
        {
            _stats.Write($"closed: {_stats.Summary()}");
            _view.Dispose();
        };
    }
}
