using System.Text;
using ZDMCPTerm.Core.MCP;

namespace ZDMCPTerm.Core.Tests;

/// <summary>The request reader's limits and parsing, at the exact boundaries the fixture only samples.</summary>
public sealed class MCPHTTPRequestReaderTests
{
    private static MCPHTTPReadResult Read(string text) => MCPHTTPRequestReader.Read(Encoding.UTF8.GetBytes(text));

    private static MCPHTTPReadResult Read(byte[] bytes) => MCPHTTPRequestReader.Read(bytes);

    private static string Status(string text) => Read(text).Status.ToString();

    /// <summary>A header block (without its blank line) of exactly <paramref name="length"/> bytes.</summary>
    private static string Header(int length, string start = "GET /health HTTP/1.1\r\nX-Pad: ") => start + new string('a', length - start.Length);

    [Theory]
    [InlineData(MCPHTTPRequestReader.MaxHeaderBytes, nameof(MCPHTTPReadStatus.Complete))]
    [InlineData(MCPHTTPRequestReader.MaxHeaderBytes + 1, nameof(MCPHTTPReadStatus.Malformed))]
    public void LimitsTheHeader(int length, string status) => Assert.Equal(status, Status(Header(length) + "\r\n\r\n"));

    [Theory]
    [InlineData(MCPHTTPRequestReader.MaxHeaderBytes, nameof(MCPHTTPReadStatus.Incomplete))]
    [InlineData(MCPHTTPRequestReader.MaxHeaderBytes + 1, nameof(MCPHTTPReadStatus.Malformed))]
    public void WaitsForTheBlankLineOnlyUpToTheLimit(int length, string status) => Assert.Equal(status, Status(Header(length)));

    [Fact]
    public void RefusesMoreBytesThanAnyRequestMayHaveBeforeReadingThem()
    {
        var limit = MCPHTTPRequestReader.MaxBodyBytes + MCPHTTPRequestReader.MaxHeaderBytes;
        Assert.Equal(MCPHTTPReadStatus.Malformed, Read(new byte[limit]).Status);
        Assert.Equal(MCPHTTPReadStatus.TooLarge, Read(new byte[limit + 1]).Status);
    }

    [Theory]
    [InlineData("4194304", nameof(MCPHTTPReadStatus.Incomplete))]
    [InlineData("4194305", nameof(MCPHTTPReadStatus.Malformed))]
    [InlineData("0", nameof(MCPHTTPReadStatus.Complete))]
    [InlineData("-0", nameof(MCPHTTPReadStatus.Complete))]
    [InlineData("+0", nameof(MCPHTTPReadStatus.Complete))]
    [InlineData("-1", nameof(MCPHTTPReadStatus.Malformed))]
    [InlineData("", nameof(MCPHTTPReadStatus.Malformed))]
    [InlineData("1 0", nameof(MCPHTTPReadStatus.Malformed))]
    public void ChecksContentLength(string value, string status) =>
        Assert.Equal(status, Status($"POST /mcp HTTP/1.1\r\nContent-Length: {value}\r\n\r\n"));

    [Theory]
    [InlineData("5", 5L)]
    [InlineData("+5", 5L)]
    [InlineData("-5", -5L)]
    [InlineData("-0", 0L)]
    [InlineData("007", 7L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("9223372036854775808", null)]
    [InlineData("-9223372036854775809", null)]
    [InlineData("99999999999999999999", null)]
    [InlineData("", null)]
    [InlineData("+", null)]
    [InlineData("-", null)]
    [InlineData("+-5", null)]
    [InlineData(" 5", null)]
    [InlineData("5 ", null)]
    [InlineData("0x10", null)]
    [InlineData("1_000", null)]
    [InlineData("1e3", null)]
    [InlineData("٥", null)]
    [InlineData("５", null)]
    [InlineData("−5", null)]
    public void ReadsIntegersAsSwiftDoes(string text, long? expected)
    {
        var parsed = MCPHTTPRequestReader.TryParseSwiftInt(text, out var value);
        Assert.Equal(expected is not null, parsed);
        if (expected is not null) Assert.Equal(expected.Value, value);
    }

    [Fact]
    public void TakesTheBodyAndIgnoresWhatFollows()
    {
        var result = Read("POST /mcp HTTP/1.1\r\nContent-Length: 3\r\n\r\nabcdef");
        Assert.Equal(MCPHTTPReadStatus.Complete, result.Status);
        Assert.Equal("abc"u8.ToArray(), result.Request!.Body);
        Assert.Equal(MCPHTTPReadStatus.Incomplete, Read("POST /mcp HTTP/1.1\r\nContent-Length: 3\r\n\r\nab").Status);
        Assert.Empty(Read("POST /mcp HTTP/1.1\r\n\r\nabc").Request!.Body);
    }

    [Fact]
    public void ReadsTheRequestLineAndHeadersAsMacOSDoes()
    {
        var request = Read("get  /mcp?x=1\r\nHOST : a\r\nX-Tab:\tb\u00A0\r\nX-Combining:\u0301c\r\nNoColon\r\nhost: last\r\nX-Inner:  a : b \r\n\r\n").Request!;

        Assert.Equal("GET", request.Method);
        Assert.Equal("/mcp?x=1", request.Path);
        Assert.Equal("last", request.Headers["host"]);
        Assert.Equal("b", request.Headers["x-tab"]);
        Assert.Equal("a : b", request.Headers["x-inner"]);
        // ":" and a combining mark are one character, so that line has no colon.
        Assert.False(request.Headers.ContainsKey("x-combining"));
        Assert.Equal(3, request.Headers.Count);
    }

    [Theory]
    [InlineData("GET\r\n\r\n")]
    [InlineData(" GET \r\n\r\n")]
    [InlineData("\r\n\r\n")]
    [InlineData("GET\u0301 \u0301/x\r\n\r\n")]
    public void NeedsAMethodAndAPath(string text) => Assert.Equal(MCPHTTPReadStatus.Malformed, Read(text).Status);

    [Fact]
    public void SkipsOneByteOrderMarkAndRefusesBytesThatAreNotUtf8()
    {
        Assert.Equal("GET", Read("\uFEFFGET /health HTTP/1.1\r\n\r\n").Request!.Method);
        Assert.Equal("\uFEFFGET", Read("\uFEFF\uFEFFGET /health HTTP/1.1\r\n\r\n").Request!.Method);

        byte[] Request(params byte[] inHeader) =>
            [.. "GET /health HTTP/1.1\r\nX-Bad: "u8, .. inHeader, .. "\r\n\r\n"u8];
        Assert.Equal(MCPHTTPReadStatus.Malformed, Read(Request(0xFF)).Status);
        Assert.Equal(MCPHTTPReadStatus.Malformed, Read(Request(0xC0, 0xAF)).Status); // overlong "/"
        Assert.Equal(MCPHTTPReadStatus.Malformed, Read(Request(0xED, 0xA0, 0x80)).Status); // a surrogate
        Assert.Equal(MCPHTTPReadStatus.Complete, Read(Request(0xEA, 0xB0, 0x80)).Status); // 가
        // The body is not decoded here.
        Assert.Equal(MCPHTTPReadStatus.Complete, Read([.. "POST /mcp HTTP/1.1\r\nContent-Length: 1\r\n\r\n"u8, 0xFF]).Status);
    }
}
