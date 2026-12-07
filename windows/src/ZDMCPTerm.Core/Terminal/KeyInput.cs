namespace ZDMCPTerm.Core.Terminal;

/// <summary>A physical key, by its US-layout position (W3C UI Events code). Values are libghostty-vt's GhosttyKey.</summary>
public enum TerminalKey
{
    Unidentified = 0,
    Backquote = 1,
    Backslash = 2,
    BracketLeft = 3,
    BracketRight = 4,
    Comma = 5,
    Digit0 = 6, Digit1, Digit2, Digit3, Digit4, Digit5, Digit6, Digit7, Digit8, Digit9,
    Equal = 16,
    IntlBackslash = 17,
    IntlRo = 18,
    IntlYen = 19,
    A = 20, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    Minus = 46,
    Period = 47,
    Quote = 48,
    Semicolon = 49,
    Slash = 50,
    AltLeft = 51,
    AltRight = 52,
    Backspace = 53,
    CapsLock = 54,
    ContextMenu = 55,
    ControlLeft = 56,
    ControlRight = 57,
    Enter = 58,
    MetaLeft = 59,
    MetaRight = 60,
    ShiftLeft = 61,
    ShiftRight = 62,
    Space = 63,
    Tab = 64,
    Convert = 65,
    KanaMode = 66,
    NonConvert = 67,
    Delete = 68,
    End = 69,
    Help = 70,
    Home = 71,
    Insert = 72,
    PageDown = 73,
    PageUp = 74,
    ArrowDown = 75,
    ArrowLeft = 76,
    ArrowRight = 77,
    ArrowUp = 78,
    NumLock = 79,
    Numpad0 = 80, Numpad1, Numpad2, Numpad3, Numpad4, Numpad5, Numpad6, Numpad7, Numpad8, Numpad9,
    NumpadAdd = 90,
    NumpadDecimal = 95,
    NumpadDivide = 96,
    NumpadEnter = 97,
    NumpadMultiply = 104,
    NumpadSubtract = 107,
    NumpadSeparator = 108,
    Escape = 120,
    F1 = 121, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    PrintScreen = 148,
    ScrollLock = 149,
    Pause = 150,
}

/// <summary>Values are libghostty-vt's GhosttyMods.</summary>
[Flags]
public enum KeyModifiers : ushort
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2,
    Super = 1 << 3,
}

/// <summary>
/// A key press for <see cref="TerminalEngine.EncodeKey"/>.
/// </summary>
/// <param name="Text">
/// What the key types on the current layout with Shift applied but before Ctrl or Alt ("a", "A", "!"), or
/// empty for keys that type nothing (arrows, function keys, Enter).
/// </param>
/// <param name="UnshiftedCodepoint">What the key types without any modifier, or 0.</param>
/// <param name="ConsumedModifiers">Modifiers the layout used to produce <paramref name="Text"/> (Shift for "!").</param>
public readonly record struct KeyInput(
    TerminalKey Key,
    KeyModifiers Modifiers = KeyModifiers.None,
    string Text = "",
    uint UnshiftedCodepoint = 0,
    KeyModifiers ConsumedModifiers = KeyModifiers.None,
    bool Repeat = false);
