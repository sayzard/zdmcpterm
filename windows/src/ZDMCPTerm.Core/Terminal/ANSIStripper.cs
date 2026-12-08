using System.Globalization;
using System.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>Port of the macOS <c>ANSIStripper</c>: terminal output as plain text for MCP clients.</summary>
public static class ANSIStripper
{
    private const char Esc = (char)0x1B;
    private const char Replacement = (char)0xFFFD;

    /// <summary>
    /// Removes CSI, OSC, DCS/SOS/PM/APC, charset designation and two-byte ESC sequences, turns CRLF into LF and
    /// drops a lone CR, NUL and BEL. A backspace removes the last character (grapheme cluster, as Swift's
    /// <c>removeLast()</c> does) unless the text is empty or ends with a line break.
    /// </summary>
    /// <remarks>
    /// Works on UTF-16 units but steps over a whole scalar wherever the macOS version skips one, so a surrogate pair
    /// is never split. Every character that starts or ends a sequence is ASCII. A lone surrogate, which a Swift
    /// string cannot hold, comes out as U+FFFD.
    /// </remarks>
    public static string Strip(string input)
    {
        if (input.Length == 0) return "";
        var output = new StringBuilder(input.Length);
        var lineStart = 0;
        var count = input.Length;
        var i = 0;
        while (i < count)
        {
            var c = input[i];
            if (c == Esc)
            {
                i++;
                if (i >= count) break;
                switch (input[i])
                {
                    case '[':
                        // CSI: parameters and intermediates up to a final byte 0x40–0x7E.
                        i++;
                        while (i < count)
                        {
                            var v = input[i++];
                            if (v is >= (char)0x40 and <= (char)0x7E) break;
                        }
                        break;
                    case ']':
                        // OSC: ends at BEL or ST (ESC \).
                        i++;
                        while (i < count)
                        {
                            if (input[i] == (char)0x07)
                            {
                                i++;
                                break;
                            }
                            if (IsStringTerminator(input, i))
                            {
                                i += 2;
                                break;
                            }
                            i++;
                        }
                        break;
                    case 'P' or 'X' or '^' or '_':
                        // DCS, SOS, PM, APC: end at ST only.
                        i++;
                        while (i < count)
                        {
                            if (IsStringTerminator(input, i))
                            {
                                i += 2;
                                break;
                            }
                            i++;
                        }
                        break;
                    case '(' or ')' or '*' or '+':
                        // Charset designation: ESC ( and one more scalar.
                        i++;
                        if (i < count) i += ScalarLength(input, i);
                        break;
                    default:
                        i += ScalarLength(input, i);
                        break;
                }
            }
            else if (c == '\r')
            {
                if (i + 1 < count && input[i + 1] == '\n')
                {
                    output.Append('\n');
                    lineStart = output.Length;
                    i += 2;
                }
                else
                {
                    // A lone CR (a progress bar redrawing its line) is dropped.
                    i++;
                }
            }
            else if (c is (char)0x07 or (char)0x08 or (char)0x00)
            {
                if (c == (char)0x08 && output.Length > 0 && output[^1] != '\n') RemoveLastCharacter(output, lineStart);
                i++;
            }
            else
            {
                var length = ScalarLength(input, i);
                if (length == 2) output.Append(input, i, 2);
                else output.Append(char.IsSurrogate(c) ? Replacement : c);
                if (c == '\n') lineStart = output.Length;
                i += length;
            }
        }
        return output.ToString();
    }

    private static bool IsStringTerminator(string input, int i) =>
        input[i] == Esc && i + 1 < input.Length && input[i + 1] == '\\';

    private static int ScalarLength(string input, int i) =>
        char.IsHighSurrogate(input[i]) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]) ? 2 : 1;

    /// <summary>
    /// Removes the last grapheme cluster. A line break always ends a cluster, so only the current line needs
    /// segmenting. An ASCII character after another ASCII character (or at the line start) is a cluster of its
    /// own: the only rules that join something to the character before it need a non-ASCII character there.
    /// </summary>
    private static void RemoveLastCharacter(StringBuilder output, int lineStart)
    {
        var end = output.Length;
        if (output[end - 1] < 0x80 && (end - 1 == lineStart || output[end - 2] < 0x80))
        {
            output.Length = end - 1;
            return;
        }
        var line = output.ToString(lineStart, end - lineStart);
        var lastStart = 0;
        for (var position = 0; position < line.Length; position += StringInfo.GetNextTextElementLength(line, position))
        {
            lastStart = position;
        }
        output.Length = lineStart + lastStart;
    }
}
