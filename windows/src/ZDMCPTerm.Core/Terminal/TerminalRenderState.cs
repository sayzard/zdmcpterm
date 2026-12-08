using System.Text;
using ZDMCPTerm.Core.Native;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// Copies a <see cref="TerminalEngine"/>'s screen into a <see cref="TerminalSnapshot"/> through a
/// libghostty-vt render state. The terminal's lock is held only while the render state takes the
/// terminal's changes (<c>begin_update</c>); finishing the update and copying the cells read only the
/// render state, which belongs to this object.
/// </summary>
/// <remarks>Not thread-safe: use one instance from one thread (the UI thread).</remarks>
public sealed unsafe class TerminalRenderState : IDisposable
{
    private const int MaxCodepointsPerCell = 16;

    private readonly TerminalEngine _engine;
    private nint _state;
    private nint _rows;
    private nint _cells;
    private bool _disposed;

    public TerminalRenderState(TerminalEngine engine)
    {
        _engine = engine;
        Check(GhosttyVt.RenderStateNew(null, out _state), "ghostty_render_state_new");
        Check(GhosttyVt.RowIteratorNew(null, out _rows), "ghostty_render_state_row_iterator_new");
        Check(GhosttyVt.RowCellsNew(null, out _cells), "ghostty_render_state_row_cells_new");
    }

    /// <summary>
    /// Brings <paramref name="snapshot"/> up to date. Returns false when nothing changed since the last
    /// capture into it, in which case it is left as it was.
    /// </summary>
    public bool Capture(TerminalSnapshot snapshot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _engine.BeginRenderUpdate(_state);
        Check(GhosttyVt.RenderStateEndUpdate(_state), "ghostty_render_state_end_update");

        int dirty;
        Check(GhosttyVt.RenderStateGet(_state, GhosttyVt.RenderDataDirty, &dirty), "render dirty");
        ushort cols = 0, rows = 0;
        Check(GhosttyVt.RenderStateGet(_state, GhosttyVt.RenderDataCols, &cols), "render cols");
        Check(GhosttyVt.RenderStateGet(_state, GhosttyVt.RenderDataRows, &rows), "render rows");
        var resized = snapshot.EnsureSize(cols, rows);
        // The cursor is not part of the dirty state: it can move, hide or show with no row changing.
        var cursor = ReadCursor();
        if (dirty == GhosttyVt.DirtyFalse && !resized && snapshot.Version > 0)
        {
            if (cursor == snapshot.Cursor) return false;
            snapshot.Cursor = cursor;
            Check(GhosttyVt.RenderStateClean(_state), "ghostty_render_state_clean");
            snapshot.Version++;
            return true;
        }

        ReadColors(snapshot);
        snapshot.Cursor = cursor;

        var iterator = _rows;
        Check(GhosttyVt.RenderStateGet(_state, GhosttyVt.RenderDataRowIterator, &iterator), "render row iterator");
        var everyRow = resized || dirty == GhosttyVt.DirtyFull || snapshot.Version == 0;
        var version = snapshot.Version + 1;
        if (everyRow)
        {
            for (var y = 0; y < rows && GhosttyVt.RowIteratorNext(_rows); y++) ReadRow(snapshot.RowData[y], version);
        }
        else
        {
            while (GhosttyVt.RowIteratorNextDirty(_rows, out var y))
            {
                if (y < rows) ReadRow(snapshot.RowData[y], version);
            }
        }

        Check(GhosttyVt.RenderStateClean(_state), "ghostty_render_state_clean");
        snapshot.Version = version;
        return true;
    }

    private void ReadColors(TerminalSnapshot snapshot)
    {
        var colors = new GhosttyVt.RenderStateColors { Size = (nuint)sizeof(GhosttyVt.RenderStateColors) };
        Check(GhosttyVt.RenderStateGet(_state, GhosttyVt.RenderDataColors, &colors), "render colors");
        snapshot.DefaultBackground = ToRgb(colors.Background);
        snapshot.DefaultForeground = ToRgb(colors.Foreground);
        snapshot.CursorColor = colors.CursorHasValue != 0 ? ToRgb(colors.Cursor) : null;
        for (var i = 0; i < 256; i++)
        {
            snapshot.Palette[i] = new Rgb(colors.Palette[i * 3], colors.Palette[i * 3 + 1], colors.Palette[i * 3 + 2]);
        }
    }

