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
/// The special keys window (macOS <c>SpecialKeysSheet</c>, 650×690): for each of the three slots an alias, the secret
/// (hidden unless shown), Enter after it, the MCP grant for 10 minutes to 8 hours or until the app quits, revoking it,
/// typing it into the focused terminal now, and clearing it; below, clearing all, revoking all, Cancel and Save.
/// </summary>
/// <remarks>
/// <para>As on macOS, the fields are saved with Save, and a slot's fields also before its grant or its Send now;
/// Clear, Clear all and the revokes act on the store at once and stay after Cancel.</para>
/// <para>Automation ids, with <c>n</c> the slot: <c>special-key-n-card</c>, <c>-alias</c>, <c>-secret</c> (a
/// password box), <c>-secret-text</c> (shown), <c>-reveal</c>, <c>-enter</c>, <c>-grant-&lt;minutes&gt;</c>,
/// <c>-grant-exit</c>, <c>-revoke</c>, <c>-send</c>, <c>-clear</c>; <c>special-keys-clear-all</c>,
/// <c>special-keys-revoke-all</c>, <c>special-keys-status</c>, <c>special-keys-cancel</c> and
/// <c>special-keys-save</c>. The trace has the status line, never a value.</para>
/// </remarks>
internal sealed class SpecialKeysDialog : Window
{
    private static readonly int[] QuickGrantMinutes = [10, 30, 60, 120, 240, 480];

