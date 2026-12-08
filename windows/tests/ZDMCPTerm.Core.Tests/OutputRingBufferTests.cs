using System.Text;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/OutputRingBufferTests.swift</c>, with the cases the C# API adds.</summary>
public sealed class OutputRingBufferTests
{
    [Fact]
    public void StripsANSIEscapesAndNormalizesLineEndings()
    {
        const string raw = "\e[32mHello\e[0m \e]0;WindowTitle\aWorld\r\nLine2\e[1;31m!\e[0m\r\n";
        Assert.Equal("Hello World\nLine2!\n", ANSIStripper.Strip(raw));
    }

    [Fact]
    public void MonotonicSequenceReadsAndTruncation()
    {
        var buffer = new OutputRingBuffer(maxBytes: 4096);
        var seq1 = buffer.Append("first\n"u8);
        var seq2 = buffer.Append("second\n"u8);
        Assert.True(seq2 > seq1);

        var delta = buffer.Read(sinceSeq: seq1);
        Assert.Equal("second\n", delta.Text);
        Assert.Equal(seq2, delta.NextSeq);
        Assert.False(delta.Truncated);

        // Overflow the ring buffer.
        var filler = Enumerable.Repeat((byte)'A', 2048).ToArray();
        buffer.Append(filler);
        buffer.Append(filler);
        buffer.Append(filler);

        Assert.True(buffer.Read(sinceSeq: seq1).Truncated);
    }

    // Windows port.

    [Fact]
    public void KeepsACopyOfWhatItIsGiven()
    {
        var buffer = new OutputRingBuffer();
        var data = "abc"u8.ToArray();
        buffer.Append(data);
        data[0] = (byte)'X';
        Assert.Equal("abc", buffer.Read().Text);
        Assert.Equal(buffer.LatestSeq, buffer.Append([]));
    }

    [Fact]
    public void KeepsTheEndOfAChunkLargerThanTheBuffer()
    {
        var buffer = new OutputRingBuffer(maxBytes: 4096);
        buffer.Append([.. Enumerable.Repeat((byte)'a', 904), .. Enumerable.Repeat((byte)'b', 4096)]);
        Assert.Equal(new string('b', 4096), buffer.Read().Text);
    }

    [Fact]
    public void ClearDropsOutputButKeepsCounting()
    {
        var clock = new ManualTimeProvider();
        var buffer = new OutputRingBuffer(time: clock);
        Assert.Equal(DateTimeOffset.MinValue, buffer.LastActivityDate);
        buffer.Append("one\n"u8);
        Assert.Equal(clock.GetUtcNow(), buffer.LastActivityDate);

        buffer.Clear();
        Assert.Equal(new OutputReadResult("", 1, false), buffer.Read());
        Assert.Equal(2UL, buffer.Append("two\n"u8));
        Assert.Equal(new OutputReadResult("two\n", 2, false), buffer.Read());
        // The client last saw nothing after the clear, so nothing it missed is gone.
        Assert.False(buffer.Read(sinceSeq: 1).Truncated);
        Assert.Equal(new OutputReadResult("", 2, false), buffer.Read(sinceSeq: ulong.MaxValue));
    }

    [Fact]
    public void ReturnsTheLastLines()
    {
        var buffer = new OutputRingBuffer();
        buffer.Append(Encoding.UTF8.GetBytes("a\r\nb\n\e[1mc\e[0m\n"));
        Assert.Equal("c\n", buffer.TailLines(2));
        Assert.Equal("b\nc\n", buffer.TailLines(3));
        Assert.Equal("a\nb\nc\n", buffer.TailLines(10));
        Assert.Equal("", buffer.TailLines(0));
    }
}