    private SnapshotCursor? ReadCursor()
    {
        var cursor = new GhosttyVt.RenderStateCursor { Size = (nuint)sizeof(GhosttyVt.RenderStateCursor) };
        Check(GhosttyVt.RenderStateGet(_state, GhosttyVt.RenderDataCursor, &cursor), "render cursor");
        return cursor.Visible != 0 && cursor.ViewportHasValue != 0
            ? new SnapshotCursor(cursor.ViewportX, cursor.ViewportY, (CursorShape)cursor.VisualStyle,
                cursor.Blinking != 0, cursor.WideTail != 0)
            : null;
    }

    private void ReadRow(SnapshotRow row, long version)
    {
        row.Version = version;
        var cellsHandle = _cells;
        Check(GhosttyVt.RowGet(_rows, GhosttyVt.RowDataCells, &cellsHandle), "row cells");

        var codepoints = stackalloc uint[MaxCodepointsPerCell];
        var textLength = 0;
        var x = 0;
        while (x < row.Cells.Length && GhosttyVt.RowCellsNext(_cells))
        {
            ref var cell = ref row.Cells[x];
            cell = default;

            ulong raw = 0;
            GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataRaw, &raw);
            int wide = 0;
            GhosttyVt.CellGet(raw, GhosttyVt.CellDataWide, &wide);
            cell.Width = (CellWidth)wide;

            uint graphemes = 0;
            GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataGraphemesLen, &graphemes);
            if (graphemes > 0)
            {
                var buffer = new GhosttyVt.CodepointBuffer { Ptr = codepoints, Cap = MaxCodepointsPerCell };
                GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataGraphemesBuf, &buffer);
                var count = (int)Math.Min(buffer.Len, (nuint)MaxCodepointsPerCell);
                cell.TextStart = textLength;
                for (var i = 0; i < count; i++) textLength = Append(row, textLength, codepoints[i]);
                cell.TextLength = textLength - cell.TextStart;
            }

            GhosttyVt.ColorRgb color;
            if (GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataFgColor, &color) == GhosttyVt.Success)
            {
                cell.Foreground = ToRgb(color);
                cell.HasForeground = true;
            }
            if (GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataBgColor, &color) == GhosttyVt.Success)
            {
                cell.Background = ToRgb(color);
                cell.HasBackground = true;
            }

            byte hasStyling = 0;
            GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataHasStyling, &hasStyling);
            if (hasStyling != 0)
            {
                GhosttyVt.Style style;
                if (GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataStyle, &style) == GhosttyVt.Success)
                {
                    cell.Style = (CellStyle)(style.Flags & 0xff);
                    cell.Underline = (byte)((style.Flags & GhosttyVt.StyleUnderlineMask) >> GhosttyVt.StyleUnderlineShift);
                }
            }

            byte selected = 0;
            GhosttyVt.RowCellsGet(_cells, GhosttyVt.CellsDataSelected, &selected);
            cell.Selected = selected != 0;
            x++;
        }
        // A row shorter than the snapshot (mid-resize) leaves the rest blank.
        for (; x < row.Cells.Length; x++) row.Cells[x] = default;
    }

    private static int Append(SnapshotRow row, int length, uint codepoint)
    {
        if (length + 2 > row.Text.Length)
        {
            var bigger = new char[row.Text.Length * 2];
            row.Text.AsSpan(0, length).CopyTo(bigger);
            row.Text = bigger;
        }
        if (!Rune.TryCreate(codepoint, out var rune)) rune = Rune.ReplacementChar;
        return length + rune.EncodeToUtf16(row.Text.AsSpan(length));
    }

    private static Rgb ToRgb(GhosttyVt.ColorRgb color) => new(color.R, color.G, color.B);

    private static void Check(int result, string what)
    {
        if (result != GhosttyVt.Success)
            throw new InvalidOperationException($"libghostty-vt {what} failed ({result})");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_cells != 0) GhosttyVt.RowCellsFree(_cells);
        if (_rows != 0) GhosttyVt.RowIteratorFree(_rows);
        if (_state != 0) GhosttyVt.RenderStateFree(_state);
        _cells = _rows = _state = 0;
    }
}
