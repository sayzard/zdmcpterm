using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// The MCP server and security settings (macOS <c>MCPSettingsSheet</c>): the server and its token, the security
/// policy, and the client configurations to copy. Windows has no notification setting: a request flashes the
/// window's taskbar button instead (docs/WINDOWS_PORT.ko.md, 48).
/// </summary>
/// <remarks>As on macOS, the mode and the token requirement apply when changed, the port with its button, and the
/// rest with Save Policy or Done. Buttons have automation ids <c>mcp-settings-&lt;name&gt;</c>.</remarks>
internal sealed class McpSettingsDialog : Window
{
    private readonly AppCoordinator _app;
    private readonly MCPCoordinator _mcp;
    private readonly string _helperPath;
    private readonly Ellipse _statusDot = new() { Width = 10, Height = 10, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _serverButtons = new() { Orientation = Orientation.Horizontal };
    private readonly TextBox _port = new() { Width = 110, FontFamily = McpLook.Mono };
    private readonly CheckBox _autoStart = new() { Content = L10n.Tr("mcp_settings.auto_start"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly CheckBox _requireAuth = new() { Content = L10n.Tr("mcp_settings.require_auth"), Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _token = new() { FontFamily = McpLook.Mono, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _copyToken;
    private readonly ComboBox _mode = new() { Width = 340, DisplayMemberPath = "Name", SelectedValuePath = "Mode" };
    private readonly TextBlock _timeoutText = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 170 };
    private readonly TextBlock _temporaryText = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 150 };
    private readonly TextBox _custom;
    private readonly TextBox _blocked;
    private readonly TextBox _httpConfig = Config();
    private readonly TextBox _stdioConfig = Config();
    private readonly TextBlock _badge = new() { Foreground = McpLook.Green, VerticalAlignment = VerticalAlignment.Center };
    private int _timeoutSeconds;
    private int _temporaryMinutes;
    private bool _loading;

    /// <param name="helperPath">The stdio bridge the clients start, <c>zdmcpterm-mcp.exe</c>.</param>
    public McpSettingsDialog(AppCoordinator app, MCPCoordinator mcp, string helperPath)
    {
        _app = app;
        _mcp = mcp;
        _helperPath = helperPath;
        Title = L10n.Tr("mcp_settings.title");
        Width = 660;
        Height = 660;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        AutomationProperties.SetAutomationId(this, "mcp-settings-dialog");

        _copyToken = Button(L10n.Tr("common.copy"), "copy-token", () => Copy(_mcp.Auth?.Token, L10n.Tr("mcp_settings.copied_token")));
        _custom = PatternBox(out var customField, L10n.Tr("mcp_settings.custom_confirm_placeholder"));
        _blocked = PatternBox(out var blockedField, L10n.Tr("mcp_settings.blocked_placeholder"));

        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(Section(L10n.Tr("mcp_settings.section.server"), ServerSection()));
        content.Children.Add(Section(L10n.Tr("mcp_settings.section.security"), SecuritySection(customField, blockedField)));
        content.Children.Add(Section(L10n.Tr("mcp_settings.section.clients"), ClientsSection()));

        var header = new StackPanel { Margin = new Thickness(16, 14, 16, 12) };
        header.Children.Add(new TextBlock { Text = L10n.Tr("mcp_settings.title"), FontSize = 15, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = L10n.Tr("mcp_settings.subtitle"), Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        var footer = new DockPanel { Margin = new Thickness(14) };
        var done = Button(L10n.Tr("common.done"), "done", () =>
        {
            if (ApplyPolicy()) Close();
        });
        done.IsDefault = true;
        DockPanel.SetDock(done, Dock.Right);
        footer.Children.Add(done);
        footer.Children.Add(_badge);

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;

        Load();
        _mcp.Changed += RefreshServer;
        Closed += (_, _) => _mcp.Changed -= RefreshServer;
    }

    private UIElement ServerSection()
    {
        var panel = new StackPanel();
        var status = new DockPanel();
        DockPanel.SetDock(_serverButtons, Dock.Right);
        status.Children.Add(_serverButtons);
        status.Children.Add(_statusDot);
        status.Children.Add(_statusText);
        panel.Children.Add(status);

        var portRow = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var apply = Button(L10n.Tr("mcp_settings.apply_port"), "apply-port", () => ApplyPolicy());
        apply.VerticalAlignment = VerticalAlignment.Bottom;
        DockPanel.SetDock(apply, Dock.Right);
        portRow.Children.Add(apply);
        var port = new StackPanel();
        port.Children.Add(new TextBlock { Text = L10n.Tr("mcp_settings.port"), FontWeight = FontWeights.SemiBold, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) });
        port.Children.Add(_port);
        AutomationProperties.SetAutomationId(_port, "mcp-settings-port");
        DockPanel.SetDock(port, Dock.Left);
        portRow.Children.Add(port);
        _autoStart.VerticalAlignment = VerticalAlignment.Bottom;
        _autoStart.Margin = new Thickness(12, 0, 0, 3);
        portRow.Children.Add(_autoStart);
        panel.Children.Add(portRow);

        _requireAuth.Checked += (_, _) => ApplyIfLoaded();
        _requireAuth.Unchecked += (_, _) => ApplyIfLoaded();
        AutomationProperties.SetAutomationId(_requireAuth, "mcp-settings-require-auth");
        panel.Children.Add(_requireAuth);

        var token = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var regenerate = Button(L10n.Tr("mcp_settings.regenerate"), "regenerate", _mcp.RegenerateToken);
        DockPanel.SetDock(regenerate, Dock.Right);
        token.Children.Add(regenerate);
        DockPanel.SetDock(_copyToken, Dock.Right);
        token.Children.Add(_copyToken);
        var label = new TextBlock { Text = "Bearer Token", FontWeight = FontWeights.SemiBold, FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(label, Dock.Left);
        token.Children.Add(label);
        token.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), HorizontalAlignment = HorizontalAlignment.Left, Child = _token });
        panel.Children.Add(token);
        return panel;
    }

    private UIElement SecuritySection(UIElement customField, UIElement blockedField)
    {
        var panel = new StackPanel();
        var mode = new DockPanel();
        DockPanel.SetDock(_mode, Dock.Right);
        mode.Children.Add(_mode);
        mode.Children.Add(new TextBlock { Text = L10n.Tr("mcp_settings.security_mode"), FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center });
        _mode.ItemsSource = Enum.GetValues<MCPSecurityMode>().Select(value => new { Name = value.DisplayName, Mode = value }).ToList();
        _mode.SelectionChanged += (_, _) => ApplyIfLoaded();
        AutomationProperties.SetAutomationId(_mode, "mcp-settings-mode");
        panel.Children.Add(mode);

        var steppers = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        steppers.Children.Add(Stepper(_timeoutText, "timeout", step: 10, () => _timeoutSeconds, value => _timeoutSeconds = Math.Clamp(value, 10, 300)));
        steppers.Children.Add(Stepper(_temporaryText, "temporary", step: 5, () => _temporaryMinutes, value => _temporaryMinutes = Math.Clamp(value, 1, 480)));
        panel.Children.Add(steppers);

        panel.Children.Add(Caption(L10n.Tr("mcp_settings.custom_confirm_patterns")));
        panel.Children.Add(customField);
        panel.Children.Add(Caption(L10n.Tr("mcp_settings.blocked_patterns")));
        panel.Children.Add(blockedField);

        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var save = Button(L10n.Tr("mcp_settings.save_policy"), "save-policy", () =>
        {
            if (ApplyPolicy()) _badge.Text = L10n.Tr("mcp_settings.saved_badge");
        });
        DockPanel.SetDock(save, Dock.Right);
        buttons.Children.Add(save);
        var revoke = Button(L10n.Tr("mcp_settings.revoke_temp_grants"), "revoke", () =>
        {
            _mcp.Approvals.RevokeTemporaryGrants();
            _badge.Text = L10n.Tr("mcp_settings.revoked_badge");
        });
        revoke.HorizontalAlignment = HorizontalAlignment.Left;
        buttons.Children.Add(revoke);
        panel.Children.Add(buttons);
        return panel;
    }

    private UIElement ClientsSection()
    {
        var panel = new StackPanel();
        panel.Children.Add(ConfigBlock(L10n.Tr("mcp_settings.http_label"), "copy-http", _httpConfig, L10n.Tr("mcp_settings.copied_http")));
        panel.Children.Add(ConfigBlock(L10n.Tr("mcp_settings.stdio_label"), "copy-stdio", _stdioConfig, L10n.Tr("mcp_settings.copied_stdio")));
        return panel;
    }

    private UIElement ConfigBlock(string title, string copyId, TextBox config, string copied)
    {
        var block = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var copy = Button(L10n.Tr("mcp_settings.copy_json"), copyId, () => Copy(config.Text, copied));
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        block.Children.Add(row);
        block.Children.Add(config);
        return block;
    }

    private void Load()
    {
        _loading = true;
        var policy = _app.Store.SecurityPolicy;
        _port.Text = policy.ServerPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _autoStart.IsChecked = policy.AutoStartServer;
        _requireAuth.IsChecked = policy.RequireAuthToken;
        _mode.SelectedValue = policy.Mode;
        _timeoutSeconds = policy.ApprovalTimeoutSeconds;
        _temporaryMinutes = policy.TemporaryApprovalMinutes;
        _custom.Text = string.Join("\n", policy.CustomConfirmPatterns);
        _blocked.Text = string.Join("\n", policy.BlockedPatterns);
        _loading = false;
        RefreshSteppers();
        RefreshServer();
    }

    /// <summary>The server's state, the token and the client configurations; also when they change behind it.</summary>
    private void RefreshServer()
    {
        var state = _mcp.State;
        _statusDot.Fill = McpLook.StateBrush(state);
        _statusText.Text = state switch
        {
            MCPHTTPServerState.Running running => L10n.Tr("mcp_settings.status.running", (int)running.Port),
            MCPHTTPServerState.Failed failed => L10n.Tr("mcp_settings.status.failed", failed.Message),
            _ => L10n.Tr("mcp_settings.status.stopped"),
        };
        _serverButtons.Children.Clear();
        if (state is MCPHTTPServerState.Running)
        {
            _serverButtons.Children.Add(Button(L10n.Tr("common.stop"), "stop", _mcp.Stop));
            _serverButtons.Children.Add(Button(L10n.Tr("mcp_settings.restart"), "restart", _mcp.Restart));
        }
        else
        {
            _serverButtons.Children.Add(Button(L10n.Tr("mcp_settings.start"), "start", _mcp.Start));
        }
        var token = _mcp.Auth?.Token;
        _token.Text = token is null ? "—" : token[..Math.Min(12, token.Length)] + "••••••••••••";
        _copyToken.IsEnabled = token is not null;
        _httpConfig.Text = MCPAuthStore.StreamableHTTPClientConfigJson(_mcp.Port, token ?? "", _requireAuth.IsChecked == true);
        _stdioConfig.Text = MCPAuthStore.StdioBridgeClientConfigJson(_helperPath);
    }

    private void RefreshSteppers()
    {
        _timeoutText.Text = L10n.Tr("mcp_settings.approval_timeout", _timeoutSeconds);
        _temporaryText.Text = L10n.Tr("mcp_settings.temp_approval", _temporaryMinutes);
    }

    private void ApplyIfLoaded()
    {
        if (!_loading) ApplyPolicy();
    }

    /// <summary>The fields as the saved policy (macOS <c>applyPolicy</c>); a port below 1024 keeps the old one.</summary>
    private bool ApplyPolicy()
    {
        var current = _app.Store.SecurityPolicy;
        var port = ushort.TryParse(_port.Text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var typed) && typed >= 1024
            ? typed
            : current.ServerPort;
        _mcp.UpdateSecurityPolicy(current with
        {
            ServerPort = port,
            AutoStartServer = _autoStart.IsChecked == true,
            RequireAuthToken = _requireAuth.IsChecked == true,
            Mode = _mode.SelectedValue is MCPSecurityMode mode ? mode : current.Mode,
            ApprovalTimeoutSeconds = _timeoutSeconds,
            TemporaryApprovalMinutes = _temporaryMinutes,
            CustomConfirmPatterns = Lines(_custom.Text),
            BlockedPatterns = Lines(_blocked.Text),
        });
        RefreshServer();
        if (_app.Store.LastSaveError is { } error)
        {
            MessageBox.Show(this, error.Message, L10n.Tr("common.notice"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return true;
    }

    private static ValueList<string> Lines(string text) => text
        .Split('\n')
        .Select(line => line.Trim(' ', '\t', '\r'))
        .Where(line => line.Length > 0)
        .ToValueList();

    private void Copy(string? text, string badge)
    {
        if (text is null) return;
        try
        {
            Clipboard.SetText(text);
            _badge.Text = badge;
        }
        catch (ExternalException)
        {
            // Another program holds the clipboard; the badge stays as it was.
        }
    }

    private UIElement Stepper(TextBlock text, string id, int step, Func<int> get, Action<int> set)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 24, 0) };
        row.Children.Add(text);
        row.Children.Add(Button("−", $"{id}-down", () =>
        {
            set(get() - step);
            RefreshSteppers();
        }, small: true));
        row.Children.Add(Button("+", $"{id}-up", () =>
        {
            set(get() + step);
            RefreshSteppers();
        }, small: true));
        return row;
    }

    private static TextBox PatternBox(out UIElement field, string placeholder)
    {
        var box = new TextBox { AcceptsReturn = true, Height = 60, FontFamily = McpLook.Mono, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap };
        var hint = new TextBlock { Text = placeholder, Foreground = Brushes.Gray, FontFamily = McpLook.Mono, Margin = new Thickness(5, 3, 5, 3), IsHitTestVisible = false };
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid();
        grid.Children.Add(box);
        grid.Children.Add(hint);
        field = grid;
        return box;
    }

    private static TextBox Config() => new()
    {
        IsReadOnly = true,
        FontFamily = McpLook.Mono,
        FontSize = 11,
        Padding = new Thickness(8),
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Caption(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 11, Margin = new Thickness(0, 12, 0, 5) };

    private static GroupBox Section(string title, UIElement content) => new()
    {
        Header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold },
        Content = content,
        Padding = new Thickness(10),
        Margin = new Thickness(0, 0, 0, 16),
    };

    private static Button Button(string text, string id, Action click, bool small = false)
    {
        var button = new Button
        {
            Content = text,
            Padding = small ? new Thickness(8, 0, 8, 0) : new Thickness(10, 3, 10, 3),
            Margin = new Thickness(6, 0, 0, 0),
            MinWidth = small ? 26 : 0,
        };
        AutomationProperties.SetAutomationId(button, $"mcp-settings-{id}");
        button.Click += (_, _) => click();
        return button;
    }
}
