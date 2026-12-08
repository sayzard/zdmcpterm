using System.Windows.Input;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Workspace;

/// <summary>What the window's shortcuts run besides the coordinator's commands.</summary>
internal sealed record WindowCommands(Action ToggleActivity, Action OpenMCPSettings, Action NewTerminal, Action NewGroup, Action ToggleSidebar, Action OpenAppearance);

/// <summary>
/// The window's shortcuts: the macOS menu's key equivalents for tabs, panes and groups (docs/WINDOWS_PORT.ko.md, UI
/// 6c, 6e and 6f).
/// ⌘ becomes Ctrl+Shift, so plain Ctrl and Alt combinations stay with the terminal. The exceptions are tab
/// switching's Windows keys, Ctrl+Tab and Ctrl+Alt+digit (Ctrl+Shift+digit can belong to the input language
/// switcher); Ctrl+PageUp/PageDown stay with programs that switch their own tabs with them.
/// Ctrl+Shift+C and Ctrl+Shift+V are kept free for copy and paste. A macOS shortcut with Shift or Option besides ⌘
/// takes Ctrl+Alt+Shift: split down, the MCP activity log (⌘⇧M), the MCP settings (⌘⌥,), a new group (⌘⇧G), moving
/// the shown group (⌘⌥↑/↓), the broadcast bar (⌘⇧B), the special keys (⌘⌥1–3) and their window (⌘⌥K), and the
/// sidebar (only a toolbar button on macOS), and the appearance window (⌘⌥T). A new terminal (⌘T, the editor) is
/// Ctrl+Shift+N, since Ctrl+Shift+T is already the new local tab (⌘⇧T). The font size (⌘+, ⌘-) is Ctrl+Shift+=
/// and Ctrl+Shift+-; its reset (⌘0) is Ctrl+Alt+Shift+0, as Ctrl+Shift+0 can belong to the input language switcher.
/// </summary>
internal static class Shortcuts
{
    /// <summary>The sidebar button's tip.</summary>
    public const string SidebarToggleKeys = "Ctrl+Alt+Shift+S";

    /// <summary>Runs the shortcut <paramref name="e"/> is, if any, also while a field of the window has the keys, as
    /// macOS menu shortcuts do.</summary>
    public static bool TryRun(KeyEventArgs e, AppCoordinator coordinator, WindowCommands window, out string? name)
    {
        // A key the IME is composing with still names a shortcut (Ctrl+Shift+D in Hangul mode).
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };
        var modifiers = Keyboard.Modifiers & ~ModifierKeys.Windows;
        const ModifierKeys CtrlShift = ModifierKeys.Control | ModifierKeys.Shift;
        const ModifierKeys CtrlAlt = ModifierKeys.Control | ModifierKeys.Alt;
        const ModifierKeys CtrlAltShift = CtrlAlt | ModifierKeys.Shift;
        (string Name, Action Run)? match = modifiers switch
        {
            CtrlShift => key switch
            {
                Key.T => ("new-local-tab", coordinator.QuickNewLocalTerminal),
                Key.N => ("new-terminal", window.NewTerminal),
                Key.W => ("close-pane", coordinator.CloseFocusedPane),
                Key.R => ("reconnect", coordinator.ReconnectFocusedSession),
                Key.D => ("split-right", () => coordinator.SplitFocusedPane(SplitAxis.Horizontal)),
                Key.K => ("clear", coordinator.ClearFocusedTerminal),
                Key.OemCloseBrackets => ("next-pane", coordinator.FocusNextPane),
                Key.OemOpenBrackets => ("previous-pane", coordinator.FocusPreviousPane),
                Key.Tab => ("previous-tab", () => coordinator.SelectAdjacentTab(-1)),
                Key.OemPlus or Key.Add => ("zoom-in", () => coordinator.AdjustFontSize(1)),
                Key.OemMinus or Key.Subtract => ("zoom-out", () => coordinator.AdjustFontSize(-1)),
                _ => null,
            },
            ModifierKeys.Control => key switch
            {
                Key.Tab => ("next-tab", () => coordinator.SelectAdjacentTab(1)),
                _ => null,
            },
            // Ctrl+Alt is AltGr to Windows: a key that types with it is typing.
            CtrlAltShift when !KeyMapper.AltGrTypes(key, shift: true) => key switch
            {
                Key.D => ("split-down", () => coordinator.SplitFocusedPane(SplitAxis.Vertical)),
                Key.M => ("activity-log", window.ToggleActivity),
                Key.OemComma => ("mcp-settings", window.OpenMCPSettings),
                Key.G => ("new-group", window.NewGroup),
                Key.Up => ("move-group-up", () => coordinator.MoveSelectedGroup(-1)),
                Key.Down => ("move-group-down", () => coordinator.MoveSelectedGroup(1)),
                Key.S => ("toggle-sidebar", window.ToggleSidebar),
                Key.B => ("broadcast-bar", () => coordinator.ToggleBroadcastBar()),
                Key.D1 or Key.D2 or Key.D3 => ($"special-key-{key - Key.D0}", () => coordinator.TriggerSpecialKey(key - Key.D0)),
                Key.K => ("special-keys", () => coordinator.PresentSpecialKeys()),
                Key.T => ("appearance", window.OpenAppearance),
                Key.D0 => ("actual-size", coordinator.ResetFontSize),
                _ => null,
            },
            CtrlAlt when key is >= Key.D1 and <= Key.D9 && !KeyMapper.AltGrTypes(key, shift: false) =>
                ($"tab-{key - Key.D0}", () => coordinator.SelectTabAt(key - Key.D1)),
            _ => null,
        };
        name = match?.Name;
        if (match is not { } shortcut) return false;
        e.Handled = true;
        shortcut.Run();
        return true;
    }

    /// <summary>The shared strings name macOS keys; these are the ones the window has on Windows.</summary>
    public static string ForWindows(string text) => text
        .Replace("⌘⇧D", "Ctrl+Alt+Shift+D", StringComparison.Ordinal)
        .Replace("⌘⇧M", "Ctrl+Alt+Shift+M", StringComparison.Ordinal)
        .Replace("⌘⇧B", "Ctrl+Alt+Shift+B", StringComparison.Ordinal)
        .Replace("⌘D", "Ctrl+Shift+D", StringComparison.Ordinal)
        .Replace("⌘W", "Ctrl+Shift+W", StringComparison.Ordinal)
        .Replace("⌘R", "Ctrl+Shift+R", StringComparison.Ordinal)
        .Replace("⌘T", "Ctrl+Shift+N", StringComparison.Ordinal)
        .Replace("⌘⌥↑", "Ctrl+Alt+Shift+Up", StringComparison.Ordinal)
        .Replace("⌘⌥↓", "Ctrl+Alt+Shift+Down", StringComparison.Ordinal)
        .Replace("⌘⌥K", "Ctrl+Alt+Shift+K", StringComparison.Ordinal)
        .Replace("⌘⌥T", "Ctrl+Alt+Shift+T", StringComparison.Ordinal)
        .Replace("⌘⌥1", "Ctrl+Alt+Shift+1", StringComparison.Ordinal)
        .Replace("⌘⌥2", "Ctrl+Alt+Shift+2", StringComparison.Ordinal)
        .Replace("⌘⌥3", "Ctrl+Alt+Shift+3", StringComparison.Ordinal);
}
