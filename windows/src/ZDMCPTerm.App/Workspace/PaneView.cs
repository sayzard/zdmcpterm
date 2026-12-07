using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// One pane of a tab (macOS <c>TerminalPaneView</c>): a header with the session's status, names and buttons, the
/// session's <see cref="TerminalView"/>, and a banner when the program has exited or is being reconnected.
/// The terminal view belongs to the window, which moves it between panes; a pane only shows it.
/// </summary>
internal sealed class PaneView : Border, IDisposable
{
    private readonly AppCoordinator _coordinator;
    private readonly Guid _sessionId;
    private readonly TerminalSessionController? _controller;
    private readonly Border _header = new() { Padding = new Thickness(8, 3, 4, 3) };
    private readonly Ellipse _dot = new() { Width = 7, Height = 7, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _profileName = Caption();
    private readonly TextBlock _index = Chip(Palette.Accent);
    private readonly TextBlock _group = Chip(Palette.Accent);
    private readonly Border _terminalHost = new();
    private readonly Border _banner = new()
    {
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(12, 0, 12, 10),
        Padding = new Thickness(12, 8, 8, 8),
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        Background = Palette.Banner,
    };
    private bool _disposed;

    public PaneView(AppCoordinator coordinator, Guid tabId, Guid paneId, Guid sessionId)
    {
        _coordinator = coordinator;
        TabId = tabId;
        PaneId = paneId;
        _sessionId = sessionId;
        _controller = coordinator.Sessions.Controller(sessionId);
        BorderThickness = new Thickness(1.5);

        var shortId = new Button
        {
            Content = $"#{_controller?.ShortSessionId ?? sessionId.ToString()[..8]}",
            Style = Palette.FlatButton,
            Foreground = Palette.Secondary,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10,
            Padding = new Thickness(4, 0, 4, 0),
            ToolTip = L10n.Tr("pane.copy_session_id.help", SessionIdText),
        };
        shortId.Click += (_, _) => Clipboard.SetText(SessionIdText);

        var names = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var element in new UIElement[] { _dot, _title, _profileName, _index, _group, shortId }) names.Children.Add(element);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(IconButton("▥", Shortcuts.ForWindows(L10n.Tr("pane.split_right.help")), () => Split(SplitAxis.Horizontal)));
        buttons.Children.Add(IconButton("▤", Shortcuts.ForWindows(L10n.Tr("pane.split_down.help")), () => Split(SplitAxis.Vertical)));
        buttons.Children.Add(IconButton("↻", L10n.Tr("pane.reconnect.help"), () => _coordinator.ReconnectSession(_sessionId)));
        buttons.Children.Add(IconButton("✕", Shortcuts.ForWindows(L10n.Tr("pane.close.help")), () => _coordinator.ClosePane(PaneId, TabId)));
        var headerRow = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        headerRow.Children.Add(buttons);
        headerRow.Children.Add(names);
        _header.Child = headerRow;
        _header.MouseLeftButtonDown += (_, _) => _coordinator.FocusPane(PaneId, TabId);

        var body = new Grid();
        body.Children.Add(_terminalHost);
        body.Children.Add(_banner);
        if (_controller is null)
        {
            var connect = new Button { Content = L10n.Tr("pane.connect"), Focusable = false, Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Center };
            connect.Click += (_, _) => _coordinator.ReconnectSession(_sessionId);
            var placeholder = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            placeholder.Children.Add(new TextBlock { Text = L10n.Tr("pane.not_connected"), Foreground = Palette.Secondary, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) });
            placeholder.Children.Add(connect);
            _terminalHost.Child = placeholder;
        }

        var layout = new DockPanel();
        DockPanel.SetDock(_header, Dock.Top);
        layout.Children.Add(_header);
        layout.Children.Add(body);
        Child = layout;

