using System.Text;

namespace ZDMCPTerm.Core.Localization;

/// <summary>
/// Reads an Apple <c>.strings</c> file (<c>"key" = "value";</c> with <c>/* */</c> and <c>//</c> comments), so the
/// Windows app uses the macOS app's string tables as they are.
/// </summary>
public static class StringsFile
{
    public static Dictionary<string, string> Parse(string text)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;
        while (true)
        {
            SkipSpaceAndComments(text, ref i);
            if (i >= text.Length) return entries;
            var key = ReadQuoted(text, ref i);
            SkipSpaceAndComments(text, ref i);
            Expect(text, ref i, '=');
            SkipSpaceAndComments(text, ref i);
            var value = ReadQuoted(text, ref i);
            SkipSpaceAndComments(text, ref i);
            Expect(text, ref i, ';');
            entries[key] = value;
        }
    }

    private static void SkipSpaceAndComments(string text, ref int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]) || text[i] == '\uFEFF')
            {
                i++;
            }
            else if (text.AsSpan(i).StartsWith("/*"))
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw new FormatException("unterminated comment");
                i = end + 2;
            }
            else if (text.AsSpan(i).StartsWith("//"))
            {
                var end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end + 1;
            }
            else
            {
                return;
            }
        }
    }

    private static void Expect(string text, ref int i, char c)
    {
        if (i >= text.Length || text[i] != c) throw new FormatException($"expected '{c}' at offset {i}");
        i++;
    }

    private static string ReadQuoted(string text, ref int i)
    {
        Expect(text, ref i, '"');
        var value = new StringBuilder();
        while (true)
        {
            if (i >= text.Length) throw new FormatException("unterminated string");
            var c = text[i++];
            if (c == '"') return value.ToString();
            if (c != '\\')
            {
                value.Append(c);
                continue;
            }
            if (i >= text.Length) throw new FormatException("unterminated escape");
            var escaped = text[i++];
            switch (escaped)
            {
                case 'n': value.Append('\n'); break;
                case 't': value.Append('\t'); break;
                case 'r': value.Append('\r'); break;
                case '0': value.Append('\0'); break;
                case 'U' or 'u':
                    value.Append((char)Convert.ToUInt16(text.Substring(i, 4), 16));
                    i += 4;
                    break;
                default: value.Append(escaped); break; // \" \\ \' and anything else stand for themselves
            }
        }
    }
}
