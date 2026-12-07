using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ZDMCPTerm.App.Workspace;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// What the MCP parts of the window share: colors, the card buttons and badges, the icon font and the approval
/// durations (macOS <c>ApprovalCardComponents</c>). None of the buttons takes keyboard focus, so a card never takes
/// the keys from the terminal: they are pressed with the mouse, or by UI Automation in the VM check.
/// </summary>
internal static class McpLook
{
    public static readonly Brush Orange = Frozen("#F59E0B");
    public static readonly Brush Indigo = Frozen("#7C7BF2");
    public static readonly Brush Green = Palette.Running;
    public static readonly Brush Red = Palette.Danger;
    public static readonly Brush Card = Frozen("#F22B2B2F");
    public static readonly Brush Field = Frozen("#FF171717");
    public static readonly Brush Plain = Frozen("#26FFFFFF");
    public static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public static readonly FontFamily Mono = new("Consolas");

    /// <summary>Segoe MDL2 Assets / Fluent Icons glyphs.</summary>
    public const string ShieldGlyph = "";
    public const string KeyGlyph = "";
    public const string ActivityGlyph = "";
    public const string InfoGlyph = "";
    public const string LockGlyph = "";
    public const string TrayGlyph = "";

    private static readonly Style ButtonStyle = MakeButtonStyle();
    private static readonly int[] StandardPresets = [10, 30, 60, 120, 240, 480];

    /// <summary>The choices of a duration selector: the usual ones, the requested and the default (macOS
    /// <c>buildPresets</c>).</summary>
    public static IReadOnlyList<int> Presets(int? requestedMinutes, int defaultMinutes)
    {
        var set = new SortedSet<int>(StandardPresets) { Math.Max(1, defaultMinutes) };
        if (requestedMinutes is { } requested) set.Add(Math.Max(1, requested));
        return [.. set];
    }

    /// <summary>"2h" for whole hours, else "45m" (macOS <c>shortLabel</c>).</summary>
    public static string ShortLabel(int minutes) => minutes >= 60 && minutes % 60 == 0
        ? L10n.Tr("common.hours_short", minutes / 60)
        : L10n.Tr("common.minutes_short", minutes);

    public static string StateText(MCPHTTPServerState state) => state switch
    {
        MCPHTTPServerState.Running running => L10n.Tr("toolbar.mcp_running", (int)running.Port),
        MCPHTTPServerState.Failed => L10n.Tr("toolbar.mcp_failed"),
        _ => L10n.Tr("toolbar.mcp_stopped"),
    };

    public static Brush StateBrush(MCPHTTPServerState state) => state switch
    {
        MCPHTTPServerState.Running => Green,
        MCPHTTPServerState.Failed => Red,
        _ => Palette.Secondary,
    };

    /// <summary>The trace's name of a request: its id's first eight hex digits, also in its buttons' automation ids.</summary>
    public static string ShortId(Guid id) => id.ToString("N")[..8];

    /// <summary>
    /// A card button: <paramref name="tint"/> fills it when <paramref name="prominent"/>, else colors its text;
    /// with neither it is a plain button.
    /// </summary>
    public static Button Button(string text, string automationId, Action click, Brush? tint = null, bool prominent = false, string? help = null)
    {
        var button = new Button
        {
            Content = text,
            Style = ButtonStyle,
            ToolTip = help,
            Background = prominent ? tint ?? Palette.Accent : Plain,
            Foreground = prominent ? Brushes.White : tint ?? Palette.Primary,
            FontWeight = prominent ? FontWeights.SemiBold : FontWeights.Normal,
        };
        AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>A small rounded label in <paramref name="color"/> on a faint fill of it.</summary>
    public static Border Capsule(string text, Brush color, bool bold = true) => new()
    {
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(6, 1, 6, 1),
        Margin = new Thickness(6, 0, 0, 0),
        Background = Faint(color),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, Foreground = color, FontSize = 10.5, FontWeight = bold ? FontWeights.Bold : FontWeights.Medium },
    };

    public static TextBlock Icon(string glyph, Brush color, double size) => new()
    {
        Text = glyph,
        FontFamily = Icons,
        FontSize = size,
        Foreground = color,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Text that can be selected and copied, but is never reached with Tab.</summary>
    public static TextBox ReadOnlyText(string text, double fontSize, double maxHeight = double.PositiveInfinity) => new()
    {
        Text = text,
        IsReadOnly = true,
        IsTabStop = false,
        TextWrapping = TextWrapping.Wrap,
        FontFamily = Mono,
        FontSize = fontSize,
        Foreground = Palette.Primary,
        Background = Field,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(6),
        MaxHeight = maxHeight,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    public static Brush Faint(Brush color)
    {
        var faint = color.Clone();
        faint.Opacity = 0.18;
        faint.Freeze();
        return faint;
    }

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static Style MakeButtonStyle()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        template.VisualTree = border;

        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 3, 9, 3)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(6, 0, 0, 0)));
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85));
        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.7));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.4));
        style.Triggers.Add(hover);
        style.Triggers.Add(pressed);
        style.Triggers.Add(disabled);
        style.Seal();
        return style;
    }
}
