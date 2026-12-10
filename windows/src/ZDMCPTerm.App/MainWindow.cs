using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.App.Workspace;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App;

/// <summary>
/// The workspace window (macOS <c>MainWindowView</c>'s toolbar, tab bar and terminal area): the shown group's tabs and
/// the selected tab's split panes, from an <see cref="AppCoordinator"/> on this window's thread, and its MCP part: the
/// server's state and the activity log at the right of the toolbar row, the log beside the terminals and the waiting
/// requests' cards over them, from an <see cref="MCPCoordinator"/>. The sidebar and the other macOS menus come in
/// later UI slices (docs/WINDOWS_PORT.ko.md).
/// </summary>
/// <remarks>
/// <para>The coordinator's <see cref="AppCoordinator.Changed"/> only schedules a reconcile, which runs once for a
/// burst of changes and never inside another: it keeps one <see cref="TerminalView"/> per session, one pane per pane
/// id and one split per split id, and moves them only when the tree around them changes. Only the selected tab is
/// laid out, as on macOS, so a terminal opened in a tab that is not shown keeps its size until it is.</para>
/// <para>A session's title or status only refreshes the tab strip and the window's title; the panes follow their own
/// sessions.</para>
/// <para>Keyboard focus follows the model after a reconcile's layout: a <see cref="AppCoordinator.FocusRequested"/>
/// session, the model's focused session when it changed (a closed pane), or that session when nothing in the window
/// has focus. A control of the window that has focus (a menu, a field) keeps it. The window is never activated for
/// it; an inactive window only remembers the element for when it is activated.</para>
/// <para>The approval cards take neither focus nor keys: a request waits for the mouse, as on macOS. A request that
/// starts waiting while the window is in the background flashes its taskbar button.</para>
/// </remarks>
internal sealed class MainWindow : Window
{
    private const string AppTitle = "zdmcpterm";
    private readonly AppOptions _options;
    private readonly RenderStats _stats;
    private readonly SessionManager _sessions;
    private readonly AppCoordinator _coordinator;
    private readonly MCPCoordinator _mcp;
    private readonly TabStrip _tabStrip;
    private readonly Sidebar _sidebar;
    private readonly ColumnDefinition _sidebarColumn = new() { Width = new GridLength(268), MinWidth = 230, MaxWidth = 360 };
    private readonly GridSplitter _splitter;
    private readonly EditorCommands _editors;
    private readonly McpBar _mcpBar;
    private readonly BroadcastBar _broadcastBar;
    private readonly BroadcastBanner _broadcastBanner;
    private readonly Button _broadcastButton;
    private readonly SpecialKeysBar _specialKeysBar;
    private readonly ApprovalOverlay _approvals;
    private readonly ActivityDrawer _activity;
    private readonly Border _paneArea = new() { Background = Brushes.Black };
    private readonly UIElement _emptyView;
    private readonly Dictionary<Guid, TerminalView> _views = [];
    private readonly Dictionary<Guid, PaneView> _panes = [];
    private readonly Dictionary<Guid, SplitView> _splits = [];
    private readonly Dictionary<Guid, (TerminalSessionController Controller, Action Handler, string? Title, string Status)> _watched = [];
    private bool _reconcileScheduled;
    private bool _refreshScheduled;
    private bool _reconciling;
    private bool _focusScheduled;
    private Guid? _pendingFocus;
    private Guid? _appliedFocus;
    private string? _lastTrace;
    private bool _alertShowing;
    private Guid? _exitSession;
    private bool _exitLogged;
    private string? _mcpState;
    private bool _mcpClosed;
    private bool _mcpAnswering;
    private bool _closed;
    private double _sidebarWidth = 268;
    private Action? _refreshEmptyView;

