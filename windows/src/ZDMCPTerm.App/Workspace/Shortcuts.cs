using System.Windows.Input;
using ZDMCPTerm.App.Terminal;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The window's shortcuts: the macOS menu's key equivalents for tabs and panes (docs/WINDOWS_PORT.ko.md, UI 6c).
/// ⌘ becomes Ctrl+Shift, so plain Ctrl and Alt combinations stay with the terminal; tab switching takes the
/// Windows keys (Ctrl+Tab, Ctrl+Alt+digit) because Ctrl+Shift+digit can belong to the input language switcher.
/// Ctrl+Shift+C and Ctrl+Shift+V are kept free for copy and paste.
/// </summary>
internal static class Shortcuts
{
    /// <summary>Runs the shortcut <paramref name="e"/> is, if any.</summary>
    public static bool TryRun(KeyEventArgs e, AppCoordinator coordinator, out string? name)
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
                Key.Tab or Key.PageDown => ("next-tab", () => coordinator.SelectAdjacentTab(1)),
                Key.PageUp => ("previous-tab", () => coordinator.SelectAdjacentTab(-1)),
                _ => null,
            },
            // Ctrl+Alt is AltGr to Windows: a key that types with it is typing.
            CtrlAltShift when key == Key.D && !KeyMapper.AltGrTypes(key, shift: true) =>
                ("split-down", () => coordinator.SplitFocusedPane(SplitAxis.Vertical)),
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
        .Replace("⌘D", "Ctrl+Shift+D", StringComparison.Ordinal)
        .Replace("⌘W", "Ctrl+Shift+W", StringComparison.Ordinal)
        .Replace("⌘R", "Ctrl+Shift+R", StringComparison.Ordinal);
}
