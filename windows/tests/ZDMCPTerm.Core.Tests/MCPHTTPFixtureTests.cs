using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The HTTP server's answers against macOS: <c>Tests/Fixtures/mcp/http-macos.json</c> holds raw requests the Swift
/// server answered (<c>MCPHTTPFixtureTests.swift</c>) over <c>workspace-macos.json</c>, in English. The same bytes go
/// to this server in the same order, once whole and once in three writes, and each answer must match: the head
/// exactly (session ids masked), a JSON body as JSON, any other body exactly.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed partial class MCPHTTPFixtureTests
{
    private const string Forbidden = """{"error":"Forbidden: non-loopback Host or Origin header rejected."}""";

    /// <summary>
    /// Origins macOS accepts and this server refuses, each listed in docs/WINDOWS_PORT.ko.md: Foundation
    /// percent-decodes and IDNA-maps the host, the strict check here does not.
    /// </summary>
    private static readonly HashSet<string> RefusedOrigins = ["http://%6Cocalhost", "http://loc%41lhost", "http://ｌocalhost"];

    [GeneratedRegex("Mcp-Session-Id: [0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}")]
    private static partial Regex NewSessionId();

    [GeneratedRegex("\r\nOrigin: ([^\r]*)\r\n")]
    private static partial Regex OriginHeader();

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AnswersAsTheMacOSServerDoes(int writes)
    {
        var previous = L10n.Language;
        L10n.SetLanguage(AppLanguage.English);
        using var temp = new TempDirectory();
        try
        {
            var storePath = temp.NewStorePath();
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            File.Copy(Path.Combine(TestFiles.WorkspaceFixtures, "workspace-macos.json"), storePath);
            var store = new WorkspaceStore(storePath, seedDefaultsIfEmpty: false);
            var router = new MCPToolRouter(store, new EchoSessionManager(), new MCPApprovalManager(), new SpecialKeyStore());
            using var server = new MCPHTTPServer(router, "fixture-token", requireAuthToken: true);
            server.Start(0);
            var port = server.BoundPort;
            Assert.NotEqual(0, port);

            using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.McpFixtures, "http-macos.json")));
            var steps = fixture.RootElement.GetProperty("steps").EnumerateArray().ToList();
            Assert.Equal(139, steps.Count);
            var mismatches = new List<string>();
            var refused = 0;
            foreach (var step in steps)
            {
                if (step.TryGetProperty("auth", out var auth))
                {
                    server.UpdateAuth(auth.GetProperty("token").GetString()!, auth.GetProperty("require").GetBoolean());
                    continue;
                }
                var request = step.TryGetProperty("request", out var text)
                    ? Encoding.UTF8.GetBytes(text.GetString()!.Replace("{PORT}", port.ToString(), StringComparison.Ordinal))
                    : Convert.FromBase64String(step.GetProperty("requestBase64").GetString()!);
                var received = await HTTPWire.ExchangeAsync(port, request, writes,
                    shutdownWrite: step.TryGetProperty("shutdownWrite", out var shut) && shut.GetBoolean(),
                    stream: step.TryGetProperty("stream", out var stream) && stream.GetBoolean());

                var answer = Encoding.UTF8.GetString(received);
                var split = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var head = NewSessionId().Replace(split < 0 ? answer : answer[..split], "Mcp-Session-Id: <SESSION>");
                var body = split < 0 ? "" : answer[(split + 4)..];
                var expected = step.GetProperty("response");
                var describe = $"{Shown(request)}\n  expected {expected.GetRawText()}\n  got      {Shown(received)}";

                var origin = OriginHeader().Match(Encoding.UTF8.GetString(request));
                if (origin.Success && RefusedOrigins.Contains(origin.Groups[1].Value))
                {
                    refused++;
                    if (!head.StartsWith("HTTP/1.1 403 Forbidden\r\n", StringComparison.Ordinal) || body != Forbidden) mismatches.Add(describe);
                    continue;
                }
                if (head != expected.GetProperty("head").GetString())
                {
                    mismatches.Add(describe);
                }
                else if (expected.TryGetProperty("json", out var json))
                {
                    if (!JsonNode.DeepEquals(JsonNode.Parse(json.GetRawText()), TryParse(body))) mismatches.Add(describe);
                }
                else if (body != expected.GetProperty("body").GetString())
                {
                    mismatches.Add(describe);
                }
            }
            Assert.Equal(RefusedOrigins.Count, refused);
            Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
        }
        finally
        {
            L10n.SetLanguage(previous);
        }
    }

    private static JsonNode? TryParse(string body)
    {
        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Shown(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        return JsonSerializer.Serialize(text.Length > 300 ? text[..300] + "…" : text);
    }
}

/// <summary>Raw HTTP over a TCP socket, so the bytes on the wire are exactly the test's.</summary>
internal static class HTTPWire
{
    /// <summary>
    /// Sends <paramref name="request"/> in <paramref name="writes"/> pieces, then reads until the server closes (or,
    /// for a <paramref name="stream"/>, until its first event has arrived).
    /// </summary>
    public static async Task<byte[]> ExchangeAsync(int port, byte[] request, int writes = 1, bool shutdownWrite = false, bool stream = false)
    {
        using var socket = await ConnectAsync(port);
        await SendAsync(socket, request, writes);
        if (shutdownWrite) socket.Shutdown(SocketShutdown.Send);
        return await ReceiveAsync(socket, stream);
    }

    public static async Task<Socket> ConnectAsync(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        return socket;
    }

    public static async Task SendAsync(Socket socket, byte[] request, int writes = 1)
    {
        var offset = 0;
        for (var piece = 1; piece <= writes; piece++)
        {
            var end = request.Length * piece / writes;
            if (end > offset) await socket.SendAsync(request.AsMemory(offset, end - offset), SocketFlags.None);
            offset = end;
            if (piece < writes) await Task.Delay(15, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>What arrives before the server closes, within 10 seconds; a stream stops once its first event is in.</summary>
    public static async Task<byte[]> ReceiveAsync(Socket socket, bool stream = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var received = new List<byte>();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            int count;
            try
            {
                count = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
            }
            catch (SocketException)
            {
                break;
            }
            if (count == 0) break;
            received.AddRange(buffer.AsSpan(0, count));
            if (stream && Encoding.UTF8.GetString([.. received]) is var text && text.Contains("\r\n\r\n", StringComparison.Ordinal)
                && text.EndsWith("\n\n", StringComparison.Ordinal))
            {
                break;
            }
        }
        return [.. received];
    }

    /// <summary>The status line of an answer.</summary>
    public static string Status(byte[] answer)
    {
        var text = Encoding.UTF8.GetString(answer);
        var end = text.IndexOf("\r\n", StringComparison.Ordinal);
        return end < 0 ? text : text[..end];
    }

    /// <summary>The body of an answer (after the blank line).</summary>
    public static string Body(byte[] answer)
    {
        var text = Encoding.UTF8.GetString(answer);
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return split < 0 ? "" : text[(split + 4)..];
    }

    public static byte[] Post(int port, string body, string? token = "fixture-token", string? extraHeaders = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n"
            + (token is null ? "" : $"Authorization: Bearer {token}\r\n")
            + (extraHeaders ?? "")
            + $"Content-Length: {bytes.Length}\r\n\r\n";
        return [.. Encoding.UTF8.GetBytes(head), .. bytes];
    }
}