        if (_controller is not null)
        {
            _controller.Changed += Refresh;
            _controller.Disposing += Detach;
        }
        Refresh();
    }

    public Guid TabId { get; private set; }

    public Guid PaneId { get; }

    private string SessionIdText => _sessionId.ToString("D").ToUpperInvariant();

    /// <summary>Shows <paramref name="view"/>, taking it from wherever it was.</summary>
    public void Show(TerminalView view)
    {
        if (ReferenceEquals(_terminalHost.Child, view)) return;
        WorkspaceTree.Detach(view);
        _terminalHost.Child = view;
    }

    public void Update(Guid tabId, bool focused, bool multiPane)
    {
        TabId = tabId;
        BorderBrush = multiPane && focused ? Palette.Accent : Brushes.Transparent;
        _header.Background = focused ? Palette.HeaderFocused : Palette.Header;
        _title.Foreground = focused ? Palette.Primary : Palette.Secondary;
    }

    /// <summary>Status, names and banner from the session (also on its title and status changes).</summary>
    public void Refresh()
    {
        if (_disposed) return;
        var profile = _coordinator.ProfileForSession(_sessionId);
        var group = profile is null ? null : _coordinator.Store.GroupById(profile.GroupId);
        var status = _controller?.Status ?? new TerminalSessionStatus.Idle();
        _dot.Fill = StatusLook.Brush(status);
        _dot.ToolTip = StatusLook.Help(status);
        _title.Text = _controller?.CustomTitle ?? profile?.UniqueName ?? "Terminal";
        _profileName.Text = _controller?.CustomTitle is not null && profile is not null ? profile.UniqueName : "";
        _profileName.Visibility = _profileName.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _index.Text = _controller is { SessionIndex: > 1 and var index } ? $"#{index}" : "";
        _index.Visibility = _index.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _group.Text = group?.Name ?? "";
        _group.Foreground = group is null ? Palette.Accent : Palette.FromHex(group.AccentColor);
        _group.Visibility = group is null ? Visibility.Collapsed : Visibility.Visible;

        if (_controller is { IsAutoReconnecting: true })
        {
            ShowReconnectingBanner(_controller.ReconnectStatusMessage);
        }
        else if (status is TerminalSessionStatus.Disconnected { Code: var code })
        {
            ShowDisconnectedBanner(code, profile?.Kind == TerminalKind.Ssh);
        }
        else
        {
            _banner.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowDisconnectedBanner(int? code, bool ssh)
    {
        var row = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(TextButton(L10n.Tr("pane.reconnect_now"), Shortcuts.ForWindows(L10n.Tr("pane.reconnect_now.help")), () => _coordinator.ReconnectSession(_sessionId)));
        if (ssh) actions.Children.Add(TextButton(L10n.Tr("pane.auto_retry"), L10n.Tr("pane.auto_retry.help"), () => _coordinator.StartAutoReconnect(_sessionId)));
        actions.Children.Add(IconButton("✕", Shortcuts.ForWindows(L10n.Tr("pane.close.help")), () => _coordinator.ClosePane(PaneId, TabId)));
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var text = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = L10n.Tr("pane.disconnected.title"), FontWeight = FontWeights.SemiBold, Foreground = Palette.Primary });
        if (code is { } exit) text.Children.Add(Chip(Palette.Danger, $"exit {exit}"));
        row.Children.Add(text);
        _banner.BorderBrush = Palette.Danger;
        _banner.Child = row;
        _banner.Visibility = Visibility.Visible;
    }

    private void ShowReconnectingBanner(string? message)
    {
        var row = new DockPanel();
        var stop = TextButton(L10n.Tr("common.stop"), null, () => _coordinator.CancelAutoReconnect(_sessionId));
        DockPanel.SetDock(stop, Dock.Right);
        row.Children.Add(stop);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = message ?? L10n.Tr("pane.reconnecting.default"), FontWeight = FontWeights.SemiBold, Foreground = Palette.Primary });
        text.Children.Add(new TextBlock { Text = L10n.Tr("pane.reconnecting.subtitle"), Foreground = Palette.Secondary, FontSize = 11 });
        row.Children.Add(text);
        _banner.BorderBrush = Palette.Accent;
        _banner.Child = row;
        _banner.Visibility = Visibility.Visible;
    }

    /// <summary>The header's split buttons split this pane, as on macOS.</summary>
    private void Split(SplitAxis axis)
    {
        _coordinator.FocusPane(PaneId, TabId);
        _coordinator.SplitFocusedPane(axis);
    }

    private void Detach()
    {
        if (_controller is null) return;
        _controller.Changed -= Refresh;
        _controller.Disposing -= Detach;
    }

    /// <summary>Lets go of the session and its terminal view, which the window keeps or disposes.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
        _terminalHost.Child = null;
    }

    private static TextBlock Caption() => new()
    {
        Foreground = Palette.Secondary,
        FontSize = 11,
        Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static TextBlock Chip(Brush foreground, string text = "") => new()
    {
        Text = text,
        Foreground = foreground,
        FontSize = 10,
        Padding = new Thickness(4, 0, 4, 0),
        Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Background = Palette.Chip,
    };

    public static Button IconButton(string glyph, string? help, Action click)
    {
        var button = new Button
        {
            Content = glyph,
            ToolTip = help,
            Style = Palette.FlatButton,
            Foreground = Palette.Secondary,
            Width = 24,
            Height = 20,
        };
        button.Click += (_, _) => click();
        return button;
    }

    private static Button TextButton(string text, string? help, Action click)
    {
        var button = new Button
        {
            Content = text,
            ToolTip = help,
            Focusable = false,
            Padding = new Thickness(10, 2, 10, 2),
            Margin = new Thickness(6, 0, 0, 0),
        };
        button.Click += (_, _) => click();
        return button;
    }
}

