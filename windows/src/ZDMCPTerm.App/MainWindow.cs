using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App;

/// <summary>
/// One window with one terminal session from a <see cref="SessionManager"/> on this window's thread: the GUI spike
/// (no tabs, no settings). Ctrl+Shift+R starts the session's program again, as ⌘R does on macOS.
/// </summary>
internal sealed class MainWindow : Window
{
    private const string AppTitle = "zdmcpterm";
    private readonly SessionManager _sessions;
    private readonly TerminalProfile _profile;
    private readonly TerminalSessionController _controller;
    private readonly TerminalView _view;
    private readonly RenderStats _stats;
    private readonly bool _exitOnEnd;
    private bool _wasRunning;

    /// <exception cref="TerminalSessionException">The shell could not be started.</exception>
    public MainWindow(AppOptions options)
    {
        Title = AppTitle;
        Width = options.Width;
        Height = options.Height;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TextOptions.SetTextRenderingMode(this, options.TextRendering);
        TextOptions.SetTextHintingMode(this, options.TextHinting);
        _exitOnEnd = options.ExitOnEnd;

        _stats = new RenderStats(options.LogPath);
        // The window is made before Application.Run installs the dispatcher's context, so it is made here.
        _sessions = new SessionManager(new DispatcherSynchronizationContext(Dispatcher));
        _profile = new TerminalProfile
        {
            UniqueName = "spike",
            Kind = TerminalKind.Local,
            LocalShell = options.Shell,
            StartupCommand = options.StartupCommand,
        };
        try
        {
            _controller = _sessions.CreateAndStartSession(_profile);
        }
        catch
        {
            _sessions.Dispose();
            throw;
        }
        _wasRunning = _controller.Status.IsActive;
        var fonts = new FontSet(options.FontFamily, options.FontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        _stats.Write($"start: {options.Shell ?? DefaultShell.Path()}, startup '{options.StartupCommand}'; font {fonts.FamilyName} {options.FontSize} dip, "
            + $"cell {fonts.CellWidth:F2}x{fonts.CellHeight:F2}, ConPTY {_controller.Flavor}, WPF render tier {RenderCapability.Tier >> 16}, "
            + $"text {options.TextRendering}/{options.TextHinting}");

        _view = new TerminalView(_controller, options.FontFamily, options.FontSize, _stats) { Trace = options.Trace };
        _controller.Changed += OnSessionChanged;
        Content = _view;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) => _view.Focus();
        Closed += (_, _) =>
        {
            _stats.Write($"closed: {_stats.Summary()}");
            _controller.Changed -= OnSessionChanged;
            _view.Dispose();
            _sessions.Dispose();
        };
        UpdateTitle();
    }

    private void OnSessionChanged()
    {
        UpdateTitle();
        var running = _controller.Status.IsActive;
        if (_wasRunning && !running)
        {
            var code = _controller.Status is TerminalSessionStatus.Disconnected { Code: { } exit } ? exit.ToString() : "none";
            _stats.Write($"exit {code}: {_stats.Summary()}");
            // Not from inside the session's event: closing disposes the session.
            if (_exitOnEnd) Dispatcher.BeginInvoke(Close);
        }
        _wasRunning = running;
    }

    private void UpdateTitle()
    {
        var title = _controller.CustomTitle ?? _controller.DynamicTitle ?? AppTitle;
        Title = _controller.Status is TerminalSessionStatus.Disconnected { Code: var code }
            ? $"{title} [exited{(code is { } exit ? $" {exit}" : "")}]"
            : title;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key != Key.R || Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift)) return;
        e.Handled = true;
        try
        {
            _sessions.Reconnect(_controller.SessionId, _profile);
        }
        catch (TerminalSessionException error)
        {
            _controller.AppendSystemNotice(error.Message, "31");
        }
    }
}
