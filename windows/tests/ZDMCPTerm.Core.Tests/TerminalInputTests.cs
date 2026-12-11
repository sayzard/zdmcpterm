using System.Text;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

public class TerminalInputTests
{
    private static string Encode(TerminalEngine engine, KeyInput input) => Encoding.UTF8.GetString(engine.EncodeKey(input));

    private static void Write(TerminalEngine engine, string text) => engine.Feed(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void EncodesLegacyKeys()
    {
        using var engine = new TerminalEngine(80, 24);
        Assert.Equal("\r", Encode(engine, new KeyInput(TerminalKey.Enter)));
        Assert.Equal("\u001b", Encode(engine, new KeyInput(TerminalKey.Escape)));
        Assert.Equal("\u007f", Encode(engine, new KeyInput(TerminalKey.Backspace)));
        Assert.Equal("\t", Encode(engine, new KeyInput(TerminalKey.Tab)));
        Assert.Equal("\u001b[Z", Encode(engine, new KeyInput(TerminalKey.Tab, KeyModifiers.Shift)));
        Assert.Equal("\u001b[A", Encode(engine, new KeyInput(TerminalKey.ArrowUp)));
        Assert.Equal("\u001b[1;5C", Encode(engine, new KeyInput(TerminalKey.ArrowRight, KeyModifiers.Control)));
        Assert.Equal("\u001b[3~", Encode(engine, new KeyInput(TerminalKey.Delete)));
        Assert.Equal("\u001bOP", Encode(engine, new KeyInput(TerminalKey.F1)));
    }

    [Fact]
    public void EncodesControlAndAltCombinations()
    {
        using var engine = new TerminalEngine(80, 24);
        Assert.Equal("\u0003", Encode(engine, new KeyInput(TerminalKey.C, KeyModifiers.Control, "c", 'c')));
        Assert.Equal("\u0000", Encode(engine, new KeyInput(TerminalKey.Space, KeyModifiers.Control, " ", ' ')));
        Assert.Equal("\u001d", Encode(engine, new KeyInput(TerminalKey.BracketRight, KeyModifiers.Control, "]", ']')));
        // libghostty-vt has no legacy byte for Ctrl+[ and sends it as CSI u, so the app maps it to Escape itself.
        Assert.Equal("\u001b[91;5u", Encode(engine, new KeyInput(TerminalKey.BracketLeft, KeyModifiers.Control, "[", '[')));
        Assert.Equal("\u001bx", Encode(engine, new KeyInput(TerminalKey.X, KeyModifiers.Alt, "x", 'x')));
        Assert.Equal("\u001bX", Encode(engine, new KeyInput(TerminalKey.X, KeyModifiers.Alt | KeyModifiers.Shift, "X", 'x', KeyModifiers.Shift)));
    }

    [Fact]
    public void FollowsTheModesTheProgramSets()
    {
        using var engine = new TerminalEngine(80, 24);
        Write(engine, "\u001b[?1h"); // application cursor keys
        Assert.Equal("\u001bOA", Encode(engine, new KeyInput(TerminalKey.ArrowUp)));

        Write(engine, "\u001b[>1u"); // Kitty keyboard protocol: disambiguate
        Assert.Equal("\u001b[27u", Encode(engine, new KeyInput(TerminalKey.Escape)));
    }

    [Fact]
    public void LegacyKeysOnlyIgnoresTheKittyProtocolAndCsiU()
    {
        using var engine = new TerminalEngine(80, 24) { LegacyKeysOnly = true };
        Write(engine, "\u001b[>1u");
        Assert.Equal("\u001b", Encode(engine, new KeyInput(TerminalKey.Escape)));
        Assert.Equal("\u001b", Encode(engine, new KeyInput(TerminalKey.BracketLeft, KeyModifiers.Control, "[", '[')));
        Assert.Equal("", Encode(engine, new KeyInput(TerminalKey.Semicolon, KeyModifiers.Control, ";", ';')));
        Assert.Equal("\u0003", Encode(engine, new KeyInput(TerminalKey.C, KeyModifiers.Control, "c", 'c')));
        Assert.Equal("\u001b[1;5A", Encode(engine, new KeyInput(TerminalKey.ArrowUp, KeyModifiers.Control)));
    }

    [Fact]
    public void ReportsFocusOnlyWhenAsked()
    {
        using var engine = new TerminalEngine(80, 24);
        Assert.False(engine.IsModeEnabled(1004));
        Assert.Empty(engine.EncodeFocus(true));

        Write(engine, "\u001b[?1004h");
        Assert.True(engine.IsModeEnabled(1004));
        Assert.Equal("\u001b[I", Encoding.ASCII.GetString(engine.EncodeFocus(true)));
        Assert.Equal("\u001b[O", Encoding.ASCII.GetString(engine.EncodeFocus(false)));
    }

    private static string Mouse(TerminalEngine engine, MouseInput input) => Encoding.UTF8.GetString(engine.EncodeMouse(input));

    [Fact]
    public void ReportsMouseOnlyWhenTracking()
    {
        using var engine = new TerminalEngine(80, 24);
        Assert.False(engine.IsMouseTracking);
        Assert.Equal("", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Left, 4.5, 2.5)));

