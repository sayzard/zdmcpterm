using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.App.Workspace;

/// <summary>What the sidebar and the shortcuts open: the terminal and group editors, from the window's loop.</summary>
internal sealed record EditorCommands(Action<Guid?> NewTerminal, Action<TerminalProfile> EditTerminal, Action NewGroup, Action<TerminalGroup> EditGroup);

/// <summary>
/// The groups and their terminals beside the terminals (macOS <c>SidebarView</c>, <c>GroupSectionView</c>,
/// <c>TerminalRowView</c>, <c>SidebarFooterView</c>): a search box, each group's header and rows, and at the bottom
/// the buttons for a new terminal or group and the MCP server's state. The import, export and reset menu come with
/// slice 6f.
/// </summary>
/// <remarks>
/// <para><see cref="Refresh"/> brings it to the store, the sessions and the MCP grants. It keeps one header per group
/// and one row per terminal and puts them in order again only when the order or the search changed, so a click or a
/// hover is not lost to a session's title changing. It does nothing while one of its menus is open or a drag runs,
/// and refreshes when that ends. The search box is never rebuilt.</para>
/// <para>A row opens its terminal when the mouse is let go over it without dragging. Rows and headers are dragged
/// with the mouse: a terminal onto a row (its top or bottom half) or a header, a group onto another header.</para>
/// </remarks>
internal sealed class Sidebar : DockPanel
{
    private const string ProfileFormat = "zdmcpterm-profile";
    private const string GroupFormat = "zdmcpterm-group";
    private static readonly Brush AccentFill = Faint(Palette.Accent, 0.15);
    private static readonly Brush HoverFill = Faint(Palette.Primary, 0.06);
    private static readonly Brush DropFill = Faint(Palette.Accent, 0.22);

    /// <summary>A flat button whose content fills it (the footer's MCP state); it never takes the keys.</summary>
    private static readonly Style StretchedButton = MakeStretchedButton();

    private readonly AppCoordinator _coordinator;
    private readonly MCPCoordinator _mcp;
    private readonly EditorCommands _editors;
    private readonly Action<string> _trace;
    private readonly TextBox _search;
    private readonly UIElement _placeholder;
    private readonly Button _clearSearch;
    private readonly StackPanel _list = new() { Margin = new Thickness(8) };
    private readonly Ellipse _mcpDot = new() { Width = 7, Height = 7, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _mcpText = new() { FontSize = 11, Foreground = Palette.Secondary, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _mode = new() { FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Palette.Accent };
    private readonly Dictionary<Guid, GroupSection> _sections = [];
    private readonly Dictionary<Guid, Row> _rows = [];
    private readonly DispatcherTimer _grantClock;
    private string? _order;
    private string? _traced;
    private int _menusOpen;
    private bool _dragging;
    private bool _stale;
    private Press? _press;

    public Sidebar(AppCoordinator coordinator, MCPCoordinator mcp, EditorCommands editors, Action openMCPSettings, Action<string> trace)
    {
        _coordinator = coordinator;
        _mcp = mcp;
        _editors = editors;
        _trace = trace;
        Background = Palette.Header;
        AutomationProperties.SetAutomationId(this, "sidebar");

        _search = new TextBox
        {
            Background = Brushes.Transparent,
            Foreground = Palette.Primary,
            CaretBrush = Palette.Primary,
            BorderThickness = new Thickness(0),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_search, "sidebar-search");
        AutomationProperties.SetName(_search, L10n.Tr("sidebar.search_placeholder"));
        _placeholder = new TextBlock
        {
            Text = L10n.Tr("sidebar.search_placeholder"),
            Foreground = Palette.Secondary,
            Opacity = 0.7,
            FontSize = 13,
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _clearSearch = PaneView.IconButton(SidebarGlyphs.Clear, null, () => _search.Clear());
        _clearSearch.FontFamily = McpLook.Icons;
        _clearSearch.FontSize = 11;
        _clearSearch.Width = 18;
        _clearSearch.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_clearSearch, "sidebar-search-clear");
        _search.TextChanged += (_, _) =>
        {
            var empty = _search.Text.Length == 0;
            _placeholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            _clearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            Refresh();
        };
        var field = new DockPanel();
        var magnifier = McpLook.Icon(SidebarGlyphs.Search, Palette.Secondary, 11);
        magnifier.Margin = new Thickness(0, 0, 6, 0);
        SetDock(magnifier, Dock.Left);
        field.Children.Add(magnifier);
        SetDock(_clearSearch, Dock.Right);
        field.Children.Add(_clearSearch);
        var input = new Grid();
        input.Children.Add(_placeholder);
        input.Children.Add(_search);
        field.Children.Add(input);
        var searchBox = new Border
        {
            Child = field,
            Background = McpLook.Field,
            BorderBrush = Faint(Palette.Primary, 0.2),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 4, 6, 4),
            Margin = new Thickness(10, 10, 10, 8),
        };
        SetDock(searchBox, Dock.Top);
        Children.Add(searchBox);
        var topLine = new Border { Height = 1, Background = Palette.Separator };
        SetDock(topLine, Dock.Top);
        Children.Add(topLine);

        var footer = Footer(openMCPSettings);
        SetDock(footer, Dock.Bottom);
        Children.Add(footer);
        var bottomLine = new Border { Height = 1, Background = Palette.Separator };
        SetDock(bottomLine, Dock.Bottom);
        Children.Add(bottomLine);
        Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });

