using System.Text;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

public class TerminalEngineTests
{
    private static void Write(TerminalEngine engine, string text) => engine.Feed(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void FormatsLikeTheUpstreamFormatterExample()
    {
        // example/c-vt-formatter/src/main.c in libghostty-vt 1.0.2.
        using var engine = new TerminalEngine(80, 24);
        string[] commands =
        [
            "Line 1: Hello World!\r\n",
            "Line 2: \u001b[1mBold\u001b[0m and \u001b[4mUnderline\u001b[0m\r\n",
            "Line 3: placeholder\r\n",
            "\u001b[3;1H",
            "\u001b[2K",
            "Line 3: Overwritten!\r\n",
            "\u001b[5;10H",
            "Placed at (5,10)",
            "\u001b[1;72H",
            "RIGHT->",
        ];
        foreach (var command in commands) Write(engine, command);

        var expected = string.Join("\n",
            "Line 1: Hello World!                                                   RIGHT->",
            "Line 2: Bold and Underline",
            "Line 3: Overwritten!",
            "",
            "         Placed at (5,10)");
        Assert.Equal(expected, engine.ReadAllText());
    }

    [Fact]
    public void KeepsWideKoreanCharacters()
    {
        using var engine = new TerminalEngine(20, 3);
        Write(engine, "hi 한글 입력\r\nline2");
        Assert.Equal("hi 한글 입력\nline2", engine.ReadViewportText());
    }

    [Fact]
    public void ViewportShowsOnlyTheVisibleRowsWhileScrollbackKeepsTheRest()
    {
        using var engine = new TerminalEngine(20, 3);
        for (var i = 1; i <= 10; i++) Write(engine, $"row {i}\r\n");
        Write(engine, "prompt>");

        Assert.Equal("row 9\nrow 10\nprompt>", engine.ReadViewportText());
        Assert.True(engine.ScrollbackRows >= 8, $"scrollback rows: {engine.ScrollbackRows}");
        var all = engine.ReadAllText();
        Assert.StartsWith("row 1\nrow 2\n", all);
        Assert.EndsWith("row 10\nprompt>", all);
    }

    [Fact]
    public void ScrollingTheViewportShowsHistory()
    {
        using var engine = new TerminalEngine(20, 3);
        for (var i = 1; i <= 10; i++) Write(engine, $"row {i}\r\n");
        engine.ScrollViewportBy(-3);
        Assert.Equal("row 6\nrow 7\nrow 8", engine.ReadViewportText());
        engine.ScrollViewportToBottom();
        Assert.Equal("row 9\nrow 10", engine.ReadViewportText());
    }

    [Fact]
    public void AnswersDeviceAttributeQueriesThroughTheReplyEvent()
    {
        // ConPTY asks the terminal for its primary device attributes (ESC [ c) when a session starts.
        using var engine = new TerminalEngine(80, 24);
        var replies = new List<byte[]>();
        engine.ReplyToPty += replies.Add;
        Write(engine, "\u001b[c");
        var reply = Encoding.ASCII.GetString(Assert.Single(replies));
        Assert.StartsWith("\u001b[?", reply);
        Assert.EndsWith("c", reply);
    }

    [Fact]
    public void AnswersCursorPositionReports()
    {
        using var engine = new TerminalEngine(80, 24);
        var replies = new List<byte[]>();
        engine.ReplyToPty += replies.Add;
        Write(engine, "abc\r\nde\u001b[6n");
        Assert.Equal("\u001b[2;3R", Encoding.ASCII.GetString(Assert.Single(replies)));
    }

    [Fact]
    public void ReportsTitleAndWorkingDirectoryChanges()
    {
        using var engine = new TerminalEngine(80, 24);
        var titles = 0;
        var directories = 0;
        engine.TitleChanged += () => titles++;
        engine.WorkingDirectoryChanged += () => directories++;

        Write(engine, "\u001b]0;prod-api-1\u0007");
        Write(engine, "\u001b]7;file://host/C:/Users/me/Projects\u001b\\");

        Assert.Equal(1, titles);
        Assert.Equal("prod-api-1", engine.Title);
        Assert.Equal(1, directories);
        Assert.Equal("file://host/C:/Users/me/Projects", engine.WorkingDirectoryUri);
    }

    [Fact]
    public void ResizeChangesTheGrid()
    {
        using var engine = new TerminalEngine(80, 24);
        engine.Resize(100, 30);
        Assert.Equal(((ushort)100, (ushort)30), engine.Size);
    }
}
