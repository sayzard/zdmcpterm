using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The special keys in the toolbar row (macOS <c>specialKeysToolbarGroup</c>): a button per slot that types its key into
/// the focused terminal, with a menu to send, edit, revoke its MCP grant or clear it, and a button for the special keys
/// window with the number of MCP key requests waiting. Automation ids: <c>special-key-&lt;n&gt;</c>, the menu's
/// <c>special-key-menu-send</c>, <c>-edit</c>, <c>-revoke</c> and <c>-clear</c>, <c>special-keys-settings</c> and
/// <c>special-keys-waiting</c>.
/// </summary>
/// <remarks>
/// The buttons take no focus: the terminal keeps the keys. A slot's button shows its alias (8 characters at most),
/// a check for a moment after it typed, and a green mark while MCP may type it; the mark of a grant that runs out
/// is looked at again every 10 seconds. Where the toolbar row has no room for the aliases, the buttons show only
/// <c>K1</c>…<c>K3</c> (the alias stays in the tooltip), so every button can still be pressed
/// (docs/WINDOWS_PORT.ko.md, 51). The trace names each slot's state and alias, never its value or length.
/// </remarks>
internal sealed class SpecialKeysBar : Border
{
    private static readonly Brush Flash = Faint(Palette.Running, 0.2);
    private static readonly Brush Configured = Faint(Palette.Accent, 0.13);
    /// <summary>The room, in DIPs, beyond the aliases' width that brings them back.</summary>
    private const double CompactSlack = 4;