    public MainWindow(AppOptions options)
    {
        _options = options;
        Title = AppTitle;
        // macOS's smallest content (ZDMCPTermApp.swift, frame minWidth 960, minHeight 620), here the window's size with
        // its frame and title bar (docs/WINDOWS_PORT.ko.md, 51).
        MinWidth = 960;
        MinHeight = 620;
        Width = options.Width;
        Height = options.Height;
        Background = Palette.Window;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TextOptions.SetTextRenderingMode(this, options.TextRendering);
        TextOptions.SetTextHintingMode(this, options.TextHinting);
        _stats = new RenderStats(options.LogPath);

        var store = new WorkspaceStore(options.StorePath);
        // The window is made before Application.Run installs the dispatcher's context, so it is made here.
        _sessions = new SessionManager(new DispatcherSynchronizationContext(Dispatcher));
        _coordinator = new AppCoordinator(store, _sessions);
        // The stored language before any text is made, and the theme before any session starts.
        _coordinator.ApplyStoredAppearance();
        _coordinator.AppearanceChanged += OnAppearanceChanged;
        _coordinator.Changed += ScheduleReconcile;
        _coordinator.FocusRequested += OnFocusRequested;
        _sessions.SessionsChanged += WatchSessions;
        _mcp = new MCPCoordinator(_coordinator, options.McpPort);
        _mcp.Changed += OnMCPChanged;
        _mcp.AttentionRequested += OnAttentionRequested;

        var editors = new EditorCommands(
            groupId => OpenProfileEditor(() => ProfileDraft.ForNew(store, groupId ?? _coordinator.ActiveGroupId)),
            profile => OpenProfileEditor(() => store.ProfileById(profile.Id) is { } current ? ProfileDraft.ForEdit(current) : null),
            () => OpenGroupEditor(GroupDraft.ForNew),
            group => OpenGroupEditor(() => store.GroupById(group.Id) is { } current ? GroupDraft.ForEdit(current) : null));
        _editors = editors;
        _tabStrip = new TabStrip(_coordinator, () => editors.NewTerminal(null), Trace);
        _sidebar = new Sidebar(_coordinator, _mcp, editors, OpenMCPSettings, Trace);
        store.Changed += OnStoreChanged;
        _mcpBar = new McpBar(ToggleActivity, OpenMCPSettings);
        _broadcastBar = new BroadcastBar(_coordinator, Trace);
        _broadcastBanner = new BroadcastBanner(_coordinator);
        _approvals = new ApprovalOverlay(_mcp, () => store.SecurityPolicy.TemporaryApprovalMinutes, Trace);
        _activity = new ActivityDrawer(_mcp, ToggleActivity, OpenMCPSettings);
        _emptyView = EmptyView();
        // The macOS window toolbar's buttons have a row of their own over the tab strip, which then has the window's
        // width (docs/WINDOWS_PORT.ko.md, 51): the sidebar's toggle on the left; the special keys, the broadcast
        // button, the activity log and MCP on the right.
        var toolbar = new DockPanel { Background = Palette.Window, Height = 34, LastChildFill = false };
        var toggle = PaneView.IconButton(SidebarGlyphs.Toggle, Shortcuts.SidebarToggleKeys, ToggleSidebar);
        toggle.FontFamily = McpLook.Icons;
        toggle.FontSize = 13;
        toggle.Width = 32;
        System.Windows.Automation.AutomationProperties.SetAutomationId(toggle, "sidebar-toggle");
        DockPanel.SetDock(toggle, Dock.Left);
        toolbar.Children.Add(toggle);
        DockPanel.SetDock(_mcpBar, Dock.Right);
        toolbar.Children.Add(_mcpBar);
        // The macOS toolbar's appearance button (⌘⌥T), between MCP and the broadcast button.
        var appearanceButton = PaneView.IconButton(SidebarGlyphs.Appearance, Shortcuts.ForWindows(L10n.Tr("toolbar.appearance.help")), OpenAppearance);
        appearanceButton.FontFamily = McpLook.Icons;
        appearanceButton.FontSize = 14;
        appearanceButton.Width = 32;
        appearanceButton.Height = 26;
        appearanceButton.Focusable = false;
        System.Windows.Automation.AutomationProperties.SetAutomationId(appearanceButton, "toolbar-appearance");
        System.Windows.Automation.AutomationProperties.SetName(appearanceButton, L10n.Tr("toolbar.appearance"));
        DockPanel.SetDock(appearanceButton, Dock.Right);
        toolbar.Children.Add(appearanceButton);
        // The macOS toolbar's broadcast button, orange while the bar is shown.
        _broadcastButton = PaneView.IconButton(SidebarGlyphs.Broadcast, Shortcuts.ForWindows(L10n.Tr("toolbar.broadcast.help")), () => _coordinator.ToggleBroadcastBar());
        _broadcastButton.FontFamily = McpLook.Icons;
        _broadcastButton.FontSize = 14;
        _broadcastButton.Width = 32;
        _broadcastButton.Height = 26;
        _broadcastButton.Focusable = false;
        System.Windows.Automation.AutomationProperties.SetAutomationId(_broadcastButton, "toolbar-broadcast");
        System.Windows.Automation.AutomationProperties.SetName(_broadcastButton, L10n.Tr("toolbar.broadcast"));
        DockPanel.SetDock(_broadcastButton, Dock.Right);
        toolbar.Children.Add(_broadcastButton);
        // The macOS toolbar's special keys, left of the broadcast button.
        _specialKeysBar = new SpecialKeysBar(_coordinator, _mcp, Trace);
        DockPanel.SetDock(_specialKeysBar, Dock.Right);
        toolbar.Children.Add(_specialKeysBar);
        _coordinator.SpecialKeysChanged += _specialKeysBar.Refresh;
        _coordinator.SpecialKeysRequested += OpenSpecialKeys;
        var top = new StackPanel();
        top.Children.Add(new Border { BorderBrush = Palette.Separator, BorderThickness = new Thickness(0, 0, 0, 1), Child = toolbar });
        top.Children.Add(_tabStrip);
        var panes = new Grid();
        panes.Children.Add(_paneArea);
        panes.Children.Add(_approvals);
        // The live keys' banner over the terminals and the broadcast bar under them, beside the activity log.
        var terminals = new DockPanel();
        DockPanel.SetDock(_broadcastBanner, Dock.Top);
        terminals.Children.Add(_broadcastBanner);
        DockPanel.SetDock(_broadcastBar, Dock.Bottom);
        terminals.Children.Add(_broadcastBar);
        terminals.Children.Add(panes);
        var body = new DockPanel();
        var drawerLine = new Border { Width = 1, Background = Palette.Separator };
        drawerLine.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = _activity });
        DockPanel.SetDock(_activity, Dock.Right);
        body.Children.Add(_activity);
        DockPanel.SetDock(drawerLine, Dock.Right);
        body.Children.Add(drawerLine);
        body.Children.Add(terminals);
        var main = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        main.Children.Add(top);
        main.Children.Add(body);
        // The sidebar's width is the user's, between macOS's 230 and 360 (268 at first).
        _splitter = new GridSplitter
        {
            Width = 5,
            Background = Palette.Separator,
            BorderBrush = Palette.Window,
            BorderThickness = new Thickness(2, 0, 2, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Focusable = false,
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(_splitter, "sidebar-splitter");
        var layout = new Grid();
        layout.ColumnDefinitions.Add(_sidebarColumn);
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });
        Grid.SetColumn(_splitter, 1);
        Grid.SetColumn(main, 2);
        layout.Children.Add(_sidebar);
        layout.Children.Add(_splitter);
        layout.Children.Add(main);
        Content = layout;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += OnClosed;

        var fonts = new FontSet(TerminalFontFamily, TerminalFontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        _stats.Write($"start: store {store.StoragePath}; font {fonts.FamilyName} {TerminalFontSize} dip, cell {fonts.CellWidth:F2}x{fonts.CellHeight:F2}, "
            + $"WPF render tier {RenderCapability.Tier >> 16}, text {options.TextRendering}/{options.TextHinting}");
        OpenFirstTerminal(store);
        _mcp.Bootstrap();
        OnMCPChanged();
        _exitSession = _coordinator.FocusedSessionId;
        WatchSessions();
        ScheduleReconcile();
        TraceAppearance(TimeSpan.FromMilliseconds(2500));
    }

    /// <summary>The workspace's first terminal, or with <c>--shell</c>/<c>--startup</c> a new one with them.</summary>
    private void OpenFirstTerminal(WorkspaceStore store)
    {
        if (_options.Shell is null && _options.StartupCommand is null)
        {
            _coordinator.Bootstrap();
            return;
        }
        var group = _coordinator.ActiveGroup ?? store.Groups[0];
        var profile = store.CreateProfile(NameValidator.SuggestUniqueName("spike", store.Profiles), group.Id, TerminalKind.Local,
            localShell: _options.Shell, startupCommand: _options.StartupCommand);
        _coordinator.OpenProfileInTab(profile);
    }

    // ---- Reconcile ----

    private void ScheduleReconcile()
    {
        if (_reconcileScheduled || _closed) return;
        _reconcileScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, Reconcile);
    }

    private void Reconcile()
    {
        _reconcileScheduled = false;
        if (_closed || _reconciling) return;
        _reconciling = true;
        try
        {
            foreach (var (sessionId, view) in _views.Where(entry => _sessions.Controller(entry.Key) is null).ToList())
            {
                WorkspaceTree.Detach(view);
                view.Dispose();
                _views.Remove(sessionId);
            }
            var tab = _coordinator.SelectedTab;
            var panes = new HashSet<Guid>();
            var splits = new HashSet<Guid>();
            var root = tab is null ? _emptyView : Build(tab, tab.RootNode, tab.RootNode.PaneCount > 1, panes, splits);
            foreach (var paneId in _panes.Keys.Where(id => !panes.Contains(id)).ToList())
            {
                WorkspaceTree.Detach(_panes[paneId]);
                _panes[paneId].Dispose();
                _panes.Remove(paneId);
            }
            foreach (var splitId in _splits.Keys.Where(id => !splits.Contains(id)).ToList())
            {
                WorkspaceTree.Detach(_splits[splitId]);
                _splits.Remove(splitId);
            }
            if (!ReferenceEquals(_paneArea.Child, root))
            {
                WorkspaceTree.Detach(root);
                _paneArea.Child = root;
            }
            RefreshStrip();
            if (_coordinator.AlertMessage is { } alert && !_alertShowing)
            {
                _alertShowing = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => ShowAlert(alert));
            }
            TraceTree();
        }
        finally
        {
            _reconciling = false;
        }
        ScheduleFocus();
    }

    /// <summary>A session's title or status changed: the strip and the window's title show them.</summary>
    private void ScheduleRefresh()
    {
        if (_refreshScheduled || _closed) return;
        _refreshScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            _refreshScheduled = false;
            if (_closed || _reconciling) return;
            RefreshStrip();
            TraceTree();
        });
    }

    private void RefreshStrip()
    {
        _tabStrip.Rebuild();
        _sidebar.Refresh();
        _broadcastBar.Refresh();
        _broadcastBanner.Refresh();
        _broadcastButton.Foreground = _coordinator.IsShowingBroadcastBar ? McpLook.Orange : Palette.Secondary;
        _refreshEmptyView?.Invoke();
        var tab = _coordinator.SelectedTab;
        Title = tab is null ? AppTitle : $"{_coordinator.TabTitle(tab)} - {AppTitle}";
    }

    private UIElement Build(WorkspaceTab tab, SplitNode node, bool multiPane, HashSet<Guid> panes, HashSet<Guid> splits)
    {
        switch (node)
        {
            case SplitNode.Leaf leaf:
                panes.Add(leaf.PaneId);
                if (!_panes.TryGetValue(leaf.PaneId, out var pane))
                {
                    pane = new PaneView(_coordinator, tab.Id, leaf.PaneId, leaf.SessionId);
                    _panes[leaf.PaneId] = pane;
                }
                pane.Update(tab.Id, leaf.PaneId == tab.FocusedPaneId, multiPane);
                if (ViewFor(leaf.SessionId) is { } view) pane.Show(view);
                return pane;
            case SplitNode.Split split:
                splits.Add(split.SplitId);
                if (!_splits.TryGetValue(split.SplitId, out var splitView))
                {
                    splitView = new SplitView(_coordinator, split.SplitId);
                    _splits[split.SplitId] = splitView;
                }
                var first = Build(tab, split.First, multiPane, panes, splits);
                var second = Build(tab, split.Second, multiPane, panes, splits);
                splitView.Update(tab.Id, split.Axis, split.Ratio, first, second);
                return splitView;
            default:
                throw new InvalidOperationException($"unknown split node {node}");
        }
    }

    /// <summary>The terminals' font: <c>--font</c>, else the look's (a font Windows lacks, such as macOS's "SF
    /// Mono", falls back in <see cref="FontSet"/>).</summary>
    private string? TerminalFontFamily => _options.FontFamily ?? NonEmpty(_coordinator.Store.Appearance.FontFamily);

    /// <summary><c>--font-size</c>, else the look's, within 9–32.</summary>
    private double TerminalFontSize => _options.FontSize
        ?? Math.Clamp(_coordinator.Store.Appearance.FontSize, AppCoordinator.MinFontSize, AppCoordinator.MaxFontSize);

    private static string? NonEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>The look changed: every view takes the font, and draws again in the theme's colours.</summary>
    private void OnAppearanceChanged()
    {
        foreach (var view in _views.Values)
        {
            view.SetFont(TerminalFontFamily, TerminalFontSize);
            view.Redraw();
        }
        TraceAppearance(TimeSpan.FromMilliseconds(400));
    }

    /// <summary>The look, and after <paramref name="delay"/> what the shown views drew with it and their grids
    /// (<c>appearance drawn ab12:1e1e2e</c>), for the window check.</summary>
    private void TraceAppearance(TimeSpan delay)
    {
        if (!_options.TraceUI) return;
        var theme = _coordinator.Theme;
        Trace($"appearance theme \"{theme.Name}\" background {theme.Background} font {TerminalFontFamily ?? "default"} {TerminalFontSize}");
        var after = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = delay };
        after.Tick += (_, _) =>
        {
            after.Stop();
            if (_closed) return;
            Trace("appearance drawn " + string.Join(" ", _views.Where(entry => entry.Value.IsVisible)
                .Select(entry => $"{_sessions.Controller(entry.Key)?.ShortSessionId ?? "gone"}:{entry.Value.DrawnBackground}")
                .Order(StringComparer.Ordinal)));
            TraceTree();
        };
        after.Start();
    }

    /// <summary>The session's view, made the first time the session is shown.</summary>
    private TerminalView? ViewFor(Guid sessionId)
    {
        if (_views.TryGetValue(sessionId, out var view)) return view;
        if (_sessions.Controller(sessionId) is not { } controller) return null;
        view = new TerminalView(controller, TerminalFontFamily, TerminalFontSize, _stats) { Trace = _options.Trace };
        var dropped = view;
        view.FilesDropped += paths => OnFilesDropped(sessionId, dropped, paths);
        _views[sessionId] = view;
        return view;
    }

    // ---- Dropped files ----

    private RemoteUploadPreferences? _uploadPreferences;

    /// <summary>Beside the workspace file, so a test run with its own <c>--store</c> keeps its own choices.</summary>
    private RemoteUploadPreferences UploadPreferences => _uploadPreferences ??= new RemoteUploadPreferences(System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_options.StorePath ?? WorkspaceStore.DefaultStoragePath())) ?? "",
        RemoteUploadPreferences.FileName));

    /// <summary>
    /// Files dropped on a terminal (macOS <c>ZDMCPTermTerminalView</c>'s drop): a local terminal gets their paths
    /// typed for its shell; an SSH terminal offers a menu at the pointer, to upload them to its host or to type the
    /// local paths.
    /// </summary>
    private void OnFilesDropped(Guid sessionId, TerminalView view, IReadOnlyList<string> paths)
    {
        if (_closed || _coordinator.ProfileForSession(sessionId) is not { } profile) return;
        Trace($"files dropped on {view.Controller.ShortSessionId} kind={(profile.Kind == TerminalKind.Ssh ? "ssh" : "local")} count={paths.Count}");
        // Dragged from Explorer, the window is behind it: bring it up, so the menu and the keys go to it.
        Activate();
        if (profile.Kind == TerminalKind.Local)
        {
            var shell = string.IsNullOrWhiteSpace(profile.LocalShell) ? DefaultShell.Path() : profile.LocalShell;
            view.Paste(DroppedPaths.Text(paths, DroppedPaths.SyntaxOf(shell)));
            OnFocusRequested(sessionId);
            return;
        }

        var menu = new ContextMenu { PlacementTarget = view, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        System.Windows.Automation.AutomationProperties.SetAutomationId(menu, "drop-menu");
        var upload = new MenuItem { Header = L10n.Tr("upload.menu.upload", paths.Count) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(upload, "drop-menu-upload");
        upload.Click += (_, _) => OpenRemoteUpload(sessionId, view, paths);
        var pasteLocal = new MenuItem { Header = L10n.Tr("upload.menu.paste_local") };
        System.Windows.Automation.AutomationProperties.SetAutomationId(pasteLocal, "drop-menu-paste-local");
        pasteLocal.Click += (_, _) =>
        {
            Trace("drop menu: paste local paths");
            // The host's shell reads them, so they are written for a POSIX shell, as on macOS.
            view.Paste(DroppedPaths.Text(paths, LocalShellSyntax.Posix));
            OnFocusRequested(sessionId);
        };
        menu.Items.Add(upload);
        menu.Items.Add(pasteLocal);
        menu.Closed += (_, _) => Trace("drop menu closed");
        menu.IsOpen = true;
        Trace("drop menu open");
    }

    /// <summary>The upload dialog for files dropped on an SSH terminal; one at a time.</summary>
    private void OpenRemoteUpload(Guid sessionId, TerminalView view, IReadOnlyList<string> paths) => Dispatcher.BeginInvoke(() =>
    {
        if (_closed || OwnedWindows.OfType<RemoteUploadDialog>().Any()) return;
        if (_sessions.Controller(sessionId) is not { } controller || _coordinator.ProfileForSession(sessionId) is not { } profile) return;
        var dialog = new RemoteUploadDialog(controller, profile, paths, UploadPreferences, Trace) { Owner = this };
        var uploaded = dialog.ShowDialog() == true;
        Trace($"upload window closed {(uploaded ? "uploaded" : "cancelled")}");
        if (uploaded && dialog.PasteText is { } text) view.Paste(text);
        OnFocusRequested(sessionId);
    });

    // ---- Focus ----

    private void OnFocusRequested(Guid sessionId)
    {
        _pendingFocus = sessionId;
        ScheduleReconcile();
    }

    /// <summary>After the layout of a reconcile, so a view added by it can take focus.</summary>
    private void ScheduleFocus()
    {
        if (_focusScheduled) return;
        _focusScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyFocus);
    }

    private void ApplyFocus()
    {
        _focusScheduled = false;
        if (_closed) return;
        // The views laid out by now have their grids.
        TraceTree();
        var model = _coordinator.FocusedSessionId;
        var target = _pendingFocus;
        _pendingFocus = null;
        if (target is null && model != _appliedFocus) target = model;
        if (target is null && model is { } shown && NothingFocused()) target = shown;
        _appliedFocus = model;
        if (target is not { } sessionId || !_views.TryGetValue(sessionId, out var view) || !view.IsVisible || view.IsKeyboardFocusWithin) return;
        if (IsActive) view.Focus();
        else FocusManager.SetFocusedElement(this, view);
        Trace($"focus {view.Controller.ShortSessionId}{(IsActive ? "" : " (window inactive)")}");
    }

    /// <summary>
    /// Focus is on no element of the window: not a terminal and not one of the window's controls, which keep it.
    /// An inactive window's element is the one it gives focus to when it is activated.
    /// </summary>
    private bool NothingFocused()
    {
        var focused = IsActive ? Keyboard.FocusedElement : FocusManager.GetFocusedElement(this);
        return focused is null || ReferenceEquals(focused, this) || focused is UIElement { IsVisible: false };
    }

    // ---- Sessions ----

    /// <summary>Follows each session's title and status, which the tab strip and the panes show.</summary>
    private void WatchSessions()
    {
        var live = _sessions.AllControllers().ToDictionary(controller => controller.SessionId);
        foreach (var sessionId in _watched.Keys.Where(id => !live.ContainsKey(id)).ToList())
        {
            var (controller, handler, _, _) = _watched[sessionId];
            controller.Changed -= handler;
            _watched.Remove(sessionId);
        }
        foreach (var (sessionId, controller) in live)
        {
            if (_watched.ContainsKey(sessionId)) continue;
            void Handler() => OnSessionChanged(controller);
            controller.Changed += Handler;
            _watched[sessionId] = (controller, Handler, controller.DynamicTitle, StatusText(controller.Status));
        }
        ScheduleReconcile();
    }

    private void OnSessionChanged(TerminalSessionController controller)
    {
        if (_watched.TryGetValue(controller.SessionId, out var watched))
        {
            var status = StatusText(controller.Status);
            if (watched.Status != status) Trace($"status {controller.ShortSessionId}: {status}");
            if (watched.Title != controller.DynamicTitle) Trace($"title {controller.ShortSessionId}: {controller.DynamicTitle}");
            _watched[controller.SessionId] = watched with { Title = controller.DynamicTitle, Status = status };
        }
        if (controller.SessionId == _exitSession && !controller.Status.IsActive && !_exitLogged)
        {
            _exitLogged = true;
            var code = controller.Status is TerminalSessionStatus.Disconnected { Code: { } exit } ? exit.ToString() : "none";
            _stats.Write($"exit {code}: {_stats.Summary()}");
            // Not from inside the session's event: closing disposes the session.
            if (_options.ExitOnEnd) Dispatcher.BeginInvoke(Close);
        }
        ScheduleRefresh();
    }

    private static string StatusText(TerminalSessionStatus status) => status switch
    {
        TerminalSessionStatus.Disconnected { Code: { } code } => $"disconnected {code}",
        TerminalSessionStatus.Disconnected => "disconnected",
        _ => status.GetType().Name.ToLowerInvariant(),
    };

    // ---- MCP ----

    /// <summary>The server's state, the waiting requests or the log changed.</summary>
    private void OnMCPChanged()
    {
        if (_closed) return;
        var state = _mcp.State switch
        {
            MCPHTTPServerState.Running running => $"running {running.Port}",
            MCPHTTPServerState.Failed failed => $"failed: {failed.Message}",
            _ => "stopped",
        };
        if (state != _mcpState)
        {
            _mcpState = state;
            Trace($"mcp {state}");
        }
        _mcpBar.Refresh(_mcp.State, _mcp.Approvals.PendingRequests.Count);
        _specialKeysBar.Refresh();
        _activity.Refresh();
        _sidebar.Refresh();
        // A card that went may have had the focus (its text was selected): the terminal takes it back.
        if (_approvals.Refresh()) ScheduleFocus();
    }

    private void OnAttentionRequested()
    {
        if (_closed || IsActive) return;
        Trace("attention");
        TaskbarFlash.Start(this);
    }

    private void ToggleActivity()
    {
        _activity.Show(!_activity.IsOpen);
        Trace($"activity {(_activity.IsOpen ? "open" : "closed")}");
        if (!_activity.IsOpen) ScheduleFocus();
    }

    /// <summary>Not from inside a key or click handler: the dialog runs its own loop.</summary>
    private void OpenMCPSettings() => Dispatcher.BeginInvoke(() =>
    {
        // Not while closing either: the server is gone while the window lets the last answers out.
        if (_closed || _mcpClosed || OwnedWindows.OfType<McpSettingsDialog>().Any()) return;
        Trace("mcp settings open");
        new McpSettingsDialog(_coordinator, _mcp, HelperPath) { Owner = this }.ShowDialog();
        Trace("mcp settings closed");
        ScheduleFocus();
    });

    /// <summary>The special keys window, on the slot asked for; one at a time.</summary>
    private void OpenSpecialKeys(int? slot) => Dispatcher.BeginInvoke(() =>
    {
        if (_closed || OwnedWindows.OfType<SpecialKeysDialog>().Any()) return;
        Trace($"special keys window open slot={slot?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}");
        var saved = new SpecialKeysDialog(_coordinator, slot, Trace) { Owner = this }.ShowDialog() == true;
        Trace($"special keys window closed {(saved ? "saved" : "cancelled")}");
        ScheduleFocus();
    });

    /// <summary>The appearance window (macOS theme sheet, ⌘⌥T); one at a time.</summary>
    private void OpenAppearance() => Dispatcher.BeginInvoke(() =>
    {
        if (_closed || OwnedWindows.OfType<AppearanceDialog>().Any()) return;
        Trace("appearance window open");
        new AppearanceDialog(_coordinator) { Owner = this }.ShowDialog();
        Trace("appearance window closed");
        ScheduleFocus();
    });

    // ---- Sidebar and editors ----

    /// <summary>Raised on the thread that changed the store, which need not be this one.</summary>
    private void OnStoreChanged() => Dispatcher.BeginInvoke(ScheduleRefresh);

    /// <summary>Hides the sidebar or shows it again at the width it had; the keys go back to the terminal if the
    /// search box had them.</summary>
    private void ToggleSidebar()
    {
        var show = _sidebar.Visibility != Visibility.Visible;
        if (show)
        {
            _sidebar.Visibility = Visibility.Visible;
            _splitter.Visibility = Visibility.Visible;
            _sidebarColumn.MinWidth = 230;
            _sidebarColumn.Width = new GridLength(_sidebarWidth);
        }
        else
        {
            _sidebarWidth = _sidebarColumn.ActualWidth > 0 ? _sidebarColumn.ActualWidth : _sidebarWidth;
            _sidebar.Visibility = Visibility.Collapsed;
            _splitter.Visibility = Visibility.Collapsed;
            _sidebarColumn.MinWidth = 0;
            _sidebarColumn.Width = new GridLength(0);
        }
        Trace($"sidebar {(show ? "shown" : "hidden")}");
        ScheduleFocus();
    }

    /// <summary>
    /// Opens the terminal editor from the window's loop (not inside a click or a menu), one editor at a time. The
    /// draft is made then, from the workspace as it is; null (the terminal went) opens nothing.
    /// </summary>
    private void OpenProfileEditor(Func<ProfileDraft?> draft) => OpenEditor("profile", () =>
        draft() is { } made ? new ProfileEditor(_coordinator, made) : null);

    private void OpenGroupEditor(Func<GroupDraft?> draft) => OpenEditor("group", () =>
        draft() is { } made ? new GroupEditor(_coordinator.Store, made) : null);

    private void OpenEditor(string name, Func<Window?> make) => Dispatcher.BeginInvoke(() =>
    {
        if (_closed || OwnedWindows.Count > 0 || make() is not { } editor) return;
        editor.Owner = this;
        Trace($"{name} editor open");
        var saved = editor.ShowDialog() == true;
        Trace($"{name} editor {(saved ? "saved" : "cancelled")}");
        ScheduleFocus();
    });

    /// <summary>Where MCP clients find the stdio bridge: beside the app, where packaging puts it
    /// (docs/WINDOWS_PORT.ko.md, 33).</summary>
    private static string HelperPath => System.IO.Path.Combine(AppContext.BaseDirectory, "zdmcpterm-mcp.exe");

    // ---- Keys, alerts, closing ----

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var commands = new WindowCommands(ToggleActivity, OpenMCPSettings, () => _editors.NewTerminal(null), _editors.NewGroup, ToggleSidebar, OpenAppearance);
        if (Shortcuts.TryRun(e, _coordinator, commands, out var name)) Trace($"shortcut {name}");
    }

    /// <summary>Over the dialog the user is in (the special keys window's Send now), else over the window.</summary>
    private void ShowAlert(string message)
    {
        Trace($"alert: {message}");
        var owner = OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsVisible && window.IsActive) ?? this;
        MessageBox.Show(owner, message, L10n.Tr("common.notice"), MessageBoxButton.OK, MessageBoxImage.Information);
        Trace("alert closed");
        _alertShowing = false;
        if (!_closed) _coordinator.DismissAlert();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        // A second close (Alt+F4 again) while the first lets the answers out: the first one closes. WPF takes it
        // in again without a guard of its own.
        if (_mcpAnswering)
        {
            e.Cancel = true;
            return;
        }
        CloseMCP();
    }

    /// <summary>
    /// The server first, while the window and the sessions are still up: the clients still waiting are turned down,
    /// and their answers, which the router writes from this thread, go out before the window does. By
    /// <see cref="Window.Closed"/> the app has asked to shut down, and this thread would not run them. A call still
    /// running after 2 s is cut.
    /// </summary>
    private void CloseMCP()
    {
        if (_mcpClosed) return;
        _mcpClosed = true;
        _approvals.Stop();
        _mcp.Changed -= OnMCPChanged;
        _mcp.AttentionRequested -= OnAttentionRequested;
        _mcp.Dispose();
        var answered = _mcp.WhenClientsAnswered();
        if (answered.IsCompleted) return;

        var clock = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        _ = Task.WhenAny(answered, Task.Delay(TimeSpan.FromSeconds(2)))
            .ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        _mcpAnswering = true;
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            _mcpAnswering = false;
        }
        Trace(answered.IsCompleted
            ? $"mcp clients answered in {clock.ElapsedMilliseconds} ms"
            : "mcp clients cut after 2 s");
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _stats.Write($"closed: {_stats.Summary()}");
        foreach (var (controller, handler, _, _) in _watched.Values) controller.Changed -= handler;
        _watched.Clear();
        _sessions.SessionsChanged -= WatchSessions;
        _coordinator.Store.Changed -= OnStoreChanged;
        _sidebar.Stop();
        // Done in OnClosing already, unless the window closed without it.
        CloseMCP();
        _coordinator.Dispose();
        foreach (var pane in _panes.Values) pane.Dispose();
        foreach (var view in _views.Values) view.Dispose();
        _sessions.Dispose();
    }

    /// <summary>
    /// No tab in the shown group (macOS <c>emptyWorkspaceView</c>): open the group's terminals, a new terminal, and
    /// Windows' new local tab. The SSH and inventory imports come with slice 6f.
    /// </summary>
    private UIElement EmptyView()
    {
        Button Action(string text, string automationId, Action click)
        {
            var button = new Button { Content = text, Focusable = false, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(5, 0, 5, 0) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, automationId);
            button.Click += (_, _) => click();
            return button;
        }
        var openAll = Action("", "empty-open-all", () =>
        {
            if (_coordinator.ActiveGroup is { } group) _coordinator.OpenAllInGroup(group);
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        buttons.Children.Add(openAll);
        buttons.Children.Add(Action(Shortcuts.ForWindows(L10n.Tr("main.empty.new_terminal")), "empty-new-terminal", () => _editors.NewTerminal(null)));
        buttons.Children.Add(Action($"{L10n.Tr("menu.new_local_tab")} (Ctrl+Shift+T)", "empty-new-local-tab", _coordinator.QuickNewLocalTerminal));
        var icon = new TextBlock { FontFamily = McpLook.Icons, FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 12) };
        var title = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Palette.Primary, HorizontalAlignment = HorizontalAlignment.Center };
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(icon);
        panel.Children.Add(title);
        panel.Children.Add(new TextBlock { Text = L10n.Tr("main.empty.subtitle"), Foreground = Palette.Secondary, Margin = new Thickness(0, 6, 0, 14), HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(buttons);
        var view = new Border { Background = Palette.Window, Child = panel };
        // The shown group and its terminals change while the view is up.
        _refreshEmptyView = () =>
        {
            if (!view.IsVisible) return;
            var group = _coordinator.ActiveGroup;
            var count = group is null ? 0 : _coordinator.Store.ProfilesIn(group.Id).Count;
            icon.Text = group is null ? GroupIcons.Glyph("terminal.fill") : GroupIcons.Glyph(group.IconName);
            icon.Foreground = group is null ? Palette.Secondary : Palette.FromHex(group.AccentColor);
            title.Text = group is null ? L10n.Tr("main.empty.title") : L10n.Tr("main.empty.group_title", group.Name);
            openAll.Content = group is null ? "" : L10n.Tr("main.empty.open_all", group.Name, count);
            openAll.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        view.IsVisibleChanged += (_, _) => _refreshEmptyView();
        return view;
    }

    // ---- Trace ----

    private void Trace(string line)
    {
        if (_options.TraceUI) _stats.Write($"[ui] {line}");
    }

    /// <summary>
    /// The shown tree in one line, when it changed: <c>group=Local tabs=[1*(ab12) 2(h cd34|ef56*)] focus=ef56
    /// grids=ab12:120x30,…</c>; <c>*</c> marks the selected tab and the focused pane, <c>h</c>/<c>v</c> a
    /// side-by-side/stacked split.
    /// </summary>
    private void TraceTree()
    {
        if (!_options.TraceUI) return;
        string Short(Guid sessionId) => _sessions.Controller(sessionId)?.ShortSessionId ?? "gone";
        string Node(SplitNode node, Guid focusedPane) => node switch
        {
            SplitNode.Leaf leaf => Short(leaf.SessionId) + (leaf.PaneId == focusedPane ? "*" : ""),
            SplitNode.Split split => $"({(split.Axis == SplitAxis.Horizontal ? "h" : "v")} {Node(split.First, focusedPane)}{(split.Axis == SplitAxis.Horizontal ? "|" : "/")}{Node(split.Second, focusedPane)})",
            _ => "?",
        };
        var line = new StringBuilder($"group={_coordinator.ActiveGroup?.Name ?? "none"} tabs=[");
        var selected = _coordinator.SelectedTab?.Id;
        var index = 0;
        foreach (var tab in _coordinator.ActiveGroupTabs)
        {
            if (index++ > 0) line.Append(' ');
            line.Append(index).Append(tab.Id == selected ? "*" : "").Append('(').Append(Node(tab.RootNode, tab.FocusedPaneId)).Append(')');
        }
        line.Append("] focus=").Append(_coordinator.FocusedSessionId is { } focused ? Short(focused) : "none");
        line.Append(" grids=").AppendJoin(',', _sessions.AllControllers().OrderBy(c => c.ShortSessionId, StringComparer.Ordinal)
            .Select(controller => $"{controller.ShortSessionId}:{controller.Cols}x{controller.Rows}"));
        var text = line.ToString();
        if (text == _lastTrace) return;
        _lastTrace = text;
        Trace(text);
    }
}
