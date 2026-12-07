using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The tabs of the shown group (macOS <c>TabBarView</c>): the group's name, one item per tab with its focused
/// session's status, title and id, and a button for a new terminal. It holds no terminal, so it is simply built
/// again whenever the tabs or a session's title or status change, except while an item's menu is open: the menu
/// would lose its item, so the strip is built when it closes.
/// </summary>
internal sealed class TabStrip : DockPanel
{
    private const string TabFormat = "zdmcpterm-tab";
    private readonly AppCoordinator _coordinator;
    private readonly Action<string> _trace;
    private readonly StackPanel _group = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 4, 0) };
    private Point? _dragStart;
    private ContextMenu? _openMenu;
    private bool _stale;
    private string? _traced;

    /// <param name="newTerminal">The + button: the terminal editor for the shown group (the macOS toolbar's +).</param>
    /// <param name="trace">Gets the tabs' titles when they change (<c>tabbar 1*"spike" 2"web"</c>).</param>
    public TabStrip(AppCoordinator coordinator, Action newTerminal, Action<string> trace)
    {
        _coordinator = coordinator;
        _trace = trace;
        Height = 34;
        Background = Palette.Window;
        var add = PaneView.IconButton("+", Shortcuts.ForWindows(L10n.Tr("toolbar.new_terminal.help")), newTerminal);
        AutomationProperties.SetAutomationId(add, "tabbar-new-terminal");
        add.Width = 30;
        add.FontSize = 16;
        SetDock(add, Dock.Right);
        Children.Add(add);
        SetDock(_group, Dock.Left);
        Children.Add(_group);
        Children.Add(new ScrollViewer
        {
            Content = _tabs,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        });
    }

    public void Rebuild()
    {
        if (_openMenu is { IsOpen: true })
        {
            _stale = true;
            return;
        }
        _stale = false;
        _group.Children.Clear();
        if (_coordinator.ActiveGroup is { } group)
        {
            _group.Children.Add(new Border
            {
                Margin = new Thickness(8, 0, 4, 0),
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(5),
                Background = Palette.Chip,
                Child = new TextBlock { Text = group.Name, FontWeight = FontWeights.SemiBold, Foreground = Palette.FromHex(group.AccentColor) },
            });
        }
        _tabs.Children.Clear();
        var selected = _coordinator.SelectedTab?.Id;
        var tabs = _coordinator.ActiveGroupTabs;
        for (var i = 0; i < tabs.Count; i++) _tabs.Children.Add(Item(tabs[i], tabs[i].Id == selected, i + 1));
        var traced = string.Join(" ", tabs.Select((tab, i) => $"{i + 1}{(tab.Id == selected ? "*" : "")}\"{_coordinator.TabTitle(tab)}\""));
        if (traced != _traced)
        {
            _traced = traced;
            _trace($"tabbar {traced}");
        }
    }

    /// <param name="number">The tab's place, which names it for UI Automation (<c>tab-2</c>).</param>
    private Border Item(WorkspaceTab tab, bool isSelected, int number)
    {
        var controller = tab.FocusedSessionId is { } sessionId ? _coordinator.Sessions.Controller(sessionId) : null;
        var status = controller?.Status ?? new TerminalSessionStatus.Idle();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = StatusLook.Brush(status), ToolTip = StatusLook.Help(status), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock
        {
            Text = _coordinator.TabTitle(tab),
            Foreground = isSelected ? Palette.Primary : Palette.Secondary,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (controller is not null)
        {
            row.Children.Add(new TextBlock { Text = $"#{controller.ShortSessionId}", Foreground = Palette.Secondary, FontFamily = new FontFamily("Consolas"), FontSize = 10, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        }
        if (tab.RootNode.PaneCount > 1)
        {
            row.Children.Add(new TextBlock { Text = "▥", Foreground = Palette.Secondary, FontSize = 10, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        }
        var close = PaneView.IconButton("✕", null, () => _coordinator.CloseTab(tab.Id));
        close.Width = 18;
        close.FontSize = 10;
        close.Margin = new Thickness(4, 0, 0, 0);
        close.Opacity = isSelected ? 1 : 0.5;
        row.Children.Add(close);

        var item = new AutomationBorder
        {
            Child = row,
            Padding = new Thickness(10, 3, 6, 3),
            Margin = new Thickness(0, 4, 4, 4),
            CornerRadius = new CornerRadius(5),
            Background = isSelected ? Palette.HeaderFocused : Brushes.Transparent,
            AllowDrop = true,
            ContextMenu = Menu(tab, controller),
        };
        AutomationProperties.SetAutomationId(item, $"tab-{number}");
        AutomationProperties.SetAutomationId(close, $"tab-{number}-close");
        item.MouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this);
            _coordinator.SelectTab(tab.Id);
        };
        item.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start) return;
            var moved = e.GetPosition(this) - start;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance) return;
            _dragStart = null;
            DragDrop.DoDragDrop(item, new DataObject(TabFormat, tab.Id.ToString()), DragDropEffects.Move);
        };
        item.Drop += (_, e) =>
        {
            if (e.Data.GetData(TabFormat) is string source && Guid.TryParse(source, out var sourceId) && sourceId != tab.Id)
            {
                _coordinator.MoveTab(sourceId, tab.Id);
            }
        };
        return item;
    }

    private ContextMenu Menu(WorkspaceTab tab, TerminalSessionController? controller)
    {
        var profile = tab.FocusedSessionId is { } sessionId ? _coordinator.ProfileForSession(sessionId) : null;
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem(L10n.Tr("ctx.open_new_tab"), "tab-menu-new-tab", profile is not null, () => _coordinator.OpenProfileInTab(profile!, forceNew: true)));
        menu.Items.Add(MenuItem(L10n.Tr("ctx.split_right"), "tab-menu-split-right", profile is not null, () => SplitTab(tab, profile!, SplitAxis.Horizontal)));
        menu.Items.Add(MenuItem(L10n.Tr("ctx.split_down"), "tab-menu-split-down", profile is not null, () => SplitTab(tab, profile!, SplitAxis.Vertical)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem(L10n.Tr("ctx.rename_tab"), "tab-menu-rename", controller is not null, () => Rename(controller!)));
        menu.Items.Add(MenuItem(L10n.Tr("ctx.copy_session_id"), "tab-menu-copy-id", tab.FocusedSessionId is not null,
            () => Clipboard.SetText(tab.FocusedSessionId!.Value.ToString("D").ToUpperInvariant())));
        menu.Opened += (_, _) => _openMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_openMenu, menu)) return;
            _openMenu = null;
            if (_stale) Rebuild();
        };
        return menu;
    }

    /// <summary>A new session of the tab's terminal beside its focused pane, also for a tab that is not selected.</summary>
    private void SplitTab(WorkspaceTab tab, TerminalProfile profile, SplitAxis axis)
    {
        _coordinator.SelectTab(tab.Id);
        _coordinator.OpenProfileInSplit(profile, axis);
    }

    private void Rename(TerminalSessionController controller)
    {
        var dialog = new RenameDialog(controller.DisplayTitle) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) _coordinator.RenameSession(controller.SessionId, dialog.Value);
    }

    /// <param name="automationId">For the window check, which picks menu items with UI Automation.</param>
    internal static MenuItem MenuItem(string header, string automationId, bool enabled, Action click)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        AutomationProperties.SetAutomationId(item, automationId);
        item.Click += (_, _) => click();
        return item;
    }
}

/// <summary>Asks for a tab's new name (macOS <c>tab.rename</c> alert).</summary>
internal sealed class RenameDialog : Window
{
    private readonly TextBox _text;

    public RenameDialog(string current)
    {
        Title = L10n.Tr("tab.rename.title");
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _text = new TextBox { Text = current, Width = 320, Margin = new Thickness(0, 8, 0, 12) };
        AutomationProperties.SetAutomationId(_text, "rename-text");
        var ok = new Button { Content = L10n.Tr("tab.rename.confirm"), IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(ok, "rename-ok");
        ok.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = L10n.Tr("common.cancel"), IsCancel = true, MinWidth = 80 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var layout = new StackPanel { Margin = new Thickness(16) };
        layout.Children.Add(new TextBlock { Text = L10n.Tr("tab.rename.message"), TextWrapping = TextWrapping.Wrap, MaxWidth = 320 });
        layout.Children.Add(_text);
        layout.Children.Add(buttons);
        Content = layout;
        Loaded += (_, _) =>
        {
            _text.Focus();
            _text.SelectAll();
        };
    }

    public string Value => _text.Text;
}
