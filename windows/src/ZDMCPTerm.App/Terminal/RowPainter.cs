using System.Text;
using System.Windows;
using System.Windows.Media;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Terminal;

/// <summary>
/// Draws snapshot rows with <see cref="GlyphRun"/>s: backgrounds merged into runs, then text grouped into one
/// glyph run per face and color, every glyph placed on its cell (one cell, two for wide characters).
/// </summary>
internal sealed class RowPainter
{
    private static readonly Rgb SelectionBackground = new(0x26, 0x4F, 0x78);

    private readonly Dictionary<Rgb, SolidColorBrush> _brushes = [];
    private readonly List<ushort> _glyphs = [];
    private readonly List<double> _positions = [];
    private FontSet _fonts;

    public RowPainter(FontSet fonts) => _fonts = fonts;

    public FontSet Fonts
    {
        get => _fonts;
        set => _fonts = value;
    }

    public SolidColorBrush Brush(Rgb color)
    {
        if (!_brushes.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
            brush.Freeze();
            _brushes[color] = brush;
        }
        return brush;
    }

    /// <summary>The colors a cell is drawn with, after inverse, faint and selection.</summary>
    public static (Rgb Foreground, Rgb? Background) Colors(in SnapshotCell cell, TerminalSnapshot snapshot)
    {
        var foreground = cell.HasForeground ? cell.Foreground : snapshot.DefaultForeground;
        Rgb? background = cell.HasBackground ? cell.Background : null;
        if ((cell.Style & CellStyle.Inverse) != 0)
        {
            (foreground, background) = (background ?? snapshot.DefaultBackground, foreground);
        }
        if (cell.Selected) background = SelectionBackground;
        if ((cell.Style & CellStyle.Faint) != 0) foreground = Mix(foreground, background ?? snapshot.DefaultBackground);
        return (foreground, background);
    }

    /// <summary>Draws row <paramref name="row"/> with its top at y = 0.</summary>
    public void PaintRow(DrawingContext dc, SnapshotRow row, TerminalSnapshot snapshot)
    {
        PaintBackgrounds(dc, row, snapshot);
        PaintText(dc, row, snapshot, 0, row.Cells.Length, foregroundOverride: null);
    }

    /// <summary>The text of cells [from, to) only, in one color if given (the glyph under a block cursor).</summary>
    public void PaintText(DrawingContext dc, SnapshotRow row, TerminalSnapshot snapshot, int from, int to, Rgb? foregroundOverride)
    {
        var cw = _fonts.CellWidth;
        GlyphTypeface? runFace = null;
        Rgb runColor = default;
        for (var x = from; x < to; x++)
        {
            ref readonly var cell = ref row.Cells[x];
            if (cell.Width is CellWidth.SpacerTail or CellWidth.SpacerHead) continue;
            var (foreground, _) = Colors(cell, snapshot);
            if (foregroundOverride is { } forced) foreground = forced;
            var span = cell.Width == CellWidth.Wide ? 2 : 1;

            if (cell.Underline != 0) PaintUnderline(dc, cell.Underline, x * cw, span * cw, foreground);
            if ((cell.Style & CellStyle.Strikethrough) != 0) Line(dc, x * cw, span * cw, _fonts.StrikeY, foreground);
            if ((cell.Style & CellStyle.Overline) != 0) Line(dc, x * cw, span * cw, 0, foreground);

            if (cell.TextLength == 0 || (cell.Style & CellStyle.Invisible) != 0) continue;
            var text = row.TextOf(x);
            if (text is " ") continue;

            var bold = (cell.Style & CellStyle.Bold) != 0;
            var italic = (cell.Style & CellStyle.Italic) != 0;
            var first = true;
            foreach (var rune in text.EnumerateRunes())
            {
                var glyph = _fonts.Lookup(rune.Value, bold, italic);
                if (runFace is not null && (glyph.Face != runFace || foreground != runColor))
                {
                    Flush(dc, runFace, runColor);
                }
                runFace = glyph.Face;
                runColor = foreground;
                double position;
                if (first)
                {
                    // Center a glyph that is narrower than its cells (Hangul from a fallback font in two cells).
                    var room = span * cw - glyph.Advance(_fonts.EmSize);
                    position = x * cw + (room > 0 && span == 2 ? Snap(room / 2) : 0);
                }
                else
                {
                    // Combining marks have no advance and draw to the left of their origin, over the base.
                    position = (x + span) * cw;
                }
                _glyphs.Add(glyph.Glyph);
                _positions.Add(position);
                first = false;
            }
        }
        if (runFace is not null) Flush(dc, runFace, runColor);
    }