/// <summary>The status dot's colors and tooltips (macOS <c>indicatorColor</c>, <c>StatusIndicatorDot</c>).</summary>
internal static class StatusLook
{
    public static Brush Brush(TerminalSessionStatus status) => status switch
    {
        TerminalSessionStatus.Running or TerminalSessionStatus.Connecting => Palette.Running,
        TerminalSessionStatus.AwaitingApproval => Palette.Waiting,
        TerminalSessionStatus.Disconnected { Code: null or 0 } => Palette.Ended,
        TerminalSessionStatus.Disconnected => Palette.Danger,
        _ => Palette.Idle,
    };

    public static string Help(TerminalSessionStatus status) => status switch
    {
        TerminalSessionStatus.Running => L10n.Tr("led.running"),
        TerminalSessionStatus.Connecting => L10n.Tr("led.connecting"),
        TerminalSessionStatus.AwaitingApproval => L10n.Tr("led.awaiting_approval"),
        TerminalSessionStatus.Disconnected { Code: { } code } => L10n.Tr("led.disconnected_code", code),
        TerminalSessionStatus.Disconnected => L10n.Tr("led.disconnected"),
        _ => L10n.Tr("led.idle"),
    };
}

/// <summary>Colors of the window's chrome (dark, as the terminal).</summary>
internal static class Palette
{
    public static readonly Brush Window = Frozen("#1E1E1E");
    public static readonly Brush Header = Frozen("#252526");
    public static readonly Brush HeaderFocused = Frozen("#2D2D30");
    public static readonly Brush Chip = Frozen("#33FFFFFF");
    public static readonly Brush Banner = Frozen("#F0252526");
    public static readonly Brush Separator = Frozen("#3C3C3C");
    public static readonly Brush Primary = Frozen("#E6E6E6");
    public static readonly Brush Secondary = Frozen("#9A9A9A");
    public static readonly Brush Accent = Frozen("#4C9AFF");
    public static readonly Brush Running = Frozen("#34D399");
    public static readonly Brush Waiting = Frozen("#F59E0B");
    public static readonly Brush Danger = Frozen("#F87171");
    public static readonly Brush Ended = Frozen("#99808080");
    public static readonly Brush Idle = Frozen("#66808080");

    /// <summary>A button with no chrome that never takes keyboard focus from the terminal.</summary>
    public static readonly Style FlatButton = MakeFlatButton();

    public static Brush FromHex(string hex)
    {
        try
        {
            return Frozen(hex);
        }
        catch (FormatException)
        {
            return Accent;
        }
    }

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static Style MakeFlatButton()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        template.VisualTree = border;
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        style.Seal();
        return style;
    }
}
