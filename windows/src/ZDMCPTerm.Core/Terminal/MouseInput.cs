namespace ZDMCPTerm.Core.Terminal;

/// <summary>Values are libghostty-vt's GhosttyMouseAction.</summary>
public enum TerminalMouseAction
{
    Press = 0,
    Release = 1,
    Motion = 2,
}

/// <summary>Values are libghostty-vt's GhosttyMouseButton. The wheel is buttons 4 (up) and 5 (down), as in X11.</summary>
public enum TerminalMouseButton
{
    Left = 1,
    Right = 2,
    Middle = 3,
    WheelUp = 4,
    WheelDown = 5,
}

/// <summary>
/// A mouse event for <see cref="TerminalEngine.EncodeMouse"/>.
/// </summary>
/// <param name="Button">The button pressed or released, or the one held during a motion; null for a motion with none held.</param>
/// <param name="Column">Cells from the grid's left edge; the fraction is the position inside the cell.</param>
/// <param name="Row">Cells from the viewport's top edge.</param>
/// <param name="AnyButtonPressed">Whether a button is held, which button-event tracking (mode 1002) needs for motion.</param>
/// <param name="CellWidthPixels">A cell's size in device pixels, for SGR-Pixels reports (mode 1016).</param>
public readonly record struct MouseInput(
    TerminalMouseAction Action,
    TerminalMouseButton? Button,
    double Column,
    double Row,
    KeyModifiers Modifiers = KeyModifiers.None,
    bool AnyButtonPressed = false,
    uint CellWidthPixels = 1,
    uint CellHeightPixels = 1);