        Write(engine, "\u001b[?1000h");
        Assert.True(engine.IsMouseTracking);
        Write(engine, "\u001b[?1000l");
        Assert.False(engine.IsMouseTracking);
    }

    [Fact]
    public void EncodesSgrMouseReports()
    {
        // Claude Code's fullscreen renderer asks for these modes; it selects the option a click lands on.
        using var engine = new TerminalEngine(80, 24);
        Write(engine, "\u001b[?1000h\u001b[?1002h\u001b[?1003h\u001b[?1006h");

        Assert.Equal("\u001b[<0;5;3M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Left, 4.5, 2.5, AnyButtonPressed: true)));
        Assert.Equal("\u001b[<0;5;3m", Mouse(engine, new MouseInput(TerminalMouseAction.Release, TerminalMouseButton.Left, 4.5, 2.5)));
        Assert.Equal("\u001b[<2;1;1M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Right, 0, 0, AnyButtonPressed: true)));
        Assert.Equal("\u001b[<16;5;3M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Left, 4.5, 2.5, KeyModifiers.Control, AnyButtonPressed: true)));
        Assert.Equal("\u001b[<64;10;10M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.WheelUp, 9.2, 9.7)));
        Assert.Equal("\u001b[<65;10;10M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.WheelDown, 9.2, 9.7)));

        // Any-event tracking reports motion with no button held, once per cell.
        Assert.Equal("\u001b[<35;21;6M", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, null, 20.1, 5.1)));
        Assert.Equal("", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, null, 20.8, 5.9)));
        Assert.Equal("\u001b[<35;22;6M", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, null, 21.0, 5.9)));
    }

    [Fact]
    public void ReportsMotionOnlyAsTheModeAsks()
    {
        using var engine = new TerminalEngine(80, 24);
        Write(engine, "\u001b[?1000h\u001b[?1006h");
        Assert.Equal("", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, null, 3, 3)));
        Assert.Equal("", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, TerminalMouseButton.Left, 4, 3, AnyButtonPressed: true)));

        // Button-event tracking reports a drag, not a bare move.
        Write(engine, "\u001b[?1002h");
        Assert.Equal("", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, null, 5, 3)));
        Assert.Equal("\u001b[<32;7;4M", Mouse(engine, new MouseInput(TerminalMouseAction.Motion, TerminalMouseButton.Left, 6, 3, AnyButtonPressed: true)));
    }

    [Fact]
    public void EncodesX10ReportsAndClampsToTheGrid()
    {
        using var engine = new TerminalEngine(80, 24);
        Write(engine, "\u001b[?1000h");
        // No format mode: X10, each value offset by 32.
        Assert.Equal("\u001b[M !!", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Left, 0, 0)));

        Write(engine, "\u001b[?1006h");
        Assert.Equal("\u001b[<0;1;1M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Left, -3, -1)));
        Assert.Equal("\u001b[<0;80;24M", Mouse(engine, new MouseInput(TerminalMouseAction.Press, TerminalMouseButton.Left, 500, 99)));
    }

    [Fact]
    public void ReadsAnsiAndPrivateModes()
    {
        using var engine = new TerminalEngine(80, 24);
        Assert.True(engine.IsModeEnabled(7)); // auto-wrap is on by default
        Assert.False(engine.IsModeEnabled(4, ansi: true)); // insert mode
        Write(engine, "\u001b[4h");
        Assert.True(engine.IsModeEnabled(4, ansi: true));
    }
}
