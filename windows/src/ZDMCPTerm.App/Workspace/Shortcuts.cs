using System.Windows.Input;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The window's shortcuts: the macOS menu's key equivalents for tabs and panes (docs/WINDOWS_PORT.ko.md, UI 6c).
/// ⌘ becomes Ctrl+Shift, so plain Ctrl and Alt combinations stay with the terminal. The exceptions are tab
/// switching's Windows keys, Ctrl+Tab and Ctrl+Alt+digit (Ctrl+Shift+digit can belong to the input language
/// switcher); Ctrl+PageUp/PageDown stay with programs that switch their own tabs with them.
/// Ctrl+Shift+C and Ctrl+Shift+V are kept free for copy and paste. A macOS shortcut with Shift or Option besides ⌘
/// takes Ctrl+Alt+Shift: split down, the MCP activity log (⌘⇧M) and the MCP settings (⌘⌥,).
/// </summary>
internal static class Shortcuts
{
    /// <summary>Runs the shortcut <paramref name="e"/> is, if any; the MCP ones run the window's
    /// <paramref name="toggleActivity"/> and <paramref name="openMCPSettings"/>.</summary>
    public static bool TryRun(KeyEventArgs e, AppCoordinator coordinator, Action toggleActivity, Action openMCPSettings, out string? name)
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
                Key.W => ("close-pane", coordinator.CloseFocusedPane),
                Key.R => ("reconnect", coordinator.ReconnectFocusedSession),
                Key.D => ("split-right", () => coordinator.SplitFocusedPane(SplitAxis.Horizontal)),
                Key.K => ("clear", coordinator.ClearFocusedTerminal),
                Key.OemCloseBrackets => ("next-pane", coordinator.FocusNextPane),
                Key.OemOpenBrackets => ("previous-pane", coordinator.FocusPreviousPane),
                Key.Tab => ("previous-tab", () => coordinator.SelectAdjacentTab(-1)),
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
                Key.M => ("activity-log", toggleActivity),
                Key.OemComma => ("mcp-settings", openMCPSettings),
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
        .Replace("⌘D", "Ctrl+Shift+D", StringComparison.Ordinal)
        .Replace("⌘W", "Ctrl+Shift+W", StringComparison.Ordinal)
        .Replace("⌘R", "Ctrl+Shift+R", StringComparison.Ordinal);
}
