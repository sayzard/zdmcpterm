using System.Buffers;
using System.Globalization;
using System.Text;

namespace ZDMCPTerm.Core.Text;

/// <summary>
/// The character classes and counts the macOS app's checks use, so a name valid on one platform is valid on the
/// other: Foundation's <c>CharacterSet.whitespacesAndNewlines</c> and <c>controlCharacters</c>, and Swift's
/// <c>String.count</c> (grapheme clusters, not UTF-16 units).
/// </summary>
public static class SwiftText
{
    /// <summary><c>CharacterSet.controlCharacters</c>: general categories Cc and Cf (so also ZWJ, BOM, bidi marks).</summary>
    public static bool IsControl(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format;

    /// <summary><c>CharacterSet.whitespaces</c>: general category Zs and U+0009 (no line breaks).</summary>
    public static bool IsWhitespace(Rune rune) =>
        rune.Value == 0x09 || Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator;

    /// <summary><c>CharacterSet.whitespacesAndNewlines</c>: Unicode Z* separators, U+0009–U+000D and U+0085.</summary>
    public static bool IsWhitespaceOrNewline(Rune rune) =>
        rune.Value is >= 0x09 and <= 0x0D or 0x85
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;

    public static bool ContainsControl(string text) => text.EnumerateRunes().Any(IsControl);

    public static bool ContainsWhitespaceOrControl(string text) =>
        text.EnumerateRunes().Any(rune => IsControl(rune) || IsWhitespaceOrNewline(rune));

    /// <summary><c>trimmingCharacters(in: .whitespacesAndNewlines)</c>.</summary>
    public static string Trim(string text)
    {
        var start = 0;
        while (start < text.Length && Rune.DecodeFromUtf16(text.AsSpan(start), out var rune, out var used) == OperationStatus.Done
               && IsWhitespaceOrNewline(rune))
        {
            start += used;
        }
        var end = text.Length;
        while (end > start && Rune.DecodeLastFromUtf16(text.AsSpan(start, end - start), out var rune, out var used) == OperationStatus.Done
               && IsWhitespaceOrNewline(rune))
        {
            end -= used;
        }
        return start == 0 && end == text.Length ? text : text[start..end];
    }

    /// <summary>Swift's <c>String.count</c>: grapheme clusters.</summary>
    public static int Count(string text) => new StringInfo(text).LengthInTextElements;

    /// <summary>Swift's <c>String.prefix(n)</c>: the first <paramref name="count"/> grapheme clusters.</summary>
    public static string Prefix(string text, int count)
    {
        var info = new StringInfo(text);
        return info.LengthInTextElements <= count ? text : info.SubstringByTextElements(0, count);
    }

    /// <summary>The grapheme clusters of <paramref name="text"/>, as Swift iterates a <c>String</c>.</summary>
    public static IEnumerable<string> Characters(string text)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext()) yield return elements.GetTextElement();
    }

    /// <summary>Swift's <c>lowercased()</c> for the comparisons the app makes: culture-independent.</summary>
    public static string Lower(string text) => text.ToLowerInvariant();

    public static bool EqualsIgnoringCase(string a, string b) => string.Equals(Lower(a), Lower(b), StringComparison.Ordinal);

    /// <summary>Foundation's <c>UUID.uuidString</c>: upper-case hex with dashes.</summary>
    public static string UuidString(Guid id) => id.ToString("D").ToUpperInvariant();
}