    /// <summary>Draws text that is not in the snapshot (the IME's composition) on the cell grid from cell <paramref name="x"/>.</summary>
    public void PaintString(DrawingContext dc, string text, int x, Rgb color)
    {
        var cw = _fonts.CellWidth;
        GlyphTypeface? runFace = null;
        foreach (var rune in text.EnumerateRunes())
        {
            var glyph = _fonts.Lookup(rune.Value, bold: false, italic: false);
            if (runFace is not null && glyph.Face != runFace) Flush(dc, runFace, color);
            runFace = glyph.Face;
            var span = IsWide(rune) ? 2 : 1;
            var room = span * cw - glyph.Advance(_fonts.EmSize);
            _glyphs.Add(glyph.Glyph);
            _positions.Add(x * cw + (room > 0 && span == 2 ? Snap(room / 2) : 0));
            x += span;
        }
        if (runFace is not null) Flush(dc, runFace, color);
    }

    private void PaintBackgrounds(DrawingContext dc, SnapshotRow row, TerminalSnapshot snapshot)
    {
        var cw = _fonts.CellWidth;
        Rgb? current = null;
        var start = 0;
        for (var x = 0; x <= row.Cells.Length; x++)
        {
            Rgb? background = x < row.Cells.Length ? Colors(row.Cells[x], snapshot).Background : null;
            if (background == current) continue;
            if (current is { } color) dc.DrawRectangle(Brush(color), null, new Rect(start * cw, 0, (x - start) * cw, _fonts.CellHeight));
            current = background;
            start = x;
        }
    }

    private void PaintUnderline(DrawingContext dc, byte style, double x, double width, Rgb color)
    {
        Line(dc, x, width, _fonts.UnderlineY, color);
        // Double underline: a second line two pixels above. Curly, dotted and dashed are drawn single for now.
        if (style == 2) Line(dc, x, width, _fonts.UnderlineY - 2 * _fonts.Pixel - _fonts.LineThickness, color);
    }

    private void Line(DrawingContext dc, double x, double width, double y, Rgb color) =>
        dc.DrawRectangle(Brush(color), null, new Rect(x, y, width, _fonts.LineThickness));

    private void Flush(DrawingContext dc, GlyphTypeface face, Rgb color)
    {
        if (_glyphs.Count == 0) return;
        var advances = new double[_glyphs.Count];
        for (var i = 0; i < advances.Length - 1; i++) advances[i] = _positions[i + 1] - _positions[i];
        advances[^1] = _fonts.CellWidth;
        var run = new GlyphRun(face, 0, false, _fonts.EmSize, (float)_fonts.PixelsPerDip, _glyphs.ToArray(),
            new Point(_positions[0], _fonts.Baseline), advances, null, null, null, null, null, null);
        dc.DrawGlyphRun(Brush(color), run);
        _glyphs.Clear();
        _positions.Clear();
    }

    private double Snap(double dips) => Math.Round(dips * _fonts.PixelsPerDip) / _fonts.PixelsPerDip;

    private static Rgb Mix(Rgb a, Rgb b) => new((byte)((a.R + b.R) / 2), (byte)((a.G + b.G) / 2), (byte)((a.B + b.B) / 2));

    /// <summary>How many cells <paramref name="text"/> takes (East Asian wide characters take two).</summary>
    public static int CellCount(string text)
    {
        var cells = 0;
        foreach (var rune in text.EnumerateRunes()) cells += IsWide(rune) ? 2 : 1;
        return cells;
    }

    private static bool IsWide(Rune rune) => rune.Value switch
    {
        >= 0x1100 and <= 0x115F => true, // Hangul Jamo initial consonants
        >= 0x2E80 and <= 0x303E => true, // CJK radicals, punctuation
        >= 0x3041 and <= 0x33FF => true, // kana, Hangul compatibility Jamo, CJK compatibility
        >= 0x3400 and <= 0x4DBF => true,
        >= 0x4E00 and <= 0x9FFF => true,
        >= 0xA960 and <= 0xA97F => true, // Hangul Jamo extended-A
        >= 0xAC00 and <= 0xD7A3 => true, // Hangul syllables
        >= 0xF900 and <= 0xFAFF => true,
        >= 0xFE30 and <= 0xFE4F => true,
        >= 0xFF00 and <= 0xFF60 => true, // fullwidth forms
        >= 0xFFE0 and <= 0xFFE6 => true,
        >= 0x1F300 and <= 0x1F64F => true, // emoji
        >= 0x1F900 and <= 0x1F9FF => true,
        >= 0x20000 and <= 0x3FFFD => true,
        _ => false,
    };
}
