using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The parts the terminal and group editors share (macOS <c>FormCardSection</c>, <c>LabeledTextBox</c>): sections,
/// labelled fields with a placeholder, the MCP access picker and the buttons. Each control has an automation id for
/// the window check.
/// </summary>
internal static partial class EditorForm
{
    private const int GwlStyle = -16;
    private const nint WsMaximizeBox = 0x00010000;
    private const nint WsMinimizeBox = 0x00020000;

    /// <summary>
    /// Takes the minimize and maximize buttons off an editor, as a macOS sheet has none: the editor is modal and not
    /// on the taskbar, so minimized it would leave the window disabled with nothing to bring back. It can still be
    /// resized, for a screen smaller than it.
    /// </summary>
    public static void WithoutMinimize(Window window) => window.SourceInitialized += (_, _) =>
    {
        var handle = new WindowInteropHelper(window).Handle;
        SetWindowLongPtr(handle, GwlStyle, GetWindowLongPtr(handle, GwlStyle) & ~(WsMinimizeBox | WsMaximizeBox));
    };

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint window, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint window, int index, nint value);

    public static GroupBox Section(string title, UIElement content) => new()
    {
        Header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold },
        Content = content,
        Padding = new Thickness(10),
        Margin = new Thickness(0, 0, 0, 14),
    };

    /// <summary>A text box under its label, with <paramref name="placeholder"/> shown while it is empty.</summary>
    public static TextBox Field(Panel into, string label, string placeholder, string automationId, bool optional = false) =>
        Field(into, label, placeholder, automationId, optional, out _);

    /// <param name="hint">The placeholder, for an editor that changes it.</param>
    public static TextBox Field(Panel into, string label, string placeholder, string automationId, bool optional, out TextBlock hint)
    {
        var box = new TextBox { Padding = new Thickness(3, 2, 3, 2), FontFamily = McpLook.Mono };
        AutomationProperties.SetAutomationId(box, automationId);
        AutomationProperties.SetName(box, label);
        var shown = new TextBlock
        {
            Text = placeholder,
            Foreground = Brushes.Gray,
            FontFamily = box.FontFamily,
            Margin = new Thickness(6, 3, 6, 3),
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        box.TextChanged += (_, _) => shown.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var field = new Grid();
        field.Children.Add(box);
        field.Children.Add(shown);
        hint = shown;
        into.Children.Add(Label(label, optional));
        field.Margin = new Thickness(0, 0, 0, 10);
        into.Children.Add(field);
        return box;
    }

    public static UIElement Label(string text, bool optional = false)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        label.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 11 });
        if (optional) label.Children.Add(new TextBlock { Text = L10n.Tr("common.optional"), Foreground = Brushes.Gray, FontSize = 10.5, Margin = new Thickness(6, 0, 0, 0) });
        return label;
    }

    /// <summary>A picker of the four access levels; its items are <c>&lt;id&gt;-&lt;level&gt;</c>.</summary>
    public static ComboBox AccessPicker(string automationId, MCPAccessLevel selected, Action<MCPAccessLevel> changed)
    {
        var picker = new ComboBox { MinWidth = 200 };
        AutomationProperties.SetAutomationId(picker, automationId);
        foreach (var level in Enum.GetValues<MCPAccessLevel>())
        {
            var item = new ComboBoxItem { Content = level.DisplayName, Tag = level };
            AutomationProperties.SetAutomationId(item, $"{automationId}-{LevelKey(level)}");
            picker.Items.Add(item);
            if (level == selected) picker.SelectedItem = item;
        }
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is ComboBoxItem { Tag: MCPAccessLevel level }) changed(level);
        };
        return picker;
    }

    /// <summary>The automation id part of an access level, as the sidebar's menus use it.</summary>
    public static string LevelKey(MCPAccessLevel level) => level switch
    {
        MCPAccessLevel.AutoApprove => "auto",
        MCPAccessLevel.AlwaysAsk => "ask",
        MCPAccessLevel.ReadOnly => "readonly",
        _ => "inherit",
    };

    /// <summary>A row with <paramref name="label"/> at the left and <paramref name="control"/> at the right.</summary>
    public static DockPanel Row(string label, FrameworkElement control)
    {
        var row = new DockPanel();
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(control);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    public static Button Button(string text, string automationId, bool isDefault = false, bool isCancel = false)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 80,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = isDefault,
            IsCancel = isCancel,
        };
        AutomationProperties.SetAutomationId(button, automationId);
        return button;
    }

    /// <summary>A dialog's frame: the title over the scrolled form, the error and the buttons below it.</summary>
    public static DockPanel Layout(string title, UIElement form, TextBlock error, params Button[] buttons)
    {
        var header = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 14, 16, 10) };
        var footer = new DockPanel { Margin = new Thickness(14, 10, 14, 14), LastChildFill = false };
        foreach (var button in buttons.Reverse())
        {
            DockPanel.SetDock(button, Dock.Right);
            footer.Children.Add(button);
        }
        error.Foreground = Brushes.Firebrick;
        error.TextWrapping = TextWrapping.Wrap;
        error.Margin = new Thickness(16, 0, 16, 0);
        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        DockPanel.SetDock(error, Dock.Bottom);
        layout.Children.Add(error);
        layout.Children.Add(new ScrollViewer
        {
            Content = form,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(16, 0, 16, 0),
            Focusable = false,
        });
        return layout;
    }
}
