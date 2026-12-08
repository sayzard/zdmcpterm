using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The group broadcast under the terminals (macOS <c>BroadcastBarView</c>): the target group, how many of its running
/// terminals are chosen, a warning when an SSH terminal is among them, live keys, a chip per running terminal to
/// leave it out, and the command to send. Automation ids: <c>broadcast-bar</c>, <c>broadcast-target</c> (its items
/// <c>broadcast-target-&lt;group&gt;</c>), <c>broadcast-count</c>, <c>broadcast-ssh</c>, <c>broadcast-live</c>,
/// <c>broadcast-close</c>, <c>broadcast-chip-&lt;terminal&gt;</c>, <c>broadcast-none</c>, <c>broadcast-command</c>,
/// <c>broadcast-command-clear</c> and <c>broadcast-send</c>.
/// </summary>
/// <remarks>
/// <see cref="Refresh"/> brings it to the coordinator, the store and the sessions. The command box is never rebuilt,
/// and the picker's items only when the groups changed, so typing or an open list is not lost. The buttons, chips and
/// the switch take no focus, as on macOS: the terminal keeps the keys while live keys are on.
/// </remarks>
internal sealed class BroadcastBar : Border
{
    private static readonly Brush ChipOn = Faint(McpLook.Orange, 0.2);
    private static readonly Brush ChipOff = Faint(Palette.Secondary, 0.12);

