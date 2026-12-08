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
