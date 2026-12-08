using System.Text;

namespace ZDMCPTerm.Core.Terminal;

public readonly record struct Rgb(byte R, byte G, byte B);

public enum CellWidth : byte
{
    Narrow = 0,

    /// <summary>The first column of a double-width character (most Hangul and CJK).</summary>
    Wide = 1,

    /// <summary>The second column of a double-width character; draw nothing.</summary>
    SpacerTail = 2,

    /// <summary>Padding at the end of a row when a wide character wrapped to the next row; draw nothing.</summary>
    SpacerHead = 3,
}

[Flags]
public enum CellStyle : ushort
{
    None = 0,
    Bold = 1 << 0,
    Italic = 1 << 1,
    Faint = 1 << 2,
    Blink = 1 << 3,
    Inverse = 1 << 4,
    Invisible = 1 << 5,
    Strikethrough = 1 << 6,
    Overline = 1 << 7,
}

public enum CursorShape : byte
{
    Bar = 0,
    Block = 1,
    Underline = 2,
    BlockHollow = 3,
}

public readonly record struct SnapshotCursor(ushort X, ushort Y, CursorShape Shape, bool Blinking, bool OnWideTail);

/// <summary>One cell. Its text lives in the row's character buffer (<see cref="SnapshotRow.Text"/>).</summary>
public struct SnapshotCell
{
    public int TextStart;
    public int TextLength;

    /// <summary>The cell's own foreground; <see cref="HasForeground"/> false means the terminal default.</summary>
    public Rgb Foreground;

    /// <summary>The cell's own background; <see cref="HasBackground"/> false means the terminal default.</summary>
    public Rgb Background;

    public bool HasForeground;
    public bool HasBackground;
    public CellStyle Style;

    /// <summary>0 none, 1 single, 2 double, 3 curly, 4 dotted, 5 dashed.</summary>
    public byte Underline;

    public CellWidth Width;
    public bool Selected;
}

public sealed class SnapshotRow
{
    internal SnapshotRow(int cols)
    {
        Cells = new SnapshotCell[cols];
        Text = new char[cols * 2];
    }

    public SnapshotCell[] Cells { get; }

    /// <summary>UTF-16 text of the row's cells, addressed by <see cref="SnapshotCell.TextStart"/>.</summary>
    public char[] Text { get; internal set; }

    /// <summary>The snapshot <see cref="TerminalSnapshot.Version"/> in which this row last changed.</summary>
    public long Version { get; internal set; }

    public ReadOnlySpan<char> TextOf(int x) => Text.AsSpan(Cells[x].TextStart, Cells[x].TextLength);
}

/// <summary>
/// A copy of what the terminal shows, made on the UI thread by <see cref="TerminalRenderState"/> and only
/// read there, so a renderer draws it without holding the terminal's lock.
/// </summary>
public sealed class TerminalSnapshot
{
    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public SnapshotRow[] RowData { get; private set; } = [];
    public Rgb DefaultForeground { get; internal set; }
    public Rgb DefaultBackground { get; internal set; }

    /// <summary>The cursor color the program set (OSC 12), or null for the renderer's own.</summary>
    public Rgb? CursorColor { get; internal set; }

    /// <summary>The cursor when it is visible in the viewport, otherwise null.</summary>
    public SnapshotCursor? Cursor { get; internal set; }

    public Rgb[] Palette { get; } = new Rgb[256];

    /// <summary>Increases every time the snapshot changes.</summary>
    public long Version { get; internal set; }

    public SnapshotRow this[int y] => RowData[y];

    internal bool EnsureSize(int cols, int rows)
    {
        if (cols == Cols && rows == Rows) return false;
        Cols = cols;
        Rows = rows;
        RowData = new SnapshotRow[rows];
        for (var y = 0; y < rows; y++) RowData[y] = new SnapshotRow(cols);
        return true;
    }

    /// <summary>A row as plain text: empty cells as spaces, spacer cells skipped, trailing spaces trimmed.</summary>
    public string RowText(int y)
    {
        var row = RowData[y];
        var builder = new StringBuilder(Cols);
        for (var x = 0; x < Cols; x++)
        {
            var cell = row.Cells[x];
            if (cell.Width is CellWidth.SpacerTail or CellWidth.SpacerHead) continue;
            if (cell.TextLength == 0) builder.Append(' ');
            else builder.Append(row.TextOf(x));
        }
        return builder.ToString().TrimEnd(' ');
    }
}
