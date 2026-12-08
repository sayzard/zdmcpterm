using System.Windows;
using System.Windows.Media;

namespace ZDMCPTerm.App.Terminal;

/// <summary>
/// The terminal font, its fallbacks and the cell grid it defines. <see cref="GlyphRun"/> does no font
/// fallback, so every codepoint is looked up here: the first font (in the cell's weight and style) whose
/// character map has it wins, which puts Hangul in Malgun Gothic when the terminal font has none.
/// </summary>
/// <remarks>
/// Cell sizes are whole device pixels, so rows and columns land on pixel boundaries at any scale.
/// </remarks>
internal sealed class FontSet
{
    private static readonly string[] PrimaryCandidates = ["Cascadia Mono", "Consolas", "Courier New"];

    private static readonly string[] FallbackFamilies =
    [
        "Malgun Gothic", "Segoe UI Symbol", "Segoe UI Emoji", "Microsoft YaHei", "Yu Gothic", "Nirmala UI",
        "Segoe UI", "Arial Unicode MS",
    ];

    // Faces by style (regular, bold, italic, bold italic), primary first, then the fallbacks.
    private readonly GlyphTypeface[][] _faces = new GlyphTypeface[4][];
    private readonly Dictionary<(int Codepoint, int Style), GlyphLookup> _cache = [];

    public FontSet(string? family, double emSize, double pixelsPerDip)
    {
        EmSize = emSize;
        PixelsPerDip = pixelsPerDip;
        var primary = (family is null ? PrimaryCandidates : [family, .. PrimaryCandidates])
            .First(name => TryFace(name, FontStyles.Normal, FontWeights.Normal) is not null);
        FamilyName = primary;

        for (var style = 0; style < 4; style++)
        {
            var weight = (style & 1) != 0 ? FontWeights.Bold : FontWeights.Normal;
            var fontStyle = (style & 2) != 0 ? FontStyles.Italic : FontStyles.Normal;
            _faces[style] = [.. new[] { primary }.Concat(FallbackFamilies)
                .Select(name => TryFace(name, fontStyle, weight))
                .OfType<GlyphTypeface>()];
        }

        var regular = _faces[0][0];
        var advance = regular.CharacterToGlyphMap.TryGetValue('M', out var m) ? regular.AdvanceWidths[m] : 0.6;
        CellWidth = Snap(advance * emSize, Math.Round);
        CellHeight = Snap(regular.Height * emSize, Math.Ceiling);
        // Put the extra height from rounding above the text, split evenly.
        var ascent = regular.Baseline * emSize;
        Baseline = Snap(ascent + (CellHeight - regular.Height * emSize) / 2, Math.Round);
        UnderlineY = Math.Min(CellHeight - Pixel, Snap(Baseline - regular.UnderlinePosition * emSize, Math.Round));
        StrikeY = Snap(Baseline - regular.StrikethroughPosition * emSize, Math.Round);
        LineThickness = Math.Max(Pixel, Snap(regular.UnderlineThickness * emSize, Math.Round));
    }

    public string FamilyName { get; }
    public double EmSize { get; }
    public double PixelsPerDip { get; }

    /// <summary>One device pixel, in device-independent units.</summary>
    public double Pixel => 1 / PixelsPerDip;

    public double CellWidth { get; }
    public double CellHeight { get; }

    /// <summary>The text baseline from the top of a cell.</summary>
    public double Baseline { get; }

    public double UnderlineY { get; }
    public double StrikeY { get; }
    public double LineThickness { get; }

    /// <summary>The face and glyph that draw <paramref name="codepoint"/>; the primary face's missing glyph when no font has it.</summary>
    public GlyphLookup Lookup(int codepoint, bool bold, bool italic)
    {
        var style = (bold ? 1 : 0) | (italic ? 2 : 0);
        if (_cache.TryGetValue((codepoint, style), out var found)) return found;
        found = new GlyphLookup(_faces[style][0], 0);
        foreach (var face in _faces[style])
        {
            if (face.CharacterToGlyphMap.TryGetValue(codepoint, out var glyph))
            {
                found = new GlyphLookup(face, glyph);
                break;
            }
        }
        _cache[(codepoint, style)] = found;
        return found;
    }

    private double Snap(double dips, Func<double, double> round) => Math.Max(1, round(dips * PixelsPerDip)) / PixelsPerDip;

    private static GlyphTypeface? TryFace(string family, FontStyle style, FontWeight weight)
    {
        var typeface = new Typeface(new FontFamily(family), style, weight, FontStretches.Normal);
        // An unknown family falls back to the default UI font; only accept the family asked for.
        if (!typeface.TryGetGlyphTypeface(out var face)) return null;
        return face.FamilyNames.Values.Any(name => string.Equals(name, family, StringComparison.OrdinalIgnoreCase)) ? face : null;
    }
}

internal readonly record struct GlyphLookup(GlyphTypeface Face, ushort Glyph)
{
    public double Advance(double emSize) => Face.AdvanceWidths[Glyph] * emSize;
}
