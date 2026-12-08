using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Key names for <c>send_input</c>'s <c>key</c>, as <c>TerminalControlKey.encode</c> reads them on macOS. The edge cases
/// (combining marks, the Kelvin sign) were checked against the Swift code.
/// </summary>
public sealed class TerminalControlKeyTests
{
    [Theory]
    [InlineData("enter", "0D")]
    [InlineData("return", "0D")]
    [InlineData("cr", "0D")]
    [InlineData("lf", "0A")]
    [InlineData("newline", "0A")]
    [InlineData("tab", "09")]
    [InlineData("escape", "1B")]
    [InlineData("esc", "1B")]
    [InlineData("backspace", "7F")]
    [InlineData("bs", "7F")]
    [InlineData("delete", "1B5B337E")]
    [InlineData("del", "1B5B337E")]
    [InlineData("space", "20")]
    [InlineData("up", "1B5B41")]
    [InlineData("down", "1B5B42")]
    [InlineData("right", "1B5B43")]
    [InlineData("left", "1B5B44")]
    [InlineData("home", "1B5B48")]
    [InlineData("end", "1B5B46")]
    [InlineData("pageup", "1B5B357E")]
    [InlineData("pgup", "1B5B357E")]
    [InlineData("pagedown", "1B5B367E")]
    [InlineData("pgdn", "1B5B367E")]
    [InlineData("ctrl+a", "01")]
    [InlineData("ctrl+c", "03")]
    [InlineData("ctrl+z", "1A")]
    [InlineData("c-d", "04")]
    [InlineData("ENTER\t", "0D")]
    [InlineData(" CTRL+C\n", "03")]
    // The Kelvin sign lowers to "k".
    [InlineData("ctrl+K", "0B")]
    [InlineData("c-K", "0B")]
    public void EncodesKnownKeys(string name, string expectedHex) =>
        Assert.Equal(expectedHex, Convert.ToHexString(TerminalControlKey.Encode(name)!));

    [Theory]
    [InlineData("")]
    [InlineData("f13")]
    [InlineData("ctrl+1")]
    [InlineData("ctrl+ab")]
    [InlineData("ctrl+")]
    [InlineData("c-")]
    [InlineData("ctrl+á")]
    // A combining mark joins the character before it: "+\u0301" is not "+", and "a\u0301" is not "a".
    [InlineData("ctrl+\u0301a")]
    [InlineData("ctrl+a\u0301")]
    [InlineData("c-\u0301b")]
    [InlineData("ctrl+\r\n")]
    // A byte order mark is not white space, and "e\u0301nter" is not "enter".
    [InlineData("\uFEFFenter")]
    [InlineData("e\u0301nter")]
    public void RefusesOtherNames(string name) => Assert.Null(TerminalControlKey.Encode(name));
}