        // A press on a row or a header becomes a drag once the pointer has moved far enough, wherever it then is over
        // the sidebar: a quick move leaves the pressed element before it sees a second move. A press is forgotten
        // when another one starts or the pointer leaves the sidebar (the button may be let go outside it).
        PreviewMouseLeftButtonDown += (_, _) => _press = null;
        MouseLeave += (_, _) => _press = null;
        PreviewMouseMove += (_, e) =>
        {
            if (_press is not { } press) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _press = null;
                return;
            }
            var moved = e.GetPosition(this) - press.At;
            if (Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance
                || Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance)
            {
                Drag(press.Source, press.Format, press.Id);
            }
        };

        // A temporary grant ends without an event: its badge goes when the clock sees it.
        _grantClock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => CheckGrants(), Dispatcher);
        _grantClock.Stop();
    }

    /// <summary>Brings the sidebar to the workspace, unless a menu of it is open or a drag runs.</summary>
    public void Refresh()
    {
        if (_menusOpen > 0 || _dragging)
        {
            _stale = true;
            return;
        }
        _stale = false;
        var store = _coordinator.Store;
        var query = _search.Text;
        var groups = SidebarFilter.Groups(store, query);
        var shown = groups.Select(group => (Group: group, Profiles: SidebarFilter.Profiles(store, group, query))).ToList();
        var focusedProfile = _coordinator.FocusedSessionId is { } sessionId ? _coordinator.Sessions.ProfileIdOf(sessionId) : null;

        foreach (var id in _sections.Keys.Where(id => !shown.Any(entry => entry.Group.Id == id)).ToList()) _sections.Remove(id);
        var rowIds = shown.SelectMany(entry => entry.Profiles).Select(profile => profile.Id).ToHashSet();
        foreach (var id in _rows.Keys.Where(id => !rowIds.Contains(id)).ToList()) _rows.Remove(id);

        var order = string.Join(';', shown.Select(entry =>
            $"{entry.Group.Id}{(entry.Group.IsExpanded ? "+" : "-")}:{string.Join(',', entry.Profiles.Select(profile => profile.Id))}"));
        var reorder = order != _order;
        if (reorder)
        {
            _order = order;
            _list.Children.Clear();
            foreach (var section in _sections.Values) section.Rows.Children.Clear();
        }

        var anyGrant = false;
        var groupCount = store.Groups.Count;
        foreach (var (group, profiles) in shown)
        {
            if (!_sections.TryGetValue(group.Id, out var section))
            {
                section = new GroupSection(this, group.Id);
                _sections[group.Id] = section;
            }
            var index = IndexOf(store.Groups, group.Id);
            var active = profiles.Count(profile => _coordinator.Sessions.ProfileStatus(profile.Id).IsActive);
            section.Update(group, active, profiles.Count, _coordinator.SelectedGroupId == group.Id, index > 0, index >= 0 && index < groupCount - 1, groupCount > 1);
            if (reorder) _list.Children.Add(section.Root);
            if (!group.IsExpanded) continue;
            foreach (var profile in profiles)
            {
                if (!_rows.TryGetValue(profile.Id, out var row))
                {
                    row = new Row(this, profile.Id);
                    _rows[profile.Id] = row;
                }
                var badge = Badge(profile);
                anyGrant |= badge == AccessBadge.Temporary;
                row.Update(profile, group, _coordinator.Sessions.ProfileStatus(profile.Id), _coordinator.Sessions.ActiveSessionCount(profile.Id),
                    focusedProfile == profile.Id, badge);
                if (reorder) section.Rows.Children.Add(row.Root);
            }
        }
        if (anyGrant) _grantClock.Start();
        else _grantClock.Stop();
        RefreshFooter();
        Trace(shown, focusedProfile, query);
    }

    public void Stop() => _grantClock.Stop();

    private static int IndexOf(IReadOnlyList<TerminalGroup> groups, Guid id)
    {
        for (var i = 0; i < groups.Count; i++)
        {
            if (groups[i].Id == id) return i;
        }
        return -1;
    }

    private AccessBadge Badge(TerminalProfile profile) => _coordinator.Store.EffectiveMCPAccess(profile) switch
    {
        MCPAccessLevel.ReadOnly => AccessBadge.ReadOnly,
        MCPAccessLevel.AlwaysAsk => AccessBadge.AlwaysAsk,
        MCPAccessLevel.AutoApprove => AccessBadge.AutoApprove,
        _ => _mcp.Approvals.HasActiveTemporaryGrant(profile.Id) ? AccessBadge.Temporary : AccessBadge.None,
    };

    private void CheckGrants()
    {
        if (_rows.Values.Any(row => row.Shows == AccessBadge.Temporary && !_mcp.Approvals.HasActiveTemporaryGrant(row.ProfileId))) Refresh();
    }

    // ---- Footer ----

    private StackPanel Footer(Action openMCPSettings)
    {
        var addTerminal = McpLook.Button("+ " + L10n.Tr("sidebar.add_terminal"), "sidebar-add-terminal", () => _editors.NewTerminal(null));
        var addGroup = McpLook.Button("+ " + L10n.Tr("sidebar.add_group"), "sidebar-add-group", _editors.NewGroup);
        foreach (var button in new[] { addTerminal, addGroup })
        {
            button.FontSize = 11.5;
            button.Margin = new Thickness(0);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        addGroup.Margin = new Thickness(6, 0, 0, 0);
        var buttons = new Grid();
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(addGroup, 1);
        buttons.Children.Add(addTerminal);
        buttons.Children.Add(addGroup);

        var status = new DockPanel();
        var mode = new Border
        {
            Child = _mode,
            Background = Faint(Palette.Accent, 0.16),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        SetDock(mode, Dock.Right);
        status.Children.Add(mode);
        status.Children.Add(_mcpDot);
        status.Children.Add(_mcpText);
        var mcp = new Button
        {
            Style = StretchedButton,
            Margin = new Thickness(0, 6, 0, 0),
            Content = new Border
            {
                Child = status,
                Background = Faint(Palette.Primary, 0.05),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5, 8, 5),
            },
            ToolTip = L10n.Tr("toolbar.mcp_settings.help"),
        };
        AutomationProperties.SetAutomationId(mcp, "sidebar-mcp");
        mcp.Click += (_, _) => openMCPSettings();

        var footer = new StackPanel { Margin = new Thickness(8) };
        footer.Children.Add(buttons);
        footer.Children.Add(mcp);
        return footer;
    }

    private void RefreshFooter()
    {
        var state = _mcp.State;
        _mcpDot.Fill = McpLook.StateBrush(state);
        _mcpText.Text = state switch
        {
            MCPHTTPServerState.Running running => L10n.Tr("sidebar.mcp_running", (int)running.Port),
            MCPHTTPServerState.Failed => L10n.Tr("sidebar.mcp_failed"),
            _ => L10n.Tr("sidebar.mcp_stopped"),
        };
        _mode.Text = _coordinator.Store.SecurityPolicy.Mode.ShortName;
    }

    // ---- Menus, dragging ----

    /// <summary>Gives <paramref name="owner"/> a context menu filled when it opens, so it shows the workspace as it is then.</summary>
    private void AttachMenu(FrameworkElement owner, Action<ItemCollection> fill)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => _menusOpen++;
        menu.Closed += (_, _) =>
        {
            _menusOpen = Math.Max(0, _menusOpen - 1);
            if (_stale) Dispatcher.BeginInvoke(DispatcherPriority.Normal, Refresh);
        };
        owner.ContextMenu = menu;
        owner.ContextMenuOpening += (_, e) =>
        {
            menu.Items.Clear();
            fill(menu.Items);
            // The terminal or group went meanwhile: no menu.
            if (menu.Items.Count == 0) e.Handled = true;
        };
    }

    private static MenuItem Submenu(string header, string automationId)
    {
        var item = new MenuItem { Header = header };
        AutomationProperties.SetAutomationId(item, automationId);
        return item;
    }

    private static MenuItem Choice(string header, string automationId, bool isChecked, Action click)
    {
        var item = TabStrip.MenuItem(header, automationId, true, click);
        item.IsChecked = isChecked;
        return item;
    }

    private void AccessMenu(ItemCollection items, string prefix, MCPAccessLevel current, Action<MCPAccessLevel> set)
    {
        var menu = Submenu(L10n.Tr("ctx.mcp_access"), $"{prefix}-mcp-access");
        foreach (var level in Enum.GetValues<MCPAccessLevel>())
        {
            menu.Items.Add(Choice(level.DisplayName, $"{prefix}-mcp-{EditorForm.LevelKey(level)}", level == current, () => set(level)));
        }
        items.Add(menu);
    }

    /// <summary>Runs a drag of one of the sidebar's elements; a refresh asked for meanwhile happens after it.</summary>
    private void Drag(DependencyObject source, string format, Guid id)
    {
        _press = null;
        _dragging = true;
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(format, id.ToString()), DragDropEffects.Move);
        }
        finally
        {
            _dragging = false;
        }
        if (_stale) Refresh();
    }

    private static Guid? Dragged(DragEventArgs e, string format) =>
        e.Data.GetDataPresent(format) && e.Data.GetData(format) is string text && Guid.TryParse(text, out var id) ? id : null;

    private static void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (COMException)
        {
            // Another program holds the clipboard; macOS cannot fail here, so nothing is shown.
        }
    }

    // ---- Trace ----

    /// <summary>
    /// <c>sidebar "query" Local* 1/2 [local-main* web!ro] | SSH- 0/1</c>: <c>*</c> marks the selected group and the
    /// focused terminal, <c>-</c> a collapsed group, <c>!</c> an MCP access badge.
    /// </summary>
    private void Trace(List<(TerminalGroup Group, IReadOnlyList<TerminalProfile> Profiles)> shown, Guid? focused, string query)
    {
        string Mark(AccessBadge badge) => badge switch
        {
            AccessBadge.ReadOnly => "!ro",
            AccessBadge.AlwaysAsk => "!ask",
            AccessBadge.AutoApprove => "!auto",
            AccessBadge.Temporary => "!temp",
            _ => "",
        };
        var parts = shown.Select(entry =>
        {
            var group = entry.Group;
            var head = $"{group.Name}{(_coordinator.SelectedGroupId == group.Id ? "*" : "")}{(group.IsExpanded ? "" : "-")}"
                + $"{Mark(GroupBadge(group.DefaultMCPAccess))} "
                + $"{entry.Profiles.Count(profile => _coordinator.Sessions.ProfileStatus(profile.Id).IsActive)}/{entry.Profiles.Count}";
            if (!group.IsExpanded) return head;
            return head + " [" + string.Join(' ', entry.Profiles.Select(profile =>
                $"{profile.UniqueName}{(profile.Id == focused ? "*" : "")}{Mark(_rows.TryGetValue(profile.Id, out var row) ? row.Shows ?? AccessBadge.None : AccessBadge.None)}")) + "]";
        });
        var line = $"sidebar \"{query}\" {string.Join(" | ", parts)}";
        if (line == _traced) return;
        _traced = line;
        _trace(line);
    }

    private static AccessBadge GroupBadge(MCPAccessLevel level) => level switch
    {
        MCPAccessLevel.ReadOnly => AccessBadge.ReadOnly,
        MCPAccessLevel.AlwaysAsk => AccessBadge.AlwaysAsk,
        MCPAccessLevel.AutoApprove => AccessBadge.AutoApprove,
        _ => AccessBadge.None,
    };

    private static Style MakeStretchedButton()
    {
        var template = new ControlTemplate(typeof(Button));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        template.VisualTree = content;
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(FocusableProperty, false));
        style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));
        style.Seal();
        return style;
    }

    private static Brush Faint(Brush color, double opacity)
    {
        var faint = color.Clone();
        faint.Opacity = opacity;
        faint.Freeze();
        return faint;
    }

    /// <summary>A row or a header pressed with the mouse, where (in the sidebar), and what a drag of it carries.</summary>
    private readonly record struct Press(Guid Id, Point At, UIElement Source, string Format);

    // ---- Badges ----

    private enum AccessBadge
    {
        None,
        AutoApprove,
        Temporary,
        AlwaysAsk,
        ReadOnly,
    }

    /// <summary>macOS <c>MCPAccessSquareBadge</c>: a rounded square, so it is not taken for the round status dot.</summary>
    private static Border BadgeView(AccessBadge badge, double size, Func<string> help)
    {
        var (color, glyph) = badge switch
        {
            AccessBadge.AutoApprove => (McpLook.Green, SidebarGlyphs.Check),
            AccessBadge.Temporary => (McpLook.Green, SidebarGlyphs.Clock),
            AccessBadge.AlwaysAsk => (McpLook.Orange, SidebarGlyphs.Important),
            _ => (McpLook.Red, SidebarGlyphs.Lock),
        };
        var view = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(3),
            Background = Faint(color, 0.22),
            BorderBrush = color,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = McpLook.Icons,
                FontSize = Math.Max(6.5, size * 0.54),
                FontWeight = FontWeights.Bold,
                Foreground = color,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            ToolTip = "",
        };
        view.ToolTipOpening += (_, _) => view.ToolTip = help();
        return view;
    }

    private string BadgeHelp(AccessBadge badge, Guid profileId) => badge switch
    {
        AccessBadge.AutoApprove => L10n.Tr("badge.mcp.auto_approve"),
        AccessBadge.AlwaysAsk => L10n.Tr("badge.mcp.always_ask"),
        AccessBadge.ReadOnly => L10n.Tr("badge.mcp.read_only"),
        _ => L10n.Tr("badge.mcp.temporary", Remaining(_mcp.Approvals.TemporaryGrantExpiration(profileId))),
    };

    private static string Remaining(DateTimeOffset? expiresAt)
    {
        var seconds = expiresAt is { } end ? Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds)) : 0;
        return seconds >= 60
            ? L10n.Tr("common.minutes_short", (int)Math.Ceiling(seconds / 60.0))
            : L10n.Tr("common.seconds_short", seconds);
    }

    private static Button HeaderButton(string glyph, string help, string automationId, Action click)
    {
        var button = PaneView.IconButton(glyph, help, click);
        button.FontFamily = McpLook.Icons;
        button.FontSize = 10;
        button.Width = 22;
        button.Height = 22;
        AutomationProperties.SetAutomationId(button, automationId);
        return button;
    }

    // ---- A group ----

    private sealed class GroupSection
    {
        private readonly Sidebar _owner;
        private readonly Guid _groupId;
        private readonly AutomationBorder _header;
        private readonly Button _chevron;
        private readonly TextBlock _icon = new() { FontFamily = McpLook.Icons, FontSize = 12, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _name = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _badgeSlot = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 2, 0) };
        private readonly Button _up;
        private readonly Button _down;
        private readonly Button _add;
        private readonly Button _broadcast;
        private readonly TextBlock _countText = new() { FontSize = 10.5 };
        private readonly Border _count;
        private readonly TextBlock _emptyHint;
        private TerminalGroup _group = new();
        private AccessBadge? _badge;
        private bool _selected;
        private bool _dropTarget;

        public GroupSection(Sidebar owner, Guid groupId)
        {
            _owner = owner;
            _groupId = groupId;
            _chevron = HeaderButton(SidebarGlyphs.ChevronDown, "", "", () =>
            {
                owner._coordinator.SelectGroup(groupId);
                owner._coordinator.Store.ToggleGroupExpanded(groupId);
            });
            _up = HeaderButton(SidebarGlyphs.Up, Shortcuts.ForWindows(L10n.Tr("sidebar.group.move_up.help")), "", () => owner._coordinator.Store.MoveGroupBy(groupId, -1));
            _down = HeaderButton(SidebarGlyphs.Down, Shortcuts.ForWindows(L10n.Tr("sidebar.group.move_down.help")), "", () => owner._coordinator.Store.MoveGroupBy(groupId, 1));
            _add = HeaderButton(SidebarGlyphs.Add, Shortcuts.ForWindows(L10n.Tr("sidebar.group.add_terminal.help")), "", () =>
            {
                owner._coordinator.SelectGroup(groupId);
                owner._editors.NewTerminal(groupId);
            });
            _broadcast = HeaderButton(SidebarGlyphs.Broadcast, L10n.Tr("sidebar.group.broadcast.help"), "", () => owner._coordinator.ToggleBroadcastBar(groupId));
            _buttons.Children.Add(_up);
            _buttons.Children.Add(_down);
            _buttons.Children.Add(_add);
            _buttons.Children.Add(_broadcast);
            _count = new Border { Child = _countText, CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 0, 5, 1), VerticalAlignment = VerticalAlignment.Center };

            var title = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent, MinHeight = 22 };
            title.Children.Add(_icon);
            title.Children.Add(_name);
            var line = new DockPanel();
            SetDock(_chevron, Dock.Left);
            line.Children.Add(_chevron);
            SetDock(_count, Dock.Right);
            line.Children.Add(_count);
            SetDock(_buttons, Dock.Right);
            line.Children.Add(_buttons);
            SetDock(_badgeSlot, Dock.Right);
            line.Children.Add(_badgeSlot);
            line.Children.Add(title);
            _header = new AutomationBorder
            {
                Child = line,
                Padding = new Thickness(2, 3, 6, 3),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                AllowDrop = true,
                Background = Brushes.Transparent,
            };
            owner.AttachMenu(_header, FillMenu);
            _header.MouseEnter += (_, _) => Paint();
            _header.MouseLeave += (_, _) => Paint();
            title.MouseLeftButtonDown += (_, e) => owner._press = new Press(groupId, e.GetPosition(owner), _header, GroupFormat);
            title.MouseLeftButtonUp += (_, _) =>
            {
                if (owner._press is not { } press || press.Id != groupId) return;
                owner._press = null;
                owner._coordinator.SelectGroup(groupId);
                if (owner._coordinator.Store.GroupById(groupId) is { IsExpanded: false }) owner._coordinator.Store.ToggleGroupExpanded(groupId);
            };
            _header.DragOver += OnDragOver;
            _header.DragEnter += OnDragOver;
            _header.DragLeave += (_, _) => SetDropTarget(false);
            _header.Drop += OnDrop;

            _emptyHint = new TextBlock
            {
                Text = L10n.Tr("sidebar.group.empty_hint"),
                FontSize = 10.5,
                Foreground = Palette.Secondary,
                Opacity = 0.6,
                Margin = new Thickness(22, 4, 0, 4),
            };
            Root.Children.Add(_header);
            Root.Children.Add(_emptyHint);
            Root.Children.Add(Rows);
        }

        public StackPanel Root { get; } = new() { Margin = new Thickness(0, 0, 0, 6) };

        public StackPanel Rows { get; } = new() { Margin = new Thickness(8, 2, 0, 0) };

        public void Update(TerminalGroup group, int active, int total, bool selected, bool canMoveUp, bool canMoveDown, bool canMove)
        {
            _group = group;
            _selected = selected;
            var key = AutomationKey(group.Name);
            AutomationProperties.SetAutomationId(_header, $"group-{key}");
            AutomationProperties.SetAutomationId(_chevron, $"group-{key}-toggle");
            AutomationProperties.SetAutomationId(_up, $"group-{key}-up");
            AutomationProperties.SetAutomationId(_down, $"group-{key}-down");
            AutomationProperties.SetAutomationId(_add, $"group-{key}-add");
            AutomationProperties.SetAutomationId(_broadcast, $"group-{key}-broadcast");
            AutomationProperties.SetName(_header, group.Name);
            _chevron.Content = group.IsExpanded ? SidebarGlyphs.ChevronDown : SidebarGlyphs.ChevronRight;
            _chevron.ToolTip = L10n.Tr(group.IsExpanded ? "sidebar.group.collapse" : "sidebar.group.expand");
            _icon.Text = GroupIcons.Glyph(group.IconName);
            _icon.Foreground = Palette.FromHex(group.AccentColor);
            _name.Text = group.Name;
            _up.IsEnabled = canMoveUp;
            _down.IsEnabled = canMoveDown;
            _up.Visibility = _down.Visibility = canMove ? Visibility.Visible : Visibility.Collapsed;
            _up.Opacity = canMoveUp ? 1 : 0.3;
            _down.Opacity = canMoveDown ? 1 : 0.3;
            var badge = GroupBadge(group.DefaultMCPAccess);
            if (badge != _badge)
            {
                _badge = badge;
                _badgeSlot.Child = badge == AccessBadge.None ? null : BadgeView(badge, 12, () => _owner.BadgeHelp(badge, Guid.Empty));
            }
            _countText.Text = $"{active}/{total}";
            _countText.Foreground = active > 0 ? Palette.Running : Palette.Secondary;
            _count.Background = active > 0 ? Faint(Palette.Running, 0.18) : Faint(Palette.Secondary, 0.12);
            _emptyHint.Visibility = group.IsExpanded && total == 0 ? Visibility.Visible : Visibility.Collapsed;
            Rows.Visibility = group.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
            Paint();
        }

        private void Paint()
        {
            var accent = Palette.FromHex(_group.AccentColor);
            _name.Foreground = _selected ? accent : Palette.Primary;
            _buttons.Visibility = _header.IsMouseOver || _selected ? Visibility.Visible : Visibility.Collapsed;
            _header.Background = _dropTarget ? DropFill : _selected ? Faint(accent, 0.14) : _header.IsMouseOver ? HoverFill : Brushes.Transparent;
            _header.BorderBrush = _dropTarget ? Palette.Accent : _selected ? Faint(accent, 0.45) : Brushes.Transparent;
        }

        private void SetDropTarget(bool on)
        {
            if (_dropTarget == on) return;
            _dropTarget = on;
            Paint();
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            var accepted = Dragged(e, ProfileFormat) is not null || Dragged(e, GroupFormat) is { } groupId && groupId != _groupId;
            e.Effects = accepted ? DragDropEffects.Move : DragDropEffects.None;
            SetDropTarget(accepted);
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            SetDropTarget(false);
            e.Handled = true;
            if (Dragged(e, GroupFormat) is { } groupId)
            {
                if (groupId != _groupId) _owner._coordinator.Store.MoveGroupBefore(groupId, _groupId);
            }
            else if (Dragged(e, ProfileFormat) is { } profileId)
            {
                _owner._coordinator.MoveProfile(profileId, _groupId);
            }
        }

        private void FillMenu(ItemCollection items)
        {
            var coordinator = _owner._coordinator;
            var store = coordinator.Store;
            if (store.GroupById(_groupId) is not { } group) return;
            var groups = store.Groups;
            var index = IndexOf(groups, _groupId);
            items.Add(TabStrip.MenuItem(L10n.Tr("menu.new_terminal"), "group-menu-new-terminal", true, () => _owner._editors.NewTerminal(_groupId)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.open_all"), "group-menu-open-all", true, () => coordinator.OpenAllInGroup(group)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.close_all"), "group-menu-close-all", true, () => coordinator.CloseAllInGroup(group)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.broadcast_ellipsis"), "group-menu-broadcast", true, () => coordinator.ToggleBroadcastBar(_groupId)));
            items.Add(new Separator());
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.move_up"), "group-menu-move-up", index > 0, () => store.MoveGroupBy(_groupId, -1)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.move_down"), "group-menu-move-down", index >= 0 && index < groups.Count - 1, () => store.MoveGroupBy(_groupId, 1)));
            items.Add(new Separator());
            _owner.AccessMenu(items, "group-menu", group.DefaultMCPAccess, level => coordinator.SetGroupMCPAccess(level, _groupId));
            items.Add(TabStrip.MenuItem(L10n.Tr("common.edit_ellipsis"), "group-menu-edit", true, () => _owner._editors.EditGroup(group)));
            if (groups.Count > 1)
            {
                items.Add(new Separator());
                items.Add(TabStrip.MenuItem(L10n.Tr("common.delete"), "group-menu-delete", true, () => coordinator.DeleteGroup(group)));
            }
        }
    }

    // ---- A terminal ----

    private sealed class Row
    {
        private readonly Sidebar _owner;
        private readonly AutomationBorder _view;
        private readonly Ellipse _dot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _name = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _badgeSlot = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _subtitle = new() { FontSize = 10.5, Foreground = Palette.Secondary, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _sessionsText = new() { FontFamily = McpLook.Mono, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Palette.Accent };
        private readonly Border _sessions;
        private readonly TextBlock _kindText = new() { FontFamily = McpLook.Mono, FontSize = 9, FontWeight = FontWeights.Bold };
        private readonly Border _kind;
        private readonly Border _dropLine = new() { Height = 2, Background = Palette.Accent, Visibility = Visibility.Collapsed };
        private TerminalProfile _profile = new();
        private Guid _groupId;
        private bool _focused;

        public Row(Sidebar owner, Guid profileId)
        {
            _owner = owner;
            ProfileId = profileId;
            _sessions = new Border { Child = _sessionsText, Background = Faint(Palette.Accent, 0.18), CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _kind = new Border { Child = _kindText, CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

            var nameLine = new DockPanel { LastChildFill = false };
            nameLine.Children.Add(_name);
            nameLine.Children.Add(_badgeSlot);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(nameLine);
            text.Children.Add(_subtitle);
            var line = new DockPanel();
            SetDock(_dot, Dock.Left);
            line.Children.Add(_dot);
            SetDock(_kind, Dock.Right);
            line.Children.Add(_kind);
            SetDock(_sessions, Dock.Right);
            line.Children.Add(_sessions);
            line.Children.Add(text);
            var content = new Grid();
            content.Children.Add(line);
            _dropLine.VerticalAlignment = VerticalAlignment.Top;
            _dropLine.Margin = new Thickness(-8, -6, -8, 0);
            content.Children.Add(_dropLine);
            _view = new AutomationBorder
            {
                Child = content,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 2),
                CornerRadius = new CornerRadius(6),
                AllowDrop = true,
                Background = Brushes.Transparent,
            };
            owner.AttachMenu(_view, FillMenu);
            _view.MouseEnter += (_, _) => Paint();
            _view.MouseLeave += (_, _) => Paint();
            _view.MouseLeftButtonDown += (_, e) => owner._press = new Press(profileId, e.GetPosition(owner), _view, ProfileFormat);
            _view.MouseLeftButtonUp += (_, _) =>
            {
                if (owner._press is not { } press || press.Id != profileId) return;
                owner._press = null;
                if (owner._coordinator.Store.ProfileById(profileId) is { } profile) owner._coordinator.OpenProfileInTab(profile);
            };
            _view.DragEnter += OnDragOver;
            _view.DragOver += OnDragOver;
            _view.DragLeave += (_, _) => _dropLine.Visibility = Visibility.Collapsed;
            _view.Drop += OnDrop;
        }

        public Guid ProfileId { get; }

        public UIElement Root => _view;

        /// <summary>The badge the row shows; null before its first update.</summary>
        public AccessBadge? Shows { get; private set; }

        public void Update(TerminalProfile profile, TerminalGroup group, TerminalSessionStatus status, int sessions, bool focused, AccessBadge badge)
        {
            _profile = profile;
            _groupId = group.Id;
            _focused = focused;
            AutomationProperties.SetAutomationId(_view, $"row-{AutomationKey(profile.UniqueName)}");
            AutomationProperties.SetName(_view, profile.UniqueName);
            _dot.Fill = StatusLook.Brush(status);
            _dot.ToolTip = StatusLook.Help(status);
            _name.Text = profile.UniqueName;
            _name.FontWeight = focused ? FontWeights.SemiBold : FontWeights.Medium;
            _name.Foreground = focused ? Palette.Accent : Palette.Primary;
            _subtitle.Text = profile.Subtitle;
            _sessions.Visibility = sessions > 1 ? Visibility.Visible : Visibility.Collapsed;
            _sessionsText.Text = $"×{sessions}";
            _sessions.ToolTip = L10n.Tr("sidebar.row.active_sessions.help", sessions);
            var ssh = profile.Kind == TerminalKind.Ssh;
            _kindText.Text = ssh ? "SSH" : "LOC";
            var kindColor = ssh ? Palette.Accent : Palette.Running;
            _kindText.Foreground = kindColor;
            _kind.Background = Faint(kindColor, ssh ? 0.18 : 0.15);
            if (badge != Shows)
            {
                Shows = badge;
                _badgeSlot.Child = badge == AccessBadge.None ? null : BadgeView(badge, 13, () => _owner.BadgeHelp(badge, ProfileId));
            }
            Paint();
        }

        private void Paint() =>
            _view.Background = _focused ? AccentFill : _view.IsMouseOver ? HoverFill : Brushes.Transparent;

        private void OnDragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (Dragged(e, ProfileFormat) is not { } dragged || dragged == ProfileId)
            {
                e.Effects = DragDropEffects.None;
                _dropLine.Visibility = Visibility.Collapsed;
                return;
            }
            e.Effects = DragDropEffects.Move;
            var edge = SidebarDrop.Edge(e.GetPosition(_view).Y, _view.ActualHeight);
            _dropLine.VerticalAlignment = edge == RowDropEdge.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            _dropLine.Margin = edge == RowDropEdge.Top ? new Thickness(-8, -6, -8, 0) : new Thickness(-8, 0, -8, -6);
            _dropLine.Visibility = Visibility.Visible;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            _dropLine.Visibility = Visibility.Collapsed;
            e.Handled = true;
            if (Dragged(e, ProfileFormat) is not { } dragged || dragged == ProfileId) return;
            var coordinator = _owner._coordinator;
            if (SidebarDrop.Edge(e.GetPosition(_view).Y, _view.ActualHeight) == RowDropEdge.Top) coordinator.MoveProfile(dragged, _groupId, ProfileId);
            else coordinator.MoveProfileAfter(dragged, _groupId, ProfileId);
        }

        private void FillMenu(ItemCollection items)
        {
            var coordinator = _owner._coordinator;
            if (coordinator.Store.ProfileById(ProfileId) is not { } profile) return;
            var status = coordinator.Sessions.ProfileStatus(ProfileId);
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.open"), "row-menu-open", true, () => coordinator.OpenProfileInTab(profile)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.open_new_tab"), "row-menu-open-new-tab", true, () => coordinator.OpenProfileInTab(profile, forceNew: true)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.split_right"), "row-menu-split-right", true, () => coordinator.OpenProfileInSplit(profile, SplitAxis.Horizontal)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.split_down"), "row-menu-split-down", true, () => coordinator.OpenProfileInSplit(profile, SplitAxis.Vertical)));
            items.Add(new Separator());
            if (status.IsActive || status.IsDisconnected)
            {
                items.Add(TabStrip.MenuItem(L10n.Tr("ctx.reconnect"), "row-menu-reconnect", true, () => coordinator.ReconnectProfile(profile)));
                if (status.IsDisconnected && profile.Kind == TerminalKind.Ssh)
                {
                    items.Add(TabStrip.MenuItem(L10n.Tr("ctx.auto_reconnect"), "row-menu-auto-reconnect", true, () => coordinator.StartAutoReconnect(profile)));
                }
                items.Add(TabStrip.MenuItem(L10n.Tr("ctx.disconnect"), "row-menu-disconnect", true, () => coordinator.DisconnectProfile(profile)));
                items.Add(new Separator());
            }
            items.Add(TabStrip.MenuItem(L10n.Tr("common.edit_ellipsis"), "row-menu-edit", true, () => _owner._editors.EditTerminal(profile)));
            items.Add(TabStrip.MenuItem(L10n.Tr("common.duplicate"), "row-menu-duplicate", true, () => Duplicate(profile)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.copy_name"), "row-menu-copy-name", true, () => CopyText(profile.UniqueName)));
            items.Add(TabStrip.MenuItem(L10n.Tr("ctx.copy_id"), "row-menu-copy-id", true, () => CopyText(Core.Text.SwiftText.UuidString(profile.Id))));
            _owner.AccessMenu(items, "row-menu", profile.McpAccess, level => coordinator.SetMCPAccess(level, ProfileId));
            var move = Submenu(L10n.Tr("ctx.move_to_group"), "row-menu-move-to");
            foreach (var target in coordinator.Store.Groups.Where(group => group.Id != profile.GroupId))
            {
                move.Items.Add(TabStrip.MenuItem(target.Name, $"row-menu-move-to-{AutomationKey(target.Name)}", true, () => coordinator.MoveProfile(ProfileId, target.Id)));
            }
            move.IsEnabled = move.Items.Count > 0;
            items.Add(move);
            items.Add(new Separator());
            items.Add(TabStrip.MenuItem(L10n.Tr("common.delete"), "row-menu-delete", true, () => coordinator.DeleteProfile(profile)));
        }

        private void Duplicate(TerminalProfile profile)
        {
            TerminalProfile copy;
            try
            {
                copy = _owner._coordinator.Store.DuplicateProfile(profile.Id);
            }
            catch (WorkspaceStoreException)
            {
                // macOS: try?
                return;
            }
            _owner._editors.EditTerminal(copy);
        }
    }

    /// <summary>A name as part of an automation id: spaces become dashes, so a driver step (split at spaces) can name it.</summary>
    internal static string AutomationKey(string name) => name.Replace(' ', '-');
}
