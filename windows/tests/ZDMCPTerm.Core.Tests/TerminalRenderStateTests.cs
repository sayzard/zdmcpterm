using System.Text;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

public class TerminalRenderStateTests
{
    private static void Write(TerminalEngine engine, string text) => engine.Feed(Encoding.UTF8.GetBytes(text));

    private static TerminalSnapshot Capture(TerminalEngine engine)
    {
        using var renderState = new TerminalRenderState(engine);
        var snapshot = new TerminalSnapshot();
        Assert.True(renderState.Capture(snapshot));
        return snapshot;
    }

    [Fact]
    public void CopiesTheUpstreamRenderExample()
    {
        // example/c-vt-render/src/main.c in libghostty-vt 1.0.2.
        using var engine = new TerminalEngine(40, 5);
        Write(engine, "Hello, \u001b[1;32mworld\u001b[0m!\r\n");
        Write(engine, "\u001b[4munderlined\u001b[0m text\r\n");
        Write(engine, "\u001b[38;2;255;128;0morange\u001b[0m\r\n");

        var snapshot = Capture(engine);

        Assert.Equal((40, 5), (snapshot.Cols, snapshot.Rows));
        Assert.Equal("Hello, world!", snapshot.RowText(0));
        Assert.Equal("underlined text", snapshot.RowText(1));
        Assert.Equal("orange", snapshot.RowText(2));
        Assert.Equal("", snapshot.RowText(3));

        var hello = snapshot[0].Cells[0];
        Assert.False(hello.HasForeground);
        Assert.Equal(CellStyle.None, hello.Style);

        var world = snapshot[0].Cells[7];
        Assert.Equal("w", snapshot[0].TextOf(7).ToString());
        Assert.True(world.HasForeground);
        Assert.Equal(snapshot.Palette[2], world.Foreground);
        Assert.Equal(CellStyle.Bold, world.Style);
        Assert.Equal(CellStyle.None, snapshot[0].Cells[12].Style); // "!"

        Assert.Equal(1, snapshot[1].Cells[0].Underline);
        Assert.Equal(1, snapshot[1].Cells[9].Underline);
        Assert.Equal(0, snapshot[1].Cells[11].Underline); // "text"

        Assert.Equal(new Rgb(255, 128, 0), snapshot[2].Cells[0].Foreground);

        var cursor = Assert.NotNull(snapshot.Cursor);
        Assert.Equal((0, 3), (cursor.X, cursor.Y));
        Assert.NotEqual(snapshot.DefaultForeground, snapshot.DefaultBackground);
    }

    [Fact]
    public void KoreanCellsAreWideWithSpacerTails()
    {
        using var engine = new TerminalEngine(10, 2);
        Write(engine, "a한글b");
        var snapshot = Capture(engine);

        var row = snapshot[0];
        Assert.Equal(CellWidth.Narrow, row.Cells[0].Width);
        Assert.Equal(CellWidth.Wide, row.Cells[1].Width);
        Assert.Equal("한", row.TextOf(1).ToString());
        Assert.Equal(CellWidth.SpacerTail, row.Cells[2].Width);
        Assert.Equal(0, row.Cells[2].TextLength);
        Assert.Equal(CellWidth.Wide, row.Cells[3].Width);
        Assert.Equal("글", row.TextOf(3).ToString());
        Assert.Equal(CellWidth.SpacerTail, row.Cells[4].Width);
        Assert.Equal("b", row.TextOf(5).ToString());
        Assert.Equal("a한글b", snapshot.RowText(0));
        var cursor = Assert.NotNull(snapshot.Cursor);
        Assert.Equal((6, 0), (cursor.X, cursor.Y));
    }

    [Fact]
    public void KeepsBackgroundsAndInverse()
    {
        using var engine = new TerminalEngine(10, 2);
        Write(engine, "\u001b[41mR\u001b[0m\u001b[7mI\u001b[0m\u001b[48;2;1;2;3mT\u001b[0m");
        var snapshot = Capture(engine);

        var row = snapshot[0];
        Assert.True(row.Cells[0].HasBackground);
        Assert.Equal(snapshot.Palette[1], row.Cells[0].Background);
        Assert.Equal(CellStyle.Inverse, row.Cells[1].Style);
        Assert.Equal(new Rgb(1, 2, 3), row.Cells[2].Background);
        Assert.False(row.Cells[3].HasBackground);
    }

    [Fact]
    public void ReportsNoChangeUntilTheScreenChanges()
    {
        using var engine = new TerminalEngine(20, 3);
        using var renderState = new TerminalRenderState(engine);
        var snapshot = new TerminalSnapshot();
        Write(engine, "one");
        Assert.True(renderState.Capture(snapshot));
        var version = snapshot.Version;

        Assert.False(renderState.Capture(snapshot));
        Assert.Equal(version, snapshot.Version);

        Write(engine, "\r\ntwo");
        Assert.True(renderState.Capture(snapshot));
        Assert.Equal("one", snapshot.RowText(0));
        Assert.Equal("two", snapshot.RowText(1));
        Assert.True(snapshot.Version > version);
        // Only the changed row moves to the new version, so a renderer can redraw just that row.
        Assert.Equal(snapshot.Version, snapshot[1].Version);
        Assert.Equal(version, snapshot[2].Version);
    }

    [Fact]
    public void FollowsAResize()
    {
        using var engine = new TerminalEngine(20, 3);
        using var renderState = new TerminalRenderState(engine);
        var snapshot = new TerminalSnapshot();
        Write(engine, "before");
        renderState.Capture(snapshot);

        engine.Resize(30, 5);
        Assert.True(renderState.Capture(snapshot));
        Assert.Equal((30, 5), (snapshot.Cols, snapshot.Rows));
        Assert.Equal("before", snapshot.RowText(0));
    }

    [Fact]
    public void FollowsTheCursorWhenNoRowChanges()
    {
        // PSReadLine echoes a key as ?25l, the text, a cursor move and ?25h; the frame may land in between.
        using var engine = new TerminalEngine(20, 3);
        using var renderState = new TerminalRenderState(engine);
        var snapshot = new TerminalSnapshot();
        Write(engine, "abc");
        Assert.True(renderState.Capture(snapshot));

        Write(engine, "\u001b[?25l");
        Assert.True(renderState.Capture(snapshot));
        Assert.Null(snapshot.Cursor);

        Write(engine, "\u001b[?25h");
        Assert.True(renderState.Capture(snapshot));
        Assert.Equal((3, 0), (Assert.NotNull(snapshot.Cursor).X, snapshot.Cursor.Value.Y));

        Write(engine, "\u001b[2;2H");
        Assert.True(renderState.Capture(snapshot));
        Assert.Equal((1, 1), (Assert.NotNull(snapshot.Cursor).X, snapshot.Cursor.Value.Y));
        Assert.False(renderState.Capture(snapshot));
    }

    [Fact]
    public void HidesTheCursorWhenTheProgramDoes()
    {
        using var engine = new TerminalEngine(20, 3);
        Write(engine, "\u001b[?25l");
        Assert.Null(Capture(engine).Cursor);
    }
}
