using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using ZDMCPTerm.App.Workspace;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// A waiting request's card (macOS <c>MCPApprovalCardView</c> and <c>SpecialKeyApprovalCardView</c>): what asks,
/// for which terminal, the command or the masked key, why, the seconds left, and the answers. A card is made once
/// per request, so the duration picked on it stays while other cards come and go.
/// </summary>
/// <remarks>Every button has the automation id <c>approval-&lt;id8&gt;-&lt;answer&gt;</c> (<c>reject</c>,
/// <c>always</c>, <c>once</c>, <c>duration</c>, <c>until-quit</c>, and <c>minutes-&lt;n&gt;</c> for the duration
/// choices), with the request's id as the <c>--trace-ui</c> log names it.</remarks>
internal abstract class ApprovalCard : Border
{
    private readonly DateTimeOffset _createdAt;
    private readonly int _timeoutSeconds;
    private readonly TextBlock _countdown = new() { FontSize = 10.5, FontWeight = FontWeights.Medium, FontFamily = McpLook.Mono };
    private readonly List<(int Minutes, Button Button)> _choices = [];
    private Button? _durationButton;

    protected ApprovalCard(Guid id, DateTimeOffset createdAt, int timeoutSeconds, Brush tint)
    {
        Id = id;
        _createdAt = createdAt;
        _timeoutSeconds = timeoutSeconds;
        Tint = tint;
        CornerRadius = new CornerRadius(12);
        Background = McpLook.Card;
        BorderBrush = tint;
        BorderThickness = new Thickness(1.5);
        Padding = new Thickness(14);
        Margin = new Thickness(0, 0, 0, 10);
        Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 6, Direction = 270, Opacity = 0.28 };
        _countdown.Foreground = tint;
    }

    public Guid Id { get; }

    protected string AutomationPrefix => $"approval-{McpLook.ShortId(Id)}";

    protected Brush Tint { get; }

    protected int SelectedMinutes { get; private set; }

    /// <summary>Shows the seconds left (macOS counts them down once a second).</summary>
    public void Tick(DateTimeOffset now)
    {
        var remaining = Math.Max(0, _timeoutSeconds - (int)(now - _createdAt).TotalSeconds);
        _countdown.Text = L10n.Tr("common.seconds_short", remaining);
    }

    protected StackPanel Header(string glyph, string title, string subtitle, bool subtitleMono, IEnumerable<UIElement> badges)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var icon = McpLook.Icon(glyph, Tint, 20);
        icon.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, 0, 0, 0),
            Background = McpLook.Faint(Tint),
            Child = _countdown,
        });
        foreach (var badge in badges) right.Children.Add(badge);
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Palette.Primary, TextWrapping = TextWrapping.Wrap });
        titles.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 10.5,
            Foreground = Palette.Secondary,
            FontFamily = subtitleMono ? McpLook.Mono : SystemFonts.MessageFontFamily,
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titles);
        var block = new StackPanel();
        block.Children.Add(header);
        Tick(DateTimeOffset.UtcNow);
        return block;
    }

    protected static UIElement Target(string label, string name, string? group)
    {
        var line = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        line.Inlines.Add(new System.Windows.Documents.Run(label + " ") { Foreground = Palette.Secondary });
        line.Inlines.Add(new System.Windows.Documents.Run(name) { Foreground = Palette.Primary, FontWeight = FontWeights.SemiBold });
        if (group is not null) line.Inlines.Add(new System.Windows.Documents.Run($" ({group})") { Foreground = Palette.Secondary });
        return line;
    }

    protected static UIElement Preview(string text)
    {
        var box = McpLook.ReadOnlyText(text, 12.5, maxHeight: 180);
        box.Padding = new Thickness(8);
        return new Border { CornerRadius = new CornerRadius(6), Background = McpLook.Field, Margin = new Thickness(0, 0, 0, 10), Child = box };
    }

    protected UIElement Reasons(IEnumerable<string> reasons, string glyph)
    {
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var reason in reasons)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            var icon = McpLook.Icon(glyph, Tint, 11);
            icon.Margin = new Thickness(0, 1, 6, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = reason, Foreground = Tint, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            list.Children.Add(row);
        }
        return list;
    }

    /// <summary>The duration choices (macOS <c>ApprovalDurationSelector</c>, a segmented control).</summary>
    protected UIElement DurationSelector(string label, IReadOnlyList<int> presets, int initial, Action<int>? picked = null)
    {
        SelectedMinutes = Math.Max(1, initial);
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        row.Children.Add(new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Palette.Secondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        foreach (var minutes in presets)
        {
            var choice = McpLook.Button(McpLook.ShortLabel(minutes), $"{AutomationPrefix}-minutes-{minutes}", () =>
            {
                Select(minutes);
                picked?.Invoke(minutes);
            });
            choice.Margin = new Thickness(2, 2, 0, 2);
            choice.Padding = new Thickness(7, 2, 7, 2);
            choice.FontSize = 11;
            _choices.Add((minutes, choice));
            row.Children.Add(choice);
        }
        Select(SelectedMinutes);
        return row;
    }

    /// <summary>The button that grants <see cref="SelectedMinutes"/>; its label follows the choice.</summary>
    protected Button DurationButton(Action click, bool prominent, string help)
    {
        _durationButton = McpLook.Button(DurationLabel(), $"{AutomationPrefix}-duration", click, prominent ? Tint : null, prominent, help);
        return _durationButton;
    }

    private string DurationLabel() => L10n.Tr("approval.allow_for_duration", McpLook.ShortLabel(SelectedMinutes));

    private void Select(int minutes)
    {
        SelectedMinutes = minutes;
        foreach (var (choiceMinutes, button) in _choices)
        {
            var selected = choiceMinutes == minutes;
            button.Background = selected ? Tint : McpLook.Plain;
            button.Foreground = selected ? Brushes.White : Palette.Primary;
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        if (_durationButton is not null) _durationButton.Content = DurationLabel();
    }

    protected static DockPanel ButtonRow(Button reject, params Button[] answers)
    {
        var row = new DockPanel();
        reject.Margin = new Thickness(0);
        DockPanel.SetDock(reject, Dock.Left);
        row.Children.Add(reject);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var answer in answers) right.Children.Add(answer);
        row.Children.Add(right);
        return row;
    }
}

