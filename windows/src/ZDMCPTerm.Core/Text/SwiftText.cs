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
    public static string Trim(string text) => Trim(text, IsWhitespaceOrNewline);

    /// <summary><c>trimmingCharacters(in: .whitespaces)</c>: spaces and tabs only, so line breaks stay.</summary>
    public static string TrimWhitespaces(string text) => Trim(text, IsWhitespace);

    private static string Trim(string text, Func<Rune, bool> trimmed)
    {
        var start = 0;
        while (start < text.Length && Rune.DecodeFromUtf16(text.AsSpan(start), out var rune, out var used) == OperationStatus.Done
               && trimmed(rune))
        {
            start += used;
        }
        var end = text.Length;
        while (end > start && Rune.DecodeLastFromUtf16(text.AsSpan(start, end - start), out var rune, out var used) == OperationStatus.Done
               && trimmed(rune))
        {
            end -= used;
        }
        return start == 0 && end == text.Length ? text : text[start..end];
    }

    /// <summary>
    /// <c>components(separatedBy: .newlines)</c>: split at each of U+000A–U+000D, U+0085, U+2028 and U+2029, one
    /// character at a time, so CRLF leaves an empty piece between.
    /// </summary>
    public static string[] SplitNewlines(string text) => text.Split(NewlineChars);

    private static readonly char[] NewlineChars = ['\n', '\v', '\f', '\r', (char)0x85, (char)0x2028, (char)0x2029];

    /// <summary>Swift's <c>String ==</c>: canonical equivalence, so a precomposed letter equals its decomposed form.</summary>
    public static bool CanonicallyEquals(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) || string.Equals(Decomposed(a), Decomposed(b), StringComparison.Ordinal);

    /// <summary>Keys compared as Swift compares <c>String</c> keys of a dictionary or set (canonical equivalence).</summary>
    public static StringComparer Canonical { get; } = new CanonicalComparer();

    private static string Decomposed(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // A lone surrogate, which a Swift string cannot hold.
            return text;
        }
    }

    private sealed class CanonicalComparer : StringComparer
    {
        public override int Compare(string? x, string? y) =>
            string.CompareOrdinal(x is null ? null : Decomposed(x), y is null ? null : Decomposed(y));

        public override bool Equals(string? x, string? y) =>
            x is null || y is null ? ReferenceEquals(x, y) : CanonicallyEquals(x, y);

        public override int GetHashCode(string obj) => StringComparer.Ordinal.GetHashCode(Decomposed(obj));
    }

    /// <summary>Swift's <c>String.count</c>: grapheme clusters.</summary>
    public static int Count(string text) => new StringInfo(text).LengthInTextElements;

    /// <summary>Swift's <c>String.prefix(n)</c>: the first <paramref name="count"/> grapheme clusters.</summary>
    public static string Prefix(string text, int count)
    {
        var info = new StringInfo(text);
        return info.LengthInTextElements <= count ? text : info.SubstringByTextElements(0, count);
    }

    /// <summary>
    /// Swift's <c>hasPrefix</c> for an ASCII <paramref name="prefix"/>: the text starts with it and a character
    /// (grapheme cluster) starts right after it, so <c>"#\u0301x"</c> does not start with <c>"#"</c>.
    /// </summary>
    public static bool HasPrefix(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal)
        && (prefix.Length == 0 || text.Length == prefix.Length
            || StringInfo.GetNextTextElementLength(text.AsSpan(prefix.Length - 1)) == 1);

    /// <summary>Swift's <c>String.suffix(n)</c>: the last <paramref name="count"/> grapheme clusters.</summary>
    public static string Suffix(string text, int count)
    {
        var characters = Characters(text).ToList();
        return characters.Count <= count ? text : string.Concat(characters.Skip(characters.Count - count));
    }

    /// <summary>The grapheme clusters of <paramref name="text"/>, as Swift iterates a <c>String</c>.</summary>
    public static IEnumerable<string> Characters(string text)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext()) yield return elements.GetTextElement();
    }

    /// <summary>
    /// Swift's <c>split(separator:maxSplits:)</c> with empty pieces left out: the text is cut at each grapheme cluster
    /// that is exactly <paramref name="separator"/>, an empty piece neither appears nor counts toward
    /// <paramref name="maxSplits"/>, and once that many pieces are cut the rest is one last piece
    /// (<c>"::80"</c> gives <c>["80"]</c>, <c>"a::b"</c> with one split gives <c>["a", ":b"]</c>).
    /// </summary>
    public static List<string> Split(string text, char separator, int maxSplits = int.MaxValue)
    {
        var pieces = new List<string>();
        if (text.Length == 0) return pieces;
        if (maxSplits == 0)
        {
            pieces.Add(text);
            return pieces;
        }
        var start = 0;
        var index = 0;
        while (index < text.Length)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(index));
            if (length == 1 && text[index] == separator)
            {
                var cut = index > start;
                if (cut) pieces.Add(text[start..index]);
                index += 1;
                start = index;
                if (cut && pieces.Count == maxSplits) break;
                continue;
            }
            index += length;
        }
        if (start < text.Length) pieces.Add(text[start..]);
        return pieces;
    }

    /// <summary>
    /// Swift's <c>split(whereSeparator: { $0.isWhitespace })</c>: the text cut at each grapheme cluster whose first
    /// scalar is white space (line breaks included), with empty pieces left out.
    /// </summary>
    public static List<string> SplitWhitespace(string text)
    {
        var pieces = new List<string>();
        var start = 0;
        var index = 0;
        while (index < text.Length)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(index));
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out var first, out _) == OperationStatus.Done && IsWhitespaceOrNewline(first))
            {
                if (index > start) pieces.Add(text[start..index]);
                start = index + length;
            }
            index += length;
        }
        if (start < text.Length) pieces.Add(text[start..]);
        return pieces;
    }

    /// <summary>
    /// Swift's <c>firstIndex(of:)</c> for an ASCII <paramref name="character"/>: the UTF-16 offset of the first grapheme
    /// cluster that is exactly that character, or -1 (<c>":\u0301"</c> is one cluster, so it holds no colon).
    /// </summary>
    public static int FirstIndexOf(string text, char character)
    {
        var index = 0;
        while (index < text.Length)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(index));
            if (length == 1 && text[index] == character) return index;
            index += length;
        }
        return -1;
    }

    /// <summary>
    /// Swift's <c>contains</c> of one string in another: <paramref name="other"/> appears as whole grapheme clusters,
    /// each canonically equal, so <c>"e\u0301"</c> holds no <c>"e"</c>.
    /// </summary>
    public static bool ContainsCharacters(string text, string other)
    {
        if (other.Length == 0) return true;
        var haystack = Characters(text).ToList();
        var needle = Characters(other).ToList();
        for (var start = 0; start + needle.Count <= haystack.Count; start++)
        {
            var matched = 0;
            while (matched < needle.Count && CanonicallyEquals(haystack[start + matched], needle[matched])) matched++;
            if (matched == needle.Count) return true;
        }
        return false;
    }

    /// <summary>Swift's <c>lowercased()</c> for the comparisons the app makes: culture-independent.</summary>
    public static string Lower(string text) => text.ToLowerInvariant();

    public static bool EqualsIgnoringCase(string a, string b) => string.Equals(Lower(a), Lower(b), StringComparison.Ordinal);

    /// <summary>Foundation's <c>UUID.uuidString</c>: upper-case hex with dashes.</summary>
    public static string UuidString(Guid id) => id.ToString("D").ToUpperInvariant();
}
