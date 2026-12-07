using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using ZDMCPTerm.App.Workspace;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// The MCP activity log beside the terminals (macOS <c>MCPActivityDrawerView</c>, 310 wide): newest first, with
/// a button to clear it. Built again from the log while it is shown.
/// </summary>
internal sealed class ActivityDrawer : DockPanel
{
    private readonly MCPCoordinator _mcp;
    private readonly Button _clear;
    private readonly Border _body = new();
    private readonly UIElement _emptyView;

    public ActivityDrawer(MCPCoordinator mcp, Action close, Action openSettings)
    {
        _mcp = mcp;
        Width = 310;
        Background = Palette.Header;
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "mcp-activity-drawer");

        var header = new DockPanel { Margin = new Thickness(12, 10, 8, 10) };
        var closeButton = PaneView.IconButton("✕", null, close);
        AutomationProperties.SetAutomationId(closeButton, "mcp-activity-close");
        SetDock(closeButton, Dock.Right);
        header.Children.Add(closeButton);
        _clear = McpLook.Button(L10n.Tr("common.clear"), "mcp-activity-clear", () => _mcp.Approvals.ClearActivityLog());
        _clear.FontSize = 11;
        _clear.Padding = new Thickness(7, 1, 7, 1);
        SetDock(_clear, Dock.Right);
        header.Children.Add(_clear);
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = McpLook.Icon(McpLook.ActivityGlyph, Palette.Primary, 14);
        icon.Margin = new Thickness(0, 0, 6, 0);
        title.Children.Add(icon);
        title.Children.Add(new TextBlock { Text = L10n.Tr("activity.title"), FontWeight = FontWeights.SemiBold, Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(title);
        SetDock(header, Dock.Top);
        Children.Add(header);
        var line = new Border { Height = 1, Background = Palette.Separator };
        SetDock(line, Dock.Top);
        Children.Add(line);
        Children.Add(_body);

        _emptyView = EmptyView(openSettings);
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public void Show(bool open)
    {
        Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) Refresh();
    }

    public void Refresh()
    {
        if (!IsOpen) return;
        var log = _mcp.Approvals.ActivityLog;
        _clear.IsEnabled = log.Count > 0;
        if (log.Count == 0)
        {
            _body.Child = _emptyView;
            return;
        }
        var list = new StackPanel { Margin = new Thickness(10) };
        foreach (var entry in log) list.Children.Add(Entry(entry));
        _body.Child = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    private static UIElement EmptyView(Action openSettings)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var icon = McpLook.Icon(McpLook.TrayGlyph, Palette.Secondary, 22);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(icon);
        panel.Children.Add(new TextBlock { Text = L10n.Tr("activity.empty"), Foreground = Palette.Secondary, FontSize = 12, Margin = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Center });
        var settings = McpLook.Button(L10n.Tr("activity.open_settings"), "mcp-activity-settings", openSettings);
        settings.Margin = new Thickness(0);
        settings.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(settings);
        return panel;
    }

    private static Border Entry(MCPActivityEntry entry)
    {
        var card = new StackPanel();
        var top = new DockPanel();
        var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = OutcomeBrush(entry.Outcome), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        SetDock(dot, Dock.Left);
        top.Children.Add(dot);
        var time = new TextBlock
        {
            Text = entry.Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            FontFamily = McpLook.Mono,
            FontSize = 10.5,
            Foreground = Palette.Secondary,
            Opacity = 0.7,
        };
        SetDock(time, Dock.Right);
        top.Children.Add(time);
        top.Children.Add(new TextBlock { Text = entry.ToolName, FontFamily = McpLook.Mono, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Palette.Primary });
        card.Children.Add(top);
        card.Children.Add(new TextBlock { Text = entry.TargetDescription, FontSize = 11, FontWeight = FontWeights.Medium, Foreground = Palette.Secondary, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        if (entry.CommandPreview is { Length: > 0 } command)
        {
            card.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = McpLook.Field,
                Padding = new Thickness(5),
                Margin = new Thickness(0, 4, 0, 0),
                // Two lines, as on macOS.
                Child = new TextBlock { Text = command, FontFamily = McpLook.Mono, FontSize = 11, Foreground = Palette.Primary, TextWrapping = TextWrapping.Wrap, MaxHeight = 30, TextTrimming = TextTrimming.CharacterEllipsis },
            });
        }
        card.Children.Add(new TextBlock { Text = entry.Detail, FontSize = 11, Foreground = Palette.Secondary, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        return new Border
        {
            Child = card,
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 6),
            CornerRadius = new CornerRadius(7),
            Background = Palette.HeaderFocused,
            BorderBrush = Palette.Separator,
            BorderThickness = new Thickness(1),
        };
    }

    private static Brush OutcomeBrush(MCPActivityOutcome outcome) => outcome switch
    {
        MCPActivityOutcome.Succeeded or MCPActivityOutcome.Approved => McpLook.Green,
        MCPActivityOutcome.PendingApproval => McpLook.Orange,
        _ => McpLook.Red,
    };
}