/// <summary>An MCP command or terminal pre-approval (macOS <c>MCPApprovalCardView</c>).</summary>
internal sealed class MCPApprovalCard : ApprovalCard
{
    public MCPApprovalCard(MCPCoordinator mcp, MCPApprovalRequest request, int defaultMinutes)
        : base(request.Id, request.CreatedAt, request.TimeoutSeconds, McpLook.Orange)
    {
        var badges = new List<UIElement>();
        if (request.IsPreApproval) badges.Add(McpLook.Capsule(L10n.Tr("approval.badge.pre_approval"), Palette.Accent));
        if (request.TargetKind == TerminalKind.Ssh) badges.Add(McpLook.Capsule(L10n.Tr("approval.badge.ssh"), McpLook.Red));
        var body = Header(McpLook.ShieldGlyph,
            L10n.Tr(request.IsPreApproval ? "approval.mcp.pre_title" : "approval.mcp.exec_title"),
            L10n.Tr("approval.mcp.tool_label", request.ToolName), subtitleMono: true, badges);
        body.Children.Add(Target(L10n.Tr("approval.target_label"), request.TargetName, request.TargetGroup));
        body.Children.Add(Preview(request.CommandPreview));
        body.Children.Add(Reasons(request.Reasons, McpLook.InfoGlyph));

        // A grant for a while needs a terminal to hold it.
        var timed = request.IsPreApproval || request.TargetTerminalId is not null;
        if (timed)
        {
            body.Children.Add(DurationSelector(L10n.Tr("approval.duration_label"),
                McpLook.Presets(request.RequestedDurationMinutes, defaultMinutes), request.RequestedDurationMinutes ?? defaultMinutes));
        }

        var reject = McpLook.Button(L10n.Tr("approval.reject"), $"{AutomationPrefix}-reject", () => mcp.Reject(request), McpLook.Red);
        Button Always() => McpLook.Button(L10n.Tr("approval.always_allow"), $"{AutomationPrefix}-always", () => mcp.ApproveAlways(request),
            McpLook.Green, help: L10n.Tr("approval.always_allow.help"));
        Button Once(bool prominent) => McpLook.Button(L10n.Tr("approval.allow_once"), $"{AutomationPrefix}-once", () => mcp.ApproveOnce(request),
            prominent ? McpLook.Orange : null, prominent);
        Button Duration(bool prominent) => DurationButton(() => mcp.ApproveTemporarily(request, SelectedMinutes), prominent,
            L10n.Tr("approval.allow_for_duration.help"));

        body.Children.Add(request.IsPreApproval
            ? ButtonRow(reject, Always(), Once(prominent: false), Duration(prominent: true))
            : timed
                ? ButtonRow(reject, Always(), Duration(prominent: false), Once(prominent: true))
                : ButtonRow(reject, Once(prominent: true)));
        Child = body;
    }
}

