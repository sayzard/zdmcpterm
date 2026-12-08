using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using ZDMCPTerm.App.Workspace;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// The MCP buttons at the right of the toolbar row (macOS toolbar): the activity log, with the number of MCP requests
/// waiting, and the server's state, which opens the settings. Automation ids <c>mcp-activity</c> and
/// <c>mcp-settings</c>.
/// </summary>
internal sealed class McpBar : StackPanel
{
    private readonly Border _pending;
    private readonly TextBlock _pendingCount = new() { FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.White };
    private readonly Ellipse _dot = new() { Width = 7, Height = 7, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _state = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

    public McpBar(Action toggleActivity, Action openSettings)
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(4, 0, 8, 0);

        var activity = new StackPanel { Orientation = Orientation.Horizontal };
        activity.Children.Add(McpLook.Icon(McpLook.ActivityGlyph, Palette.Secondary, 14));
        _pending = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(5, 0, 5, 1),
            Margin = new Thickness(4, 0, 0, 0),
            Background = McpLook.Orange,
            Child = _pendingCount,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        activity.Children.Add(_pending);
        Children.Add(Button(activity, "mcp-activity", Shortcuts.ForWindows(L10n.Tr("toolbar.activity_log.help")), toggleActivity));

        var state = new StackPanel { Orientation = Orientation.Horizontal };
        state.Children.Add(_dot);
        state.Children.Add(_state);
        Children.Add(Button(state, "mcp-settings", L10n.Tr("toolbar.mcp_settings.help") + " (Ctrl+Alt+Shift+,)", openSettings));
    }

    public void Refresh(MCPHTTPServerState state, int pending)
    {
        _dot.Fill = McpLook.StateBrush(state);
        _state.Text = McpLook.StateText(state);
        _state.Foreground = state is MCPHTTPServerState.Failed ? McpLook.Red : Palette.Primary;
        _pendingCount.Text = pending.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _pending.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Button Button(UIElement content, string automationId, string help, Action click)
    {
        var button = new Button
        {
            Content = content,
            ToolTip = help,
            Style = Palette.FlatButton,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(2, 0, 0, 0),
        };
        AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => click();
        return button;
    }
}
