using System.Runtime.InteropServices;
using System.Windows.Input;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Terminal;

/// <summary>
/// Turns a WPF key press into a <see cref="KeyInput"/> when the terminal should encode it itself: named keys
/// (Enter, Esc, arrows, function keys, Space) and Ctrl or Alt combinations. Plain typing returns null and
/// reaches the terminal as text (TextInput), which is the path the keyboard layout and the IME use.
/// </summary>
internal static unsafe partial class KeyMapper
{
    public static KeyInput? Map(Key key, ModifierKeys modifiers, bool repeat)
    {
        var shift = (modifiers & ModifierKeys.Shift) != 0;
        var ctrl = (modifiers & ModifierKeys.Control) != 0;
        var alt = (modifiers & ModifierKeys.Alt) != 0;
        var terminalKey = ToTerminalKey(key);
        if (terminalKey == TerminalKey.Unidentified) return null;
        // Left to Windows: Alt+F4 closes the window, Alt+Space opens its menu.
        if (alt && !ctrl && key is Key.F4 or Key.Space) return null;

        var mods = (shift ? KeyModifiers.Shift : 0) | (ctrl ? KeyModifiers.Control : 0) | (alt ? KeyModifiers.Alt : 0);
        if (IsNamedKey(terminalKey))
        {
            var space = terminalKey == TerminalKey.Space;
            return new KeyInput(terminalKey, mods, space ? " " : "", space ? ' ' : 0u, Repeat: repeat);
        }
        if (!ctrl && !alt) return null;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        // AltGr is Ctrl+Alt to Windows: when it types a character (German Ctrl+Alt+Q is @), that is typing.
        if (ctrl && alt && TypedText(vk, shift, ctrlAlt: true).Length > 0) return null;
        var unshifted = TypedText(vk, shift: false, ctrlAlt: false);
        var shifted = shift ? TypedText(vk, shift: true, ctrlAlt: false) : unshifted;
        var unshiftedCodepoint = unshifted.Length > 0 ? (uint)char.ConvertToUtf32(unshifted, 0) : 0;
        var consumed = shift && shifted != unshifted ? KeyModifiers.Shift : KeyModifiers.None;
        return new KeyInput(terminalKey, mods, shifted, unshiftedCodepoint, consumed, repeat);
    }

    private static bool IsNamedKey(TerminalKey key) => key is TerminalKey.Enter or TerminalKey.Escape
        or TerminalKey.Backspace or TerminalKey.Tab or TerminalKey.Space or TerminalKey.Insert or TerminalKey.Delete
        or TerminalKey.Home or TerminalKey.End or TerminalKey.PageUp or TerminalKey.PageDown
        or TerminalKey.ArrowUp or TerminalKey.ArrowDown or TerminalKey.ArrowLeft or TerminalKey.ArrowRight
        or >= TerminalKey.F1 and <= TerminalKey.F24;

    private static TerminalKey ToTerminalKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => TerminalKey.A + (key - Key.A),
        >= Key.D0 and <= Key.D9 => TerminalKey.Digit0 + (key - Key.D0),
        >= Key.NumPad0 and <= Key.NumPad9 => TerminalKey.Numpad0 + (key - Key.NumPad0),
        >= Key.F1 and <= Key.F24 => TerminalKey.F1 + (key - Key.F1),
        Key.Enter => TerminalKey.Enter,
        Key.Escape => TerminalKey.Escape,
        Key.Back => TerminalKey.Backspace,
        Key.Tab => TerminalKey.Tab,
        Key.Space => TerminalKey.Space,
        Key.Insert => TerminalKey.Insert,
        Key.Delete => TerminalKey.Delete,
        Key.Home => TerminalKey.Home,
        Key.End => TerminalKey.End,
        Key.PageUp => TerminalKey.PageUp,
        Key.PageDown => TerminalKey.PageDown,
        Key.Up => TerminalKey.ArrowUp,
        Key.Down => TerminalKey.ArrowDown,
        Key.Left => TerminalKey.ArrowLeft,
        Key.Right => TerminalKey.ArrowRight,
        Key.OemTilde => TerminalKey.Backquote,
        Key.OemMinus => TerminalKey.Minus,
        Key.OemPlus => TerminalKey.Equal,
        Key.OemOpenBrackets => TerminalKey.BracketLeft,
        Key.OemCloseBrackets => TerminalKey.BracketRight,
        Key.OemPipe => TerminalKey.Backslash,
        Key.OemSemicolon => TerminalKey.Semicolon,
        Key.OemQuotes => TerminalKey.Quote,
        Key.OemComma => TerminalKey.Comma,
        Key.OemPeriod => TerminalKey.Period,
        Key.OemQuestion => TerminalKey.Slash,
        Key.OemBackslash => TerminalKey.IntlBackslash,
        Key.Add => TerminalKey.NumpadAdd,
        Key.Subtract => TerminalKey.NumpadSubtract,
        Key.Multiply => TerminalKey.NumpadMultiply,
        Key.Divide => TerminalKey.NumpadDivide,
        Key.Decimal => TerminalKey.NumpadDecimal,
        _ => TerminalKey.Unidentified,
    };

    /// <summary>Whether the key types a character with AltGr (Ctrl+Alt) on the current layout, so is typing, not a shortcut.</summary>
    public static bool AltGrTypes(Key key, bool shift) =>
        TypedText((uint)KeyInterop.VirtualKeyFromKey(key), shift, ctrlAlt: true).Length > 0;

    /// <summary>What the key types on the current layout with only Shift (and Caps Lock), or Ctrl+Alt for AltGr.</summary>
    private static string TypedText(uint vk, bool shift, bool ctrlAlt)
    {
        var state = stackalloc byte[256];
        new Span<byte>(state, 256).Clear();
        if (shift) state[0x10] = 0x80; // VK_SHIFT
        if (ctrlAlt)
        {
            state[0x11] = 0x80; // VK_CONTROL
            state[0x12] = 0x80; // VK_MENU
        }
        if (Keyboard.IsKeyToggled(Key.CapsLock)) state[0x14] = 0x01;
        var layout = GetKeyboardLayout(0);
        var scan = MapVirtualKeyEx(vk, 0 /* MAPVK_VK_TO_VSC */, layout);
        var buffer = stackalloc char[8];
        // Flag 4: leave the keyboard state (pending dead keys) alone.
        var length = ToUnicodeEx(vk, scan, state, buffer, 8, 4, layout);
        if (length <= 0) return "";
        var text = new string(buffer, 0, length);
        return text.Any(char.IsControl) ? "" : text;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetKeyboardLayout(uint threadId);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static partial uint MapVirtualKeyEx(uint code, uint mapType, nint layout);

    [LibraryImport("user32.dll")]
    private static partial int ToUnicodeEx(uint vk, uint scanCode, byte* keyState, char* buffer, int bufferLength, uint flags, nint layout);
}
