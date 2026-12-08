using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Mcp;

/// <summary>
/// Port of the macOS <c>zdmcpterm-mcp</c>: a stdio ⇄ Streamable HTTP bridge to the running app for MCP clients that
/// start a command (such as Claude Desktop), and the Focus Context command for voice and AI tools.
/// </summary>
/// <remarks>
/// <code>
/// zdmcpterm-mcp [--url http://127.0.0.1:24580/mcp] [--token &lt;bearer-token&gt;]
/// zdmcpterm-mcp focus-context
/// </code>
/// The address and token come from the arguments, else <c>ZDMCPTERM_URL</c> and <c>ZDMCPTERM_TOKEN</c> (or the
/// <c>MCPTERM_</c> names), else <c>%LOCALAPPDATA%\zdmcpterm\mcp-auth.json</c>, read again for each request when no
/// token was given. Each line of standard input is one JSON-RPC message, sent as a POST; each answer is written as
/// one line. Both are UTF-8 bytes whatever the console code page, and nothing else goes to standard output.
/// </remarks>
internal static class StdioBridge
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<int> Main(string[] args)
    {
        var auth = LoadAuth();
        var url = Variable("ZDMCPTERM_URL") ?? Variable("MCPTERM_URL")
            ?? $"http://127.0.0.1:{(auth?.Port ?? MCPAuthConfig.DefaultPort).ToString(CultureInfo.InvariantCulture)}/mcp";
        var token = Variable("ZDMCPTERM_TOKEN") ?? Variable("MCPTERM_TOKEN") ?? auth?.Token;

        for (var index = 0; index < args.Length;)
        {
            if (args[index] == "--url" && index + 1 < args.Length)
            {
                url = args[index + 1];
                index += 2;
            }
            else if (args[index] == "--token" && index + 1 < args.Length)
            {
                token = args[index + 1];
                index += 2;
            }
            else
            {
                index += 1;
            }
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint))
        {
            WriteError($"zdmcpterm-mcp: invalid URL {url}");
            return 1;
        }

        using var output = Console.OpenStandardOutput();

        // `zdmcpterm-mcp focus-context`: a Focus Context protocol provider for voice and AI tools.
        if (args.Contains("focus-context"))
        {
            byte[]? request = null;
            if (Console.IsInputRedirected)
            {
                using var input = Console.OpenStandardInput();
                using var copy = new MemoryStream();
                await input.CopyToAsync(copy);
                request = copy.ToArray();
            }
            var response = await FocusContextProvider.RunAsync(request, endpoint, token ?? LoadAuth()?.Token);
            await output.WriteAsync(response);
            await output.FlushAsync();
            return 0;
        }

        using var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false };
        // As macOS: two minutes per request, so a long command or an approval can be waited for.
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        string? sessionId = null;

        using var standardInput = Console.OpenStandardInput();
        await foreach (var line in ReadLinesAsync(standardInput))
        {
            var trimmed = SwiftText.Trim(line);
            if (trimmed.Length == 0) continue;
            var body = Encoding.UTF8.GetBytes(trimmed);

            // The saved token is read again for each request unless one was given, so a new token is picked up.
            var activeToken = token ?? LoadAuth()?.Token;
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(activeToken)) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {activeToken}");
            if (sessionId is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);

            try
            {
                using var response = await client.SendAsync(request);
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var values) && values.FirstOrDefault() is { } id) sessionId = id;
                var data = await response.Content.ReadAsByteArrayAsync();
                if ((int)response.StatusCode == 202 || data.Length == 0) continue;
                if ((int)response.StatusCode == 401)
                {
                    await EmitErrorAsync(output, body, -32001, "zdmcpterm authentication failed (401). Check MCP token.");
                    continue;
                }
                string text;
                try
                {
                    text = SwiftText.Trim(StrictUtf8.GetString(data));
                }
                catch (DecoderFallbackException)
                {
                    continue;
                }
                // One message per line for stdio clients.
                if (text.Length > 0) await WriteLineAsync(output, text.Replace("\n", " ", StringComparison.Ordinal));
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
                                              or NotSupportedException or InvalidOperationException)
            {
                await EmitErrorAsync(output, body, -32000, $"Cannot reach running zdmcpterm at {url}: {error.Message}");
            }
        }
        return 0;
    }

    /// <summary>
    /// The lines of <paramref name="input"/>, split at <c>\n</c> (a last line without one too), decoded as UTF-8 with
    /// bad bytes replaced, as Swift's <c>readLine()</c> reads them.
    /// </summary>
    private static async IAsyncEnumerable<string> ReadLinesAsync(Stream input)
    {
        var buffer = new byte[64 * 1024];
        using var pending = new MemoryStream();
        int count;
        while ((count = await input.ReadAsync(buffer)) > 0)
        {
            var start = 0;
            int newline;
            while ((newline = Array.IndexOf(buffer, (byte)'\n', start, count - start)) >= 0)
            {
                pending.Write(buffer, start, newline - start);
                yield return Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length);
                pending.SetLength(0);
                start = newline + 1;
            }
            pending.Write(buffer, start, count - start);
        }
        if (pending.Length > 0) yield return Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length);
    }

    /// <summary>A JSON-RPC error answering <paramref name="rawRequest"/>; nothing for a notification or an unreadable request.</summary>
    private static async Task EmitErrorAsync(Stream output, byte[] rawRequest, int code, string message)
    {
        JSONRPCRequest request;
        try
        {
            request = JSONRPCRequest.Parse(rawRequest);
        }
        catch (FormatException)
        {
            return;
        }
        if (request.Id is not { } id) return;
        await WriteLineAsync(output, new JSONRPCResponse(id, new JSONRPCErrorObject(code, message)).ToJson());
    }

    private static async Task WriteLineAsync(Stream output, string line)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        await output.FlushAsync();
    }

    /// <summary>
    /// The saved port and token, or null. macOS treats a file it cannot read as no file; here the reason is also
    /// written to standard error, since requests then go without the saved token and get 401.
    /// </summary>
    private static MCPAuthConfig? LoadAuth()
    {
        try
        {
            return MCPAuthStore.Load();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            WriteError($"zdmcpterm-mcp: cannot read {MCPAuthStore.DefaultPath}: {error.Message}");
            return null;
        }
    }

    /// <summary>A line on standard error: UTF-8 bytes when redirected (a client's log), else through the console.</summary>
    private static void WriteError(string message)
    {
        if (!Console.IsErrorRedirected)
        {
            Console.Error.WriteLine(message);
            return;
        }
        using var error = Console.OpenStandardError();
        error.Write(Encoding.UTF8.GetBytes(message + "\n"));
        error.Flush();
    }

    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name);
}