/// <summary>A special key use (macOS <c>SpecialKeyApprovalCardView</c>), apart from MCP's own approvals.</summary>
internal sealed class SpecialKeyApprovalCard : ApprovalCard
{
    private bool _picked;

    public SpecialKeyApprovalCard(MCPCoordinator mcp, SpecialKeyApprovalRequest request)
        : base(request.Id, request.CreatedAt, request.TimeoutSeconds, McpLook.Indigo)
    {
        var badges = new List<UIElement>();
        if (request.IsPreApproval) badges.Add(McpLook.Capsule(L10n.Tr("approval.badge.pre_approval"), Palette.Accent));
        badges.Add(McpLook.Capsule(L10n.Tr("approval.key.badge", request.Slot), McpLook.Indigo));
        if (request.TargetKind == TerminalKind.Ssh) badges.Add(McpLook.Capsule(L10n.Tr("approval.badge.ssh"), McpLook.Red));
        var body = Header(McpLook.KeyGlyph,
            L10n.Tr(request.IsPreApproval ? "approval.key.pre_title" : "approval.key.exec_title"),
            L10n.Tr(request.IsPreApproval ? "approval.key.pre_subtitle" : "approval.key.exec_subtitle", request.Slot, request.KeyLabel),
            subtitleMono: false, badges);
        body.Children.Add(Target(L10n.Tr("approval.key.target_label"), request.TargetName, request.TargetGroup));
        body.Children.Add(Preview(request.MaskedPreview));
        body.Children.Add(Reasons(request.Reasons, McpLook.LockGlyph));
        var defaultMinutes = mcp.SpecialKeyApprovals.DefaultGrantMinutes;
        body.Children.Add(DurationSelector(L10n.Tr("approval.key.duration_label"),
            McpLook.Presets(request.RequestedDurationMinutes, defaultMinutes), request.RequestedDurationMinutes ?? defaultMinutes,
            _ => _picked = true));

        var reject = McpLook.Button(L10n.Tr("approval.reject"), $"{AutomationPrefix}-reject", () => mcp.RejectKey(request), McpLook.Red);
        var untilQuit = McpLook.Button(L10n.Tr("approval.key.until_quit"), $"{AutomationPrefix}-until-quit", () => mcp.ApproveKeyUntilExit(request),
            McpLook.Green, help: L10n.Tr("approval.key.until_quit.help", request.Slot));
        var once = McpLook.Button(L10n.Tr("approval.key.once"), $"{AutomationPrefix}-once", () => mcp.ApproveKeyOnce(request),
            help: L10n.Tr("approval.key.once.help", request.Slot));
        // The picked duration, or the one granted when the client asked for none, becomes the next card's default.
        var duration = DurationButton(
            () => mcp.ApproveKeyForDuration(request, SelectedMinutes, rememberAsDefault: _picked || request.RequestedDurationMinutes is null),
            prominent: true, L10n.Tr("approval.key.allow_duration.help", request.Slot));
        body.Children.Add(ButtonRow(reject, untilQuit, once, duration));
        Child = body;
    }
}
