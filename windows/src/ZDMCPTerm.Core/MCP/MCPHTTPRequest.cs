using System.Text;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.MCP;

/// <summary>An HTTP/1.1 request as the server reads it: header names lower-cased, the last of a repeated header kept.</summary>
internal sealed record MCPHTTPRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

internal enum MCPHTTPReadStatus
{
    /// <summary>More bytes may complete the request.</summary>
    Incomplete,

    /// <summary>Answered with 400 "Malformed HTTP request".</summary>
    Malformed,

    /// <summary>Answered with 413 "Request too large".</summary>
    TooLarge,

    Complete,
}

internal readonly record struct MCPHTTPReadResult(MCPHTTPReadStatus Status, MCPHTTPRequest? Request = null);

/// <summary>
/// Reads a request from the bytes received so far, as the macOS server's parser does (pinned by
/// <c>Tests/Fixtures/mcp/http-macos.json</c>). The server calls it again after every read.
/// </summary>
internal static class MCPHTTPRequestReader
{
    public const int MaxBodyBytes = 4 * 1024 * 1024;
    public const int MaxHeaderBytes = 16 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <remarks>
    /// In the macOS order: more than <see cref="MaxBodyBytes"/> + <see cref="MaxHeaderBytes"/> bytes is too large;
    /// no blank line yet is malformed past <see cref="MaxHeaderBytes"/> bytes, else incomplete; a header longer than
    /// that, or not UTF-8 (after one leading byte order mark), is malformed. The request line needs a method and a
    /// path (the version may be missing). A header line without a colon is skipped; name and value are trimmed of
    /// spaces and tabs. <c>Content-Length</c> is read as Swift's <c>Int(_:)</c> reads it (optional sign, ASCII
    /// digits) and must be 0 to <see cref="MaxBodyBytes"/>. Bytes past the body are ignored.
    /// </remarks>
    public static MCPHTTPReadResult Read(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxBodyBytes + MaxHeaderBytes) return new(MCPHTTPReadStatus.TooLarge);

        var headerEnd = data.IndexOf("\r\n\r\n"u8);
        if (headerEnd < 0) return new(data.Length > MaxHeaderBytes ? MCPHTTPReadStatus.Malformed : MCPHTTPReadStatus.Incomplete);
        if (headerEnd > MaxHeaderBytes) return new(MCPHTTPReadStatus.Malformed);

        var headerBytes = data[..headerEnd];
        if (headerBytes.StartsWith("\uFEFF"u8)) headerBytes = headerBytes[3..];
        string headerText;
        try
        {
            headerText = StrictUtf8.GetString(headerBytes);
        }
        catch (DecoderFallbackException)
        {
            return new(MCPHTTPReadStatus.Malformed);
        }

        var lines = headerText.Split("\r\n");
        var requestLine = SwiftText.Split(lines[0], ' ');
        if (requestLine.Count < 2) return new(MCPHTTPReadStatus.Malformed);

        var headers = new Dictionary<string, string>(SwiftText.Canonical);
        foreach (var line in lines.Skip(1))
        {
            var colon = SwiftText.FirstIndexOf(line, ':');
            if (colon < 0) continue;
            headers[SwiftText.Lower(SwiftText.TrimWhitespaces(line[..colon]))] = SwiftText.TrimWhitespaces(line[(colon + 1)..]);
        }

        var contentLength = 0L;
        if (headers.TryGetValue("content-length", out var rawLength))
        {
            if (!TryParseSwiftInt(rawLength, out contentLength) || contentLength is < 0 or > MaxBodyBytes)
            {
                return new(MCPHTTPReadStatus.Malformed);
            }
        }

        var bodyStart = headerEnd + 4;
        if (data.Length - bodyStart < contentLength) return new(MCPHTTPReadStatus.Incomplete);
        var body = data.Slice(bodyStart, (int)contentLength).ToArray();
        // Swift's uppercased() maps "ﬆ" to "ST"; this simple mapping leaves it (docs/WINDOWS_PORT.ko.md).
        return new(MCPHTTPReadStatus.Complete,
            new MCPHTTPRequest(requestLine[0].ToUpperInvariant(), requestLine[1], headers, body));
    }

    /// <summary>Swift's <c>Int(_:)</c>: an optional <c>+</c> or <c>-</c>, then one or more ASCII digits, within 64 bits.</summary>
    internal static bool TryParseSwiftInt(string text, out long value)
    {
        value = 0;
        var digits = text.Length > 0 && text[0] is '+' or '-' ? text.AsSpan(1) : text.AsSpan();
        if (digits.Length == 0 || digits.ContainsAnyExceptInRange('0', '9')) return false;
        var magnitude = 0UL;
        foreach (var digit in digits)
        {
            if (magnitude > (ulong.MaxValue - 9) / 10) return false;
            magnitude = magnitude * 10 + (ulong)(digit - '0');
        }
        if (text[0] == '-')
        {
            if (magnitude > (ulong)long.MaxValue + 1) return false;
            value = magnitude == (ulong)long.MaxValue + 1 ? long.MinValue : -(long)magnitude;
            return true;
        }
        if (magnitude > long.MaxValue) return false;
        value = (long)magnitude;
        return true;
    }
}