    private readonly AppCoordinator _coordinator;
    private readonly MCPCoordinator _mcp;
    private readonly Action<string> _trace;
    private readonly Dictionary<int, SlotButton> _slots = [];
    private readonly TextBlock _settingsGlyph = McpLook.Icon(McpLook.KeyGlyph, Palette.Secondary, 12);
    private readonly Border _waiting;
    private readonly TextBlock _waitingCount = new() { FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
    private readonly DispatcherTimer _flashTimer = new() { Interval = TimeSpan.FromMilliseconds(850) };
    private readonly DispatcherTimer _grantTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private int? _flashing;
    private string? _lastTrace;
    private bool _compact;

    public SpecialKeysBar(AppCoordinator coordinator, MCPCoordinator mcp, Action<string> trace)
    {
        _coordinator = coordinator;
        _mcp = mcp;
        _trace = trace;
        CornerRadius = new CornerRadius(7);
        Background = Palette.Header;
        BorderBrush = Palette.Separator;
        BorderThickness = new Thickness(1);
        Padding = new Thickness(4, 1, 4, 1);
        Margin = new Thickness(6, 3, 6, 3);
        VerticalAlignment = VerticalAlignment.Center;

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var slot in SpecialKeyStore.ValidSlots)
        {
            var button = new SlotButton(slot);
            button.Button.Click += (_, _) => _coordinator.TriggerSpecialKey(slot);
            // A menu that is there before it opens, filled as the slot is then (as the sidebar's).
            var menu = new ContextMenu();
            button.Button.ContextMenu = menu;
            button.Button.ContextMenuOpening += (_, _) => Fill(menu.Items, slot);
            _slots[slot] = button;
            row.Children.Add(button.Button);
        }
        row.Children.Add(new Border { Width = 1, Height = 14, Background = Palette.Separator, Margin = new Thickness(4, 0, 4, 0) });

        _waiting = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(3, 0, 0, 0),
            Background = McpLook.Indigo,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _waitingCount,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(_waiting, "special-keys-waiting");
        var settingsContent = new StackPanel { Orientation = Orientation.Horizontal };
        settingsContent.Children.Add(_settingsGlyph);
        settingsContent.Children.Add(_waiting);
        var settings = new Button
        {
            Content = settingsContent,
            Style = Palette.FlatButton,
            Focusable = false,
            MinWidth = 24,
            Height = 22,
            ToolTip = Shortcuts.ForWindows(L10n.Tr("toolbar.special_keys.help")),
        };
        AutomationProperties.SetAutomationId(settings, "special-keys-settings");
        AutomationProperties.SetName(settings, L10n.Tr("menu.special_keys_settings"));
        settings.Click += (_, _) => _coordinator.PresentSpecialKeys();
        row.Children.Add(settings);
        Child = row;

        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            _flashing = null;
            Refresh();
        };
        _grantTimer.Tick += (_, _) => Refresh();
        coordinator.SpecialKeySent += OnSent;
    }

    /// <summary>Brings the buttons to the store and the waiting MCP key requests.</summary>
    public void Refresh()
    {
        var now = DateTimeOffset.UtcNow;
        var trace = new StringBuilder("special keys");
        var timed = false;
        foreach (var key in _coordinator.SpecialKeys.Slots)
        {
            if (!_slots.TryGetValue(key.Slot, out var button)) continue;
            var grant = _coordinator.SpecialKeys.ActiveGrant(key.Slot, now);
            timed |= grant?.ExpiresAt is not null;
            button.Show(key, grant, _flashing == key.Slot, now);
            trace.Append(" [").Append(key.Slot);
            if (key.TrimmedLabel.Length > 0) trace.Append(" \"").Append(key.TrimmedLabel).Append('"');
            trace.Append(key.IsConfigured ? " set" : " empty");
            if (key.AppendEnter) trace.Append(" enter");
            if (grant is not null) trace.Append(" granted");
            trace.Append(']');
        }
        var waiting = _mcp.SpecialKeyApprovals.PendingRequests.Count;
        _waitingCount.Text = waiting.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _waiting.Visibility = waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
        _settingsGlyph.Foreground = waiting > 0 ? McpLook.Indigo : Palette.Secondary;
        trace.Append(" waiting ").Append(waiting);
        if (timed) _grantTimer.Start();
        else _grantTimer.Stop();
        var line = trace.ToString();
        if (line != _lastTrace)
        {
            _lastTrace = line;
            _trace(line);
        }
    }

    /// <summary>
    /// The aliases when they fit in the room the toolbar row leaves, <c>K1</c>… when they do not. The width with the
    /// aliases is worked out without changing the buttons (measured while they show the aliases, from the aliases'
    /// text while they do not), and the buttons change only when the answer does: a label changed on every measure
    /// would make its button ask for a new one, without end. The aliases come back only with
    /// <see cref="CompactSlack"/> to spare, so an estimate a little off cannot switch to and fro.
    /// </summary>
    protected override Size MeasureOverride(Size constraint)
    {
        var natural = base.MeasureOverride(new Size(double.PositiveInfinity, constraint.Height)).Width;
        var withAliases = _compact ? natural + _slots.Values.Sum(button => button.AliasExtraWidth()) : natural;
        var compact = _compact ? withAliases > constraint.Width - CompactSlack : withAliases > constraint.Width;
        if (compact != _compact)
        {
            _compact = compact;
            foreach (var button in _slots.Values) button.Compact = compact;
            _trace($"special keys compact {(compact ? "on" : "off")}");
        }
        return base.MeasureOverride(constraint);
    }

    private void OnSent(int slot)
    {
        _trace($"special key {slot} sent");
        _flashing = slot;
        _flashTimer.Stop();
        _flashTimer.Start();
        Refresh();
    }

    /// <summary>The slot's menu as it is now (macOS <c>contextMenu</c>).</summary>
    private void Fill(ItemCollection items, int slot)
    {
        items.Clear();
        var configured = _coordinator.SpecialKeys.Slot(slot) is { IsConfigured: true };
        if (configured) items.Add(Item("ctx.send_to_terminal", "send", () => _coordinator.TriggerSpecialKey(slot)));
        items.Add(Item("common.edit_ellipsis", "edit", () => _coordinator.PresentSpecialKeys(slot)));
        if (_coordinator.SpecialKeys.HasActiveMCPGrant(slot))
        {
            items.Add(Item("ctx.revoke_mcp_grant", "revoke", () => _coordinator.SpecialKeys.RevokeMCPGrant(slot)));
        }
        if (configured)
        {
            items.Add(new Separator());
            var clear = Item("common.clear", "clear", () => _coordinator.SpecialKeys.Clear(slot));
            clear.Foreground = Palette.Danger;
            items.Add(clear);
        }
    }

    private static MenuItem Item(string key, string name, Action click)
    {
        var item = new MenuItem { Header = L10n.Tr(key) };
        AutomationProperties.SetAutomationId(item, $"special-key-menu-{name}");
        item.Click += (_, _) => click();
        return item;
    }

    private static Brush Faint(Brush color, double opacity)
    {
        var faint = color.Clone();
        faint.Opacity = opacity;
        faint.Freeze();
        return faint;
    }

    /// <summary>A slot's button (macOS <c>specialKeyToolbarButton</c>).</summary>
    private sealed class SlotButton
    {
        private readonly int _slot;
        private readonly TextBlock _glyph = McpLook.Icon(McpLook.KeyGlyph, Palette.Secondary, 9);
        private readonly TextBlock _label = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        private readonly Border _granted = new()
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(1.5),
            Background = Palette.Running,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly Border _face = new() { CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2, 7, 2) };
        private string _alias = "";
        private bool _compact;

        public SlotButton(int slot)
        {
            _slot = slot;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(_glyph);
            content.Children.Add(_label);
            content.Children.Add(_granted);
            _face.Child = content;
            Button = new Button { Content = _face, Style = Palette.FlatButton, Focusable = false, Height = 22, Margin = new Thickness(1, 0, 1, 0) };
            AutomationProperties.SetAutomationId(Button, $"special-key-{slot}");
        }

        public Button Button { get; }

        /// <summary><c>K1</c> in place of the alias, while the toolbar row is short of room.</summary>
        public bool Compact
        {
            set
            {
                if (_compact == value) return;
                _compact = value;
                ShowLabel();
            }
        }

        public void Show(SpecialKeySlot key, SpecialKeyGrant? grant, bool flashing, DateTimeOffset now)
        {
            _alias = key.TrimmedLabel;
            ShowLabel();
            _label.FontWeight = key.IsConfigured ? FontWeights.SemiBold : FontWeights.Normal;
            _label.Foreground = key.IsConfigured ? Palette.Primary : Palette.Secondary;
            _glyph.Text = flashing ? SidebarGlyphs.Check : McpLook.KeyGlyph;
            _glyph.Foreground = flashing ? Palette.Running : key.IsConfigured ? Palette.Accent : Palette.Secondary;
            _face.Background = flashing ? Flash : key.IsConfigured ? Configured : Brushes.Transparent;
            _granted.Visibility = grant is not null ? Visibility.Visible : Visibility.Collapsed;
            _granted.ToolTip = grant is not null ? L10n.Tr("badge.special_key.granted", _slot, grant.StatusDescription(now)) : null;
            Button.ToolTip = Help(key, grant, now);
            AutomationProperties.SetName(Button, key.IsConfigured ? L10n.Tr("menu.send_special_key", _slot) : L10n.Tr("special_keys.default_name", _slot));
        }

        /// <summary>How much wider the label is with the alias than with <c>K1</c>, in the label's font.</summary>
        public double AliasExtraWidth() => _alias.Length == 0 ? 0 : TextWidth(AliasLabel) - TextWidth(CompactLabel);

        private string CompactLabel => $"K{_slot}";

        private string AliasLabel => $"{_slot}·{SwiftText.Prefix(_alias, 8)}";

        private void ShowLabel() => _label.Text = _alias.Length == 0 || _compact ? CompactLabel : AliasLabel;

        private double TextWidth(string text) => new FormattedText(
            text,
            System.Globalization.CultureInfo.CurrentUICulture,
            _label.FlowDirection,
            new Typeface(_label.FontFamily, _label.FontStyle, _label.FontWeight, _label.FontStretch),
            _label.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(_label).PixelsPerDip).WidthIncludingTrailingWhitespace;

        private string Help(SpecialKeySlot key, SpecialKeyGrant? grant, DateTimeOffset now)
        {
            if (!key.IsConfigured) return L10n.Tr("toolbar.special_key.unconfigured.help", _slot);
            var parts = new List<string> { Shortcuts.ForWindows(L10n.Tr("toolbar.special_key.configured.help", _slot, key.DisplayName, _slot)) };
            if (key.AppendEnter) parts.Add(L10n.Tr("toolbar.special_key.enter_tag"));
            if (grant is not null) parts.Add($"MCP {grant.StatusDescription(now)}");
            return string.Join(" · ", parts);
        }
    }
}