    private readonly AppCoordinator _coordinator;
    private readonly Action<string> _trace;
    private readonly List<SlotCard> _cards = [];
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = Palette.Running, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _revokeAll;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };

    /// <param name="focusSlot">The slot to bring forward (an empty one a button or shortcut asked for).</param>
    public SpecialKeysDialog(AppCoordinator coordinator, int? focusSlot, Action<string> trace)
    {
        _coordinator = coordinator;
        _trace = trace;
        Title = L10n.Tr("special_keys.title");
        Width = 650;
        Height = 690;
        MinWidth = 560;
        MinHeight = 420;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        EditorForm.WithoutMinimize(this);
        AutomationProperties.SetAutomationId(this, "special-keys-window");

        var header = new StackPanel { Margin = new Thickness(16, 14, 16, 12) };
        header.Children.Add(new TextBlock { Text = L10n.Tr("special_keys.title"), FontSize = 15, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = L10n.Tr("special_keys.subtitle"), FontSize = 11.5, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });

        var form = new StackPanel { Margin = new Thickness(16) };
        form.Children.Add(Notices());
        foreach (var slot in SpecialKeyStore.ValidSlots)
        {
            var card = new SlotCard(this, slot, highlighted: slot == focusSlot);
            _cards.Add(card);
            form.Children.Add(card.Root);
        }

        var clearAll = EditorForm.Button(L10n.Tr("common.clear_all"), "special-keys-clear-all");
        clearAll.Foreground = Brushes.Firebrick;
        clearAll.Margin = new Thickness(0);
        clearAll.Click += (_, _) =>
        {
            foreach (var card in _cards) card.Empty();
            _coordinator.SpecialKeys.ClearAll();
            Status(L10n.Tr("special_keys.cleared_all_banner"));
        };
        _revokeAll = EditorForm.Button(L10n.Tr("special_keys.revoke_all_grants"), "special-keys-revoke-all");
        _revokeAll.Click += (_, _) =>
        {
            _coordinator.SpecialKeys.RevokeAllMCPGrants();
            Status(L10n.Tr("special_keys.revoked_all_banner"));
        };
        AutomationProperties.SetAutomationId(_status, "special-keys-status");
        var cancel = EditorForm.Button(L10n.Tr("common.cancel"), "special-keys-cancel", isCancel: true);
        var save = EditorForm.Button(L10n.Tr("common.save"), "special-keys-save", isDefault: true);
        save.Click += (_, _) =>
        {
            foreach (var card in _cards) card.Save();
            DialogResult = true;
        };
        var footer = new DockPanel { Margin = new Thickness(14, 10, 14, 14), LastChildFill = true };
        foreach (var left in new UIElement[] { clearAll, _revokeAll })
        {
            DockPanel.SetDock(left, Dock.Left);
            footer.Children.Add(left);
        }
        DockPanel.SetDock(save, Dock.Right);
        footer.Children.Add(save);
        DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(cancel);
        footer.Children.Add(_status);

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var topLine = new Border { Height = 1, Background = Brushes.Gainsboro };
        DockPanel.SetDock(topLine, Dock.Top);
        layout.Children.Add(topLine);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var bottomLine = new Border { Height = 1, Background = Brushes.Gainsboro };
        DockPanel.SetDock(bottomLine, Dock.Bottom);
        layout.Children.Add(bottomLine);
        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        layout.Children.Add(scroll);
        Content = layout;

        Refresh();
        _coordinator.SpecialKeysChanged += Refresh;
        _coordinator.Changed += Refresh;
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Loaded += (_, _) =>
        {
            if (_cards.Find(card => card.Slot == focusSlot) is { } focused)
            {
                focused.Root.BringIntoView();
                focused.FocusSecret();
            }
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _coordinator.SpecialKeysChanged -= Refresh;
            _coordinator.Changed -= Refresh;
        };
    }

    /// <summary>The cards' grant lines and buttons, as the store and the focused session are now.</summary>
    private void Refresh()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var card in _cards) card.Refresh(now);
        _revokeAll.IsEnabled = _coordinator.SpecialKeys.McpGrants.Count > 0;
    }

    private void Status(string text)
    {
        _status.Text = text;
        _trace($"special keys window: {text}");
        Refresh();
    }

    private static Border Notices()
    {
        var notices = new StackPanel();
        notices.Children.Add(Notice(McpLook.InfoGlyph, McpLook.Orange, L10n.Tr("special_keys.notice.ephemeral"), FontWeights.Medium, Brushes.Black));
        notices.Children.Add(Notice(McpLook.ShieldGlyph, McpLook.Indigo, L10n.Tr("special_keys.notice.separated"), FontWeights.Normal, Brushes.DimGray));
        return new Border
        {
            Child = notices,
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 14),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0x7C, 0x7B, 0xF2)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x47, 0x7C, 0x7B, 0xF2)),
            BorderThickness = new Thickness(1),
        };
    }

    private static DockPanel Notice(string glyph, Brush tint, string text, FontWeight weight, Brush foreground)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var icon = McpLook.Icon(glyph, tint, 13);
        icon.Margin = new Thickness(0, 0, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = text, FontSize = 11.5, FontWeight = weight, Foreground = foreground, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    /// <summary>One slot (macOS <c>slotCard</c>).</summary>
    private sealed class SlotCard
    {
        private readonly SpecialKeysDialog _owner;
        private readonly TextBlock _title;
        private readonly TextBlock _keyGlyph = McpLook.Icon(McpLook.KeyGlyph, Brushes.Gray, 11);
        private readonly Border _configured = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _configuredText = new() { FontSize = 10.5 };
        private readonly TextBlock _grant = new() { FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _clear;
        private readonly TextBox _alias;
        private readonly PasswordBox _secret = new() { FontFamily = McpLook.Mono, Padding = new Thickness(3, 2, 3, 2), VerticalContentAlignment = VerticalAlignment.Center };
        private readonly TextBox _secretText = new() { FontFamily = McpLook.Mono, Padding = new Thickness(3, 2, 3, 2), Visibility = Visibility.Collapsed, VerticalContentAlignment = VerticalAlignment.Center };
        private readonly TextBlock _secretHint = new() { Foreground = Brushes.Gray, FontFamily = McpLook.Mono, Margin = new Thickness(6, 3, 6, 3), IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly Button _reveal;
        private readonly CheckBox _enter = new() { Content = L10n.Tr("special_keys.append_enter"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        private readonly List<Button> _grantButtons = [];
        private readonly Button _revoke;
        private readonly Button _send;
        private bool _revealed;

        public SlotCard(SpecialKeysDialog owner, int slot, bool highlighted)
        {
            _owner = owner;
            Slot = slot;
            var key = Store.Slot(slot) ?? new SpecialKeySlot(slot);
            var id = $"special-key-{slot}";

            // The head: the slot, its shortcut, whether it is set, the grant, Clear.
            _title = new TextBlock { Text = L10n.Tr("special_keys.slot_title", slot), FontWeight = FontWeights.SemiBold, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var shortcut = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x24, 0x80, 0x80, 0x80)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = $"Ctrl+Alt+Shift+{slot}", FontFamily = McpLook.Mono, FontSize = 10, Foreground = Brushes.DimGray },
            };
            _configured.Child = _configuredText;
            _clear = Link(L10n.Tr("common.clear"), $"{id}-clear", () =>
            {
                Empty();
                Store.Clear(Slot);
                _owner.Status(L10n.Tr("special_keys.cleared_slot_banner", Slot));
            });
            var head = new DockPanel { LastChildFill = false };
            foreach (var left in new UIElement[] { _keyGlyph, _title, shortcut, _configured })
            {
                DockPanel.SetDock(left, Dock.Left);
                head.Children.Add(left);
            }
            _clear.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(_clear, Dock.Right);
            head.Children.Add(_clear);
            DockPanel.SetDock(_grant, Dock.Right);
            head.Children.Add(_grant);

            // The alias and the secret.
            var aliasColumn = new StackPanel { Width = 190, Margin = new Thickness(0, 0, 10, 0) };
            _alias = EditorForm.Field(aliasColumn, L10n.Tr("special_keys.alias"), Placeholder(slot), $"{id}-alias");
            _alias.Text = key.Label;
            var secretColumn = new StackPanel();
            var secretLabel = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            _reveal = Link("", $"{id}-reveal", ToggleReveal);
            DockPanel.SetDock(_reveal, Dock.Right);
            secretLabel.Children.Add(_reveal);
            secretLabel.Children.Add(new TextBlock { Text = L10n.Tr("special_keys.secret_label"), FontWeight = FontWeights.SemiBold, FontSize = 11 });
            secretColumn.Children.Add(secretLabel);
            AutomationProperties.SetAutomationId(_secret, $"{id}-secret");
            AutomationProperties.SetName(_secret, L10n.Tr("special_keys.secret_label"));
            AutomationProperties.SetAutomationId(_secretText, $"{id}-secret-text");
            AutomationProperties.SetName(_secretText, L10n.Tr("special_keys.secret_label"));
            _secretHint.Text = L10n.Tr("special_keys.secret_placeholder");
            _secret.Password = key.Value;
            _secret.PasswordChanged += (_, _) => ValueChanged();
            _secretText.TextChanged += (_, _) => ValueChanged();
            var secretField = new Grid();
            secretField.Children.Add(_secret);
            secretField.Children.Add(_secretText);
            secretField.Children.Add(_secretHint);
            secretColumn.Children.Add(secretField);
            var fields = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(aliasColumn, Dock.Left);
            fields.Children.Add(aliasColumn);
            fields.Children.Add(secretColumn);

            // The MCP grant of this key alone.
            var grants = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            grants.Children.Add(new TextBlock { Text = L10n.Tr("special_keys.mcp_grant_bar"), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            foreach (var minutes in QuickGrantMinutes)
            {
                var label = McpLook.ShortLabel(minutes);
                var grant = Small(label, $"{id}-grant-{minutes}", () =>
                {
                    Save();
                    Store.GrantMCPAccess(Slot, minutes);
                    _owner.Status(L10n.Tr("special_keys.granted_banner", Slot, label));
                });
                _grantButtons.Add(grant);
                grants.Children.Add(grant);
            }
            var untilQuit = Small(L10n.Tr("special_keys.until_quit"), $"{id}-grant-exit", () =>
            {
                Save();
                Store.GrantMCPAccessUntilExit(Slot);
                _owner.Status(L10n.Tr("special_keys.granted_until_quit_banner", Slot));
            });
            _grantButtons.Add(untilQuit);
            grants.Children.Add(untilQuit);
            _revoke = Small(L10n.Tr("special_keys.revoke_grant"), $"{id}-revoke", () =>
            {
                Store.RevokeMCPGrant(Slot);
                _owner.Status(L10n.Tr("special_keys.revoked_slot_banner", Slot));
            });
            _revoke.Foreground = Brushes.DarkOrange;
            grants.Children.Add(_revoke);

            // Enter, and typing it now.
            AutomationProperties.SetAutomationId(_enter, $"{id}-enter");
            _enter.IsChecked = key.AppendEnter;
            _send = EditorForm.Button(L10n.Tr("special_keys.send_now"), $"{id}-send");
            _send.Click += (_, _) =>
            {
                Save();
                _owner._coordinator.TriggerSpecialKey(Slot);
            };
            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(_send, Dock.Right);
            bottom.Children.Add(_send);
            bottom.Children.Add(_enter);

            var body = new StackPanel();
            body.Children.Add(head);
            body.Children.Add(fields);
            body.Children.Add(grants);
            body.Children.Add(bottom);
            Root = new Border
            {
                Child = body,
                Padding = new Thickness(14),
                Margin = new Thickness(0, 0, 0, 14),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(0x0A, 0, 0, 0)),
                BorderBrush = highlighted ? new SolidColorBrush(Color.FromArgb(0xD9, 0x4C, 0x9A, 0xFF)) : new SolidColorBrush(Color.FromArgb(0x1A, 0, 0, 0)),
                BorderThickness = new Thickness(highlighted ? 1.5 : 1),
            };
            AutomationProperties.SetAutomationId(Root, $"{id}-card");
            ShowReveal();
            ValueChanged();
            _alias.TextChanged += (_, _) => ValueChanged();
        }

        public int Slot { get; }

        public Border Root { get; }

        private SpecialKeyStore Store => _owner._coordinator.SpecialKeys;

        private string Value => _revealed ? _secretText.Text : _secret.Password;

        public void FocusSecret()
        {
            if (_revealed) _secretText.Focus();
            else _secret.Focus();
        }

        /// <summary>Writes the card's fields to the store (macOS <c>saveSlot</c>): an unchanged value keeps the grant.</summary>
        public void Save() => Store.Update(Slot, _alias.Text, Value, _enter.IsChecked == true);

        /// <summary>The fields emptied, as Clear does to them before the store.</summary>
        public void Empty()
        {
            _alias.Text = "";
            _secret.Password = "";
            _secretText.Text = "";
            _enter.IsChecked = false;
        }

        public void Refresh(DateTimeOffset now)
        {
            var grant = Store.ActiveGrant(Slot, now);
            _grant.Text = grant is not null
                ? L10n.Tr("special_keys.grant_active", grant.StatusDescription(now))
                : L10n.Tr("special_keys.grant_ask");
            _grant.Foreground = grant is not null ? Palette.Running : Brushes.Gray;
            _revoke.Visibility = grant is not null ? Visibility.Visible : Visibility.Collapsed;
            _send.IsEnabled = Value.Length > 0 && _owner._coordinator.FocusedSessionId is not null;
        }

        private void ValueChanged()
        {
            var value = Value;
            var empty = value.Length == 0;
            _secretHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            _configuredText.Text = empty ? L10n.Tr("special_keys.unconfigured") : L10n.Tr("special_keys.configured_chars", SwiftText.Count(value));
            _configuredText.Foreground = empty ? Brushes.Gray : Palette.Running;
            _configured.Background = empty ? new SolidColorBrush(Color.FromArgb(0x1F, 0x80, 0x80, 0x80)) : new SolidColorBrush(Color.FromArgb(0x29, 0x34, 0xD3, 0x99));
            _keyGlyph.Foreground = _title.Foreground = empty ? Brushes.Gray : Palette.Accent;
            _clear.Visibility = empty && _alias.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            foreach (var button in _grantButtons) button.IsEnabled = !empty;
            Refresh(DateTimeOffset.UtcNow);
        }

        /// <summary>Shows the secret in a text box or hides it again, the value carried over.</summary>
        private void ToggleReveal()
        {
            var value = Value;
            _revealed = !_revealed;
            if (_revealed) _secretText.Text = value;
            else _secret.Password = value;
            // The other box keeps nothing of it.
            if (_revealed) _secret.Password = "";
            else _secretText.Text = "";
            ShowReveal();
            FocusSecret();
        }

        private void ShowReveal()
        {
            _secret.Visibility = _revealed ? Visibility.Collapsed : Visibility.Visible;
            _secretText.Visibility = _revealed ? Visibility.Visible : Visibility.Collapsed;
            _reveal.Content = _revealed ? L10n.Tr("special_keys.hide") : L10n.Tr("special_keys.show");
        }

        private static string Placeholder(int slot) => slot switch
        {
            1 => L10n.Tr("special_keys.alias_placeholder_1"),
            2 => L10n.Tr("special_keys.alias_placeholder_2"),
            _ => L10n.Tr("special_keys.alias_placeholder_3"),
        };

        private static Button Link(string text, string automationId, Action click)
        {
            var button = new Button
            {
                Content = text,
                FontSize = 10.5,
                Foreground = Brushes.Gray,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 0, 4, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += (_, _) => click();
            return button;
        }

        private static Button Small(string text, string automationId, Action click)
        {
            var button = new Button { Content = text, FontSize = 10.5, Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(0, 0, 4, 0) };
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += (_, _) => click();
            return button;
        }
    }
}