    private readonly AppCoordinator _coordinator;
    private readonly Action<string> _trace;
    private readonly ComboBox _target = new() { MinWidth = 150, MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _count = new() { FontSize = 11, Foreground = Palette.Secondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly StackPanel _ssh = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly CheckBox _live = new() { Focusable = false, Foreground = Palette.Primary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _chipStrip;
    private readonly TextBlock _none = new() { FontSize = 11, Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _command;
    private readonly Button _clear;
    private readonly Button _send;
    private string _groupsKey = "";
    private string _chipsKey = "";
    private string? _lastTrace;
    private bool _painting;

    public BroadcastBar(AppCoordinator coordinator, Action<string> trace)
    {
        _coordinator = coordinator;
        _trace = trace;
        Background = Palette.Header;
        BorderBrush = Palette.Separator;
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(12, 8, 12, 9);
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "broadcast-bar");

        // The title line.
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        title.Children.Add(McpLook.Icon(SidebarGlyphs.Broadcast, McpLook.Orange, 12));
        title.Children.Add(new TextBlock { Text = L10n.Tr("broadcast.title"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = McpLook.Orange, Margin = new Thickness(6, 0, 0, 0) });
        AutomationProperties.SetAutomationId(_target, "broadcast-target");
        AutomationProperties.SetName(_target, L10n.Tr("broadcast.target_group"));
        _target.SelectionChanged += (_, _) =>
        {
            if (!_painting && _target.SelectedItem is ComboBoxItem { Tag: Guid groupId }) _coordinator.SetBroadcastTargetGroup(groupId);
        };
        AutomationProperties.SetAutomationId(_count, "broadcast-count");
        _ssh.Children.Add(McpLook.Icon(SidebarGlyphs.Warning, McpLook.Orange, 11));
        _ssh.Children.Add(new TextBlock { Text = L10n.Tr("broadcast.includes_ssh"), FontSize = 11, FontWeight = FontWeights.Medium, Foreground = McpLook.Orange, Margin = new Thickness(4, 0, 0, 0) });
        AutomationProperties.SetAutomationId(_ssh, "broadcast-ssh");
        _live.Content = L10n.Tr("broadcast.live_keystrokes");
        AutomationProperties.SetAutomationId(_live, "broadcast-live");
        _live.Checked += (_, _) =>
        {
            if (!_painting) _coordinator.SetLiveKeystrokeBroadcast(true);
        };
        _live.Unchecked += (_, _) =>
        {
            if (!_painting) _coordinator.SetLiveKeystrokeBroadcast(false);
        };
        var close = Glyph(SidebarGlyphs.Clear, null, "broadcast-close", _coordinator.CloseBroadcastBar);
        close.Margin = new Thickness(8, 0, 0, 0);
        var head = new DockPanel { LastChildFill = false };
        foreach (var left in new UIElement[] { title, _target, _count, _ssh })
        {
            DockPanel.SetDock(left, Dock.Left);
            head.Children.Add(left);
        }
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        DockPanel.SetDock(_live, Dock.Right);
        head.Children.Add(_live);

        // The chips, or why there are none.
        _chipStrip = new ScrollViewer
        {
            Content = _chips,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        AutomationProperties.SetAutomationId(_none, "broadcast-none");
        _none.Text = L10n.Tr("broadcast.no_active_terminals");
        var middle = new Grid { Margin = new Thickness(0, 8, 0, 8) };
        middle.Children.Add(_chipStrip);
        middle.Children.Add(_none);

        // The command line.
        _command = new TextBox
        {
            Background = Brushes.Transparent,
            Foreground = Palette.Primary,
            CaretBrush = Palette.Primary,
            BorderThickness = new Thickness(0),
            FontFamily = McpLook.Mono,
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_command, "broadcast-command");
        AutomationProperties.SetName(_command, L10n.Tr("broadcast.command_placeholder"));
        var placeholder = new TextBlock
        {
            Text = L10n.Tr("broadcast.command_placeholder"),
            Foreground = Palette.Secondary,
            Opacity = 0.7,
            FontFamily = McpLook.Mono,
            FontSize = 12.5,
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _clear = Glyph(SidebarGlyphs.Clear, null, "broadcast-command-clear", () => _command.Clear());
        _clear.Visibility = Visibility.Collapsed;
        _command.TextChanged += (_, _) =>
        {
            var empty = _command.Text.Length == 0;
            placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            _clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            UpdateSend();
        };
        _command.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Send();
        };
        var input = new Grid();
        input.Children.Add(placeholder);
        input.Children.Add(_command);
        var field = new DockPanel();
        DockPanel.SetDock(_clear, Dock.Right);
        field.Children.Add(_clear);
        field.Children.Add(input);
        var box = new Border
        {
            Child = field,
            Background = McpLook.Field,
            BorderBrush = Faint(Palette.Primary, 0.2),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 4, 3),
        };
        _send = new Button
        {
            Content = L10n.Tr("broadcast.send"),
            Focusable = false,
            Padding = new Thickness(14, 3, 14, 3),
            Margin = new Thickness(8, 0, 0, 0),
            Background = McpLook.Orange,
            Foreground = Brushes.Black,
            FontWeight = FontWeights.SemiBold,
            IsEnabled = false,
        };
        AutomationProperties.SetAutomationId(_send, "broadcast-send");
        _send.Click += (_, _) => Send();
        var line = new DockPanel();
        DockPanel.SetDock(_send, Dock.Right);
        line.Children.Add(_send);
        line.Children.Add(box);

        var layout = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        layout.Children.Add(head);
        DockPanel.SetDock(line, Dock.Bottom);
        layout.Children.Add(line);
        layout.Children.Add(middle);
        Child = layout;
    }

    /// <summary>
    /// Brings the bar to the coordinator and traces it when that changed: <c>broadcast "Servers" 2/3 [a b -x] live=on</c>
    /// (<c>-</c> marks a terminal left out), or <c>broadcast hidden</c>.
    /// </summary>
    public void Refresh()
    {
        var shown = _coordinator.IsShowingBroadcastBar;
        Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown)
        {
            Trace("broadcast hidden");
            return;
        }
        var store = _coordinator.Store;
        var target = _coordinator.BroadcastTargetGroupId;
        var eligible = _coordinator.BroadcastEligibleProfiles;
        var excluded = _coordinator.BroadcastExcludedProfileIds;
        var selected = eligible.Where(profile => !excluded.Contains(profile.Id)).ToList();
        _painting = true;
        try
        {
            var groupsKey = string.Join('\n', store.Groups.Select(group => $"{group.Id}:{group.Name}"));
            if (groupsKey != _groupsKey)
            {
                _groupsKey = groupsKey;
                _target.Items.Clear();
                foreach (var group in store.Groups)
                {
                    var item = new ComboBoxItem { Content = group.Name, Tag = group.Id };
                    AutomationProperties.SetAutomationId(item, $"broadcast-target-{Sidebar.AutomationKey(group.Name)}");
                    _target.Items.Add(item);
                }
            }
            // A deleted target leaves the picker empty, as on macOS.
            _target.SelectedItem = _target.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is Guid id && id == target);
            _count.Text = L10n.Tr("broadcast.active_targets", selected.Count, eligible.Count);
            _ssh.Visibility = selected.Any(profile => profile.Kind == TerminalKind.Ssh) ? Visibility.Visible : Visibility.Collapsed;
            _live.IsChecked = _coordinator.IsLiveKeystrokeBroadcastEnabled;

            var chipsKey = string.Join('\n', eligible.Select(profile => $"{profile.Id}:{profile.UniqueName}:{profile.Kind}"));
            if (chipsKey != _chipsKey)
            {
                _chipsKey = chipsKey;
                _chips.Children.Clear();
                foreach (var profile in eligible) _chips.Children.Add(Chip(profile));
            }
            foreach (var chip in _chips.Children.OfType<Button>()) PaintChip(chip, !excluded.Contains((Guid)chip.Tag));
            _chipStrip.Visibility = eligible.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _none.Visibility = eligible.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateSend();
        }
        finally
        {
            _painting = false;
        }
        var targetName = target is { } targetId ? store.GroupById(targetId)?.Name ?? "gone" : "none";
        var names = eligible.Select(profile => (excluded.Contains(profile.Id) ? "-" : "") + profile.UniqueName);
        Trace($"broadcast \"{targetName}\" {selected.Count}/{eligible.Count} [{string.Join(' ', names)}] live={(_coordinator.IsLiveKeystrokeBroadcastEnabled ? "on" : "off")}");
    }

    private void Send()
    {
        var command = _command.Text.Trim();
        var count = _coordinator.BroadcastSelectedProfiles.Count;
        if (!_coordinator.SendGroupBroadcastCommand(_command.Text)) return;
        _trace($"broadcast sent \"{command}\" to {count}");
        _command.Clear();
    }

    private void UpdateSend() =>
        _send.IsEnabled = _command.Text.Trim().Length > 0 && _coordinator.BroadcastSelectedProfiles.Count > 0;

    /// <summary>A running terminal: chosen (orange, a filled check) or left out (gray, a ring).</summary>
    private Button Chip(TerminalProfile profile)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { FontFamily = McpLook.Icons, FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = profile.UniqueName, FontSize = 11, FontWeight = FontWeights.Medium, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        if (profile.Kind == TerminalKind.Ssh)
        {
            content.Children.Add(new TextBlock { Text = "SSH", FontFamily = McpLook.Mono, FontSize = 8.5, FontWeight = FontWeights.Bold, Opacity = 0.75, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        }
        var chip = new Button
        {
            Content = new Border { Child = content, CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 3, 8, 3) },
            Style = Palette.FlatButton,
            Focusable = false,
            Margin = new Thickness(0, 0, 6, 0),
            Tag = profile.Id,
        };
        AutomationProperties.SetAutomationId(chip, $"broadcast-chip-{Sidebar.AutomationKey(profile.UniqueName)}");
        AutomationProperties.SetName(chip, profile.UniqueName);
        var profileId = profile.Id;
        chip.Click += (_, _) => _coordinator.SetBroadcastExcluded(profileId, !_coordinator.BroadcastExcludedProfileIds.Contains(profileId));
        return chip;
    }

    private static void PaintChip(Button chip, bool included)
    {
        var face = (Border)chip.Content;
        var content = (StackPanel)face.Child;
        face.Background = included ? ChipOn : ChipOff;
        chip.Foreground = included ? McpLook.Orange : Palette.Secondary;
        ((TextBlock)content.Children[0]).Text = included ? SidebarGlyphs.CheckCircle : SidebarGlyphs.Ring;
        AutomationProperties.SetItemStatus(chip, included ? "included" : "excluded");
    }

    private static Button Glyph(string glyph, string? help, string automationId, Action click)
    {
        var button = PaneView.IconButton(glyph, help, click);
        button.FontFamily = McpLook.Icons;
        button.FontSize = 10;
        button.Width = 22;
        button.Focusable = false;
        AutomationProperties.SetAutomationId(button, automationId);
        return button;
    }

    private void Trace(string line)
    {
        if (line == _lastTrace) return;
        _lastTrace = line;
        _trace(line);
    }

    private static Brush Faint(Brush color, double opacity)
    {
        var faint = color.Clone();
        faint.Opacity = opacity;
        faint.Freeze();
        return faint;
    }
}

/// <summary>
/// The warning above the terminals while live keys are on (macOS <c>MainWindowView</c>): the group and how many
/// terminals the keys go to, and a stop button that turns them off and leaves the bar. Automation ids
/// <c>broadcast-banner</c> and <c>broadcast-stop</c>.
/// </summary>
internal sealed class BroadcastBanner : Border
{
    private readonly AppCoordinator _coordinator;
    private readonly TextBlock _text = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.Black, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

    public BroadcastBanner(AppCoordinator coordinator)
    {
        _coordinator = coordinator;
        Background = McpLook.Orange;
        Padding = new Thickness(12, 5, 12, 5);
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "broadcast-banner");
        var stop = new Button
        {
            Content = L10n.Tr("common.stop"),
            Focusable = false,
            Padding = new Thickness(10, 1, 10, 1),
            FontSize = 11,
            Background = new SolidColorBrush(Color.FromArgb(0x59, 0, 0, 0)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetAutomationId(stop, "broadcast-stop");
        stop.Click += (_, _) => _coordinator.SetLiveKeystrokeBroadcast(false);
        var line = new DockPanel();
        var icon = McpLook.Icon(SidebarGlyphs.Warning, Brushes.Black, 12);
        DockPanel.SetDock(icon, Dock.Left);
        line.Children.Add(icon);
        DockPanel.SetDock(stop, Dock.Right);
        line.Children.Add(stop);
        line.Children.Add(_text);
        Child = line;
    }

    public void Refresh()
    {
        var on = _coordinator.IsShowingBroadcastBar && _coordinator.IsLiveKeystrokeBroadcastEnabled;
        Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        var group = _coordinator.BroadcastTargetGroupId is { } id ? _coordinator.Store.GroupById(id)?.Name ?? "" : "";
        _text.Text = L10n.Tr("main.live_broadcast_banner", group, _coordinator.BroadcastSelectedProfiles.Count);
    }
}
