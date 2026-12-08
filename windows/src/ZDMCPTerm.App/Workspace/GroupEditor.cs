using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// A new group or one being edited (macOS <c>GroupEditorSheet</c>, 440×470; 530 high here): its name, one of the preset icons and
/// colors, and the default MCP access of its terminals. A refusal (a name in use, the group gone) is shown above the
/// buttons and the editor stays open. Automation ids are <c>group-&lt;field&gt;</c>; the icons are
/// <c>group-icon-&lt;n&gt;</c> and the colors <c>group-color-&lt;n&gt;</c>, numbered from 1.
/// </summary>
internal sealed class GroupEditor : Window
{
    private readonly WorkspaceStore _store;
    private readonly GroupDraft _draft;
    private readonly List<(ToggleButton Button, string Icon)> _icons = [];
    private readonly List<(ToggleButton Button, string Color)> _colors = [];
    private readonly TextBlock _error = new();
    private readonly Button _save;
    private bool _painting;

    public GroupEditor(WorkspaceStore store, GroupDraft draft)
    {
        _store = store;
        _draft = draft;
        var title = L10n.Tr(draft.IsNew ? "group.new_title" : "group.edit_title");
        Title = title;
        Width = 440;
        Height = 530;
        MinWidth = 400;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        EditorForm.WithoutMinimize(this);
        AutomationProperties.SetAutomationId(this, "group-editor");

        var general = new StackPanel();
        var name = EditorForm.Field(general, L10n.Tr("group.name"), L10n.Tr("group.name.placeholder"), "group-name");
        name.ClearValue(FontFamilyProperty);
        name.Text = draft.Name;
        name.TextChanged += (_, _) =>
        {
            draft.Name = name.Text;
            Validate();
        };

        general.Children.Add(EditorForm.Label(L10n.Tr("group.icon")));
        var icons = new UniformGrid { Columns = 5, Margin = new Thickness(0, 0, 0, 10) };
        for (var i = 0; i < TerminalGroup.PresetIcons.Count; i++)
        {
            var icon = TerminalGroup.PresetIcons[i];
            var button = Choice(new TextBlock { Text = GroupIcons.Glyph(icon), FontFamily = McpLook.Icons, FontSize = 16 }, $"group-icon-{i + 1}", icon);
            button.Width = 38;
            button.Height = 34;
            button.Margin = new Thickness(0, 0, 6, 6);
            Picks(button, () => draft.IconName == icon, () => draft.IconName = icon);
            _icons.Add((button, icon));
            icons.Children.Add(button);
        }
        general.Children.Add(icons);

        general.Children.Add(EditorForm.Label(L10n.Tr("group.accent_color")));
        var colors = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        for (var i = 0; i < TerminalGroup.PresetColors.Count; i++)
        {
            var color = TerminalGroup.PresetColors[i];
            var button = Choice(new Ellipse { Width = 20, Height = 20, Fill = Palette.FromHex(color) }, $"group-color-{i + 1}", color);
            button.Width = 28;
            button.Height = 28;
            button.Margin = new Thickness(0, 0, 8, 0);
            Picks(button, () => draft.AccentColor == color, () => draft.AccentColor = color);
            _colors.Add((button, color));
            colors.Children.Add(button);
        }
        general.Children.Add(colors);

        var mcp = EditorForm.Row(L10n.Tr("group.default_mcp_access"),
            EditorForm.AccessPicker("group-mcp-access", draft.DefaultMCPAccess, level => draft.DefaultMCPAccess = level));

        var form = new StackPanel();
        form.Children.Add(EditorForm.Section(L10n.Tr("group.section.general"), general));
        form.Children.Add(EditorForm.Section(L10n.Tr("group.section.mcp"), mcp));

        var cancel = EditorForm.Button(L10n.Tr("common.cancel"), "group-cancel", isCancel: true);
        _save = EditorForm.Button(L10n.Tr(draft.IsNew ? "common.create" : "common.save"), "group-save", isDefault: true);
        _save.Click += (_, _) => Save();
        AutomationProperties.SetAutomationId(_error, "group-error");
        Content = EditorForm.Layout(title, form, _error, cancel, _save);

        Paint();
        Validate();
        Loaded += (_, _) =>
        {
            name.Focus();
            name.SelectAll();
        };
    }

    /// <summary>A preset to pick; <paramref name="name"/> names it to screen readers.</summary>
    private static ToggleButton Choice(UIElement content, string automationId, string name)
    {
        var button = new ToggleButton { Content = content, Padding = new Thickness(0), Focusable = true };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>
    /// Checking a preset picks it (with the mouse, the keyboard or UI Automation's toggle, which raises no click);
    /// the picked one cannot be unchecked.
    /// </summary>
    private void Picks(ToggleButton button, Func<bool> isPicked, Action pick)
    {
        button.Checked += (_, _) =>
        {
            if (_painting || isPicked()) return;
            pick();
            Paint();
        };
        button.Unchecked += (_, _) =>
        {
            if (!_painting && isPicked()) button.IsChecked = true;
        };
    }

    /// <summary>The picked icon and color look pressed; an icon from elsewhere (not a preset) leaves none pressed
    /// and stays as it is.</summary>
    private void Paint()
    {
        _painting = true;
        try
        {
            var accent = Palette.FromHex(_draft.AccentColor);
            foreach (var (button, icon) in _icons)
            {
                var picked = icon == _draft.IconName;
                button.IsChecked = picked;
                ((TextBlock)button.Content).Foreground = picked ? accent : Brushes.Gray;
            }
            foreach (var (button, color) in _colors) button.IsChecked = color == _draft.AccentColor;
        }
        finally
        {
            _painting = false;
        }
    }

    private void Validate() => _save.IsEnabled = _draft.CanSubmit;

    private void Save()
    {
        if (!_draft.CanSubmit) return;
        if (_draft.Save(_store) is { } failure)
        {
            _error.Text = failure;
            return;
        }
        DialogResult = true;
    }
}
