using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.MCP;

public abstract record MCPHTTPServerState
{
    private MCPHTTPServerState()
    {
    }

    public sealed record Stopped : MCPHTTPServerState;

    public sealed record Running(ushort Port) : MCPHTTPServerState;

    public sealed record Failed(string Message) : MCPHTTPServerState;
}

/// <summary>
/// Port of the macOS <c>MCPHTTPServer</c>: MCP 2025-03-26 Streamable HTTP on <c>127.0.0.1</c> only. Its answers are
/// pinned by <c>Tests/Fixtures/mcp/http-macos.json</c>; the differences are listed in docs/WINDOWS_PORT.ko.md.
/// </summary>
/// <remarks>
/// Every request goes to the router on one exclusive <see cref="TaskScheduler"/> (by default a private one; the app
/// passes its UI thread's), so router calls interleave only at their awaits, as on the macOS main actor. One
/// request per connection; each answer closes it.
/// </remarks>
public sealed class MCPHTTPServer : IDisposable
{
    public const int MaxSSEConnections = 32;

    private const string ForbiddenBody = """{"error":"Forbidden: non-loopback Host or Origin header rejected."}""";
    private const string UnauthorizedBody = """{"error":"Unauthorized. Provide valid Authorization: Bearer <token> header."}""";
    private const string StreamHead =
        "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: keep-alive\r\n\r\n"
        + ": zdmcpterm stream connected\n\n";

    private static readonly Dictionary<string, string> NoHeaders = [];
    private static readonly Dictionary<string, string> JsonContent = new() { ["Content-Type"] = "application/json" };

    private readonly MCPToolRouter _router;
    private readonly TaskScheduler _routerScheduler;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Socket> _streams = [];
    private string _authToken;
    private bool _requireAuthToken;
    private Socket? _listener;
    private CancellationTokenSource? _stopping;
    private ushort _port;
    private MCPHTTPServerState _state = new MCPHTTPServerState.Stopped();
    private int _connections;
    private TaskCompletionSource? _connectionsClosed;

    /// <param name="routerScheduler">Where router calls run; it must run one task at a time.</param>
    public MCPHTTPServer(MCPToolRouter router, string authToken, bool requireAuthToken = true, TaskScheduler? routerScheduler = null)
    {
        _router = router;
        _authToken = authToken;
        _requireAuthToken = requireAuthToken;
        _routerScheduler = routerScheduler ?? new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
    }

    /// <summary>Raised on a thread of the server's choosing.</summary>
    public event Action<MCPHTTPServerState>? StateChanged;

    public MCPHTTPServerState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    /// <summary>The port listened on, or 0.</summary>
    public ushort BoundPort
    {
        get
        {
            lock (_gate) return _port;
        }
    }

    /// <summary>How long a client has, from connecting, to send its whole request.</summary>
    internal TimeSpan RequestReadTimeout { get; set; } = TimeSpan.FromSeconds(15);

    internal int OpenStreamCount
    {
        get
        {
            lock (_gate) return _streams.Count;
        }
    }

    public void UpdateAuth(string token, bool requireAuthToken)
    {
        lock (_gate)
        {
            _authToken = token;
            _requireAuthToken = requireAuthToken;
        }
    }

    /// <summary>
    /// Stops, then listens on <c>127.0.0.1:</c><paramref name="port"/> (0 for any free port). A port that cannot be
    /// taken gives <see cref="MCPHTTPServerState.Failed"/> rather than an exception.
    /// </summary>
    public void Start(ushort port)
    {
        Stop();
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // Windows lets another socket bind the same port with SO_REUSEADDR unless this one is exclusive. Elsewhere
            // (tests) no reuse is asked for: .NET's ReuseAddress also sets SO_REUSEPORT on macOS, letting a second
            // listener share the port.
            if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
            listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
            listener.Listen(128);
        }
        catch (SocketException error)
        {
            listener.Dispose();
            SetState(new MCPHTTPServerState.Failed(error.Message), 0);
            return;
        }

        var boundPort = (ushort)((IPEndPoint)listener.LocalEndPoint!).Port;
        var stopping = new CancellationTokenSource();
        lock (_gate)
        {
            _listener = listener;
            _stopping = stopping;
        }
        SetState(new MCPHTTPServerState.Running(boundPort), boundPort);
        _ = Task.Run(() => AcceptAsync(listener, stopping.Token));
    }

    /// <summary>Stops listening and closes open streams. Requests being answered finish; those still being read are dropped.</summary>
    public void Stop()
    {
        Socket? listener;
        CancellationTokenSource? stopping;
        List<Socket> streams;
        lock (_gate)
        {
            listener = _listener;
            stopping = _stopping;
            streams = [.. _streams.Values];
            _listener = null;
            _stopping = null;
            _streams.Clear();
        }
        stopping?.Cancel();
        listener?.Dispose();
        foreach (var stream in streams) Close(stream);
        SetState(new MCPHTTPServerState.Stopped(), 0);
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Completes once no connection is open, at once when none is. After <see cref="Stop"/> that is when the
    /// requests still being answered have their answers written: reading and streams end with the server, and
    /// each connection closes after its one answer.
    /// </summary>
    public Task WhenConnectionsClosed()
    {
        lock (_gate)
        {
            if (_connections == 0) return Task.CompletedTask;
            return (_connectionsClosed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void ConnectionClosed()
    {
        TaskCompletionSource? closed = null;
        lock (_gate)
        {
            if (--_connections == 0)
            {
                closed = _connectionsClosed;
                _connectionsClosed = null;
            }
        }
        closed?.TrySetResult();
    }

    private void SetState(MCPHTTPServerState state, ushort port)
    {
        lock (_gate)
        {
            _state = state;
            _port = port;
        }
        StateChanged?.Invoke(state);
    }

    // Connections

    private async Task AcceptAsync(Socket listener, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(stop);
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (stop.IsCancellationRequested) return;
                // A connection reset before it was accepted, or a short lack of resources: keep listening.
                try
                {
                    await Task.Delay(50, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            // Counted before it is served, so that no accepted connection is missed by WhenConnectionsClosed.
            lock (_gate) _connections++;
            _ = Task.Run(() => ServeAsync(client, stop));
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken stop)
    {
        try
        {
            using (client)
            {
                var request = await ReadRequestAsync(client, stop);
                if (request is not null) await HandleAsync(request, client, stop);
            }
        }
        catch (Exception)
        {
            // The client went away or the server stopped; a connection never takes the server down.
        }
        finally
        {
            ConnectionClosed();
        }
    }

    /// <summary>The request, or null once a 400 or 413 is sent or the connection is dropped unanswered.</summary>
    private async Task<MCPHTTPRequest?> ReadRequestAsync(Socket client, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(RequestReadTimeout);
        var received = new List<byte>();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            int count;
            try
            {
                count = await client.ReceiveAsync(chunk, SocketFlags.None, deadline.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException)
            {
                return null;
            }
            received.AddRange(chunk.AsSpan(0, count));

            var result = MCPHTTPRequestReader.Read(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(received));
            switch (result.Status)
            {
                case MCPHTTPReadStatus.Complete:
                    return result.Request;
                case MCPHTTPReadStatus.TooLarge:
                    await RespondAsync(client, 413, "Payload Too Large", NoHeaders, Encoding.UTF8.GetBytes("Request too large"));
                    return null;
                case MCPHTTPReadStatus.Malformed:
                    await RespondAsync(client, 400, "Bad Request", NoHeaders, Encoding.UTF8.GetBytes("Malformed HTTP request"));
                    return null;
                default:
                    if (count == 0) return null;
                    break;
            }
        }
    }

    private async Task HandleAsync(MCPHTTPRequest request, Socket client, CancellationToken stop)
    {
        var pieces = SwiftText.Split(request.Path, '?', maxSplits: 1);
        var path = pieces.Count > 0 ? pieces[0] : request.Path;

        // DNS rebinding and cross-origin browser requests (MCP 2025-03-26).
        if (!IsLoopbackHost(request.Headers.GetValueOrDefault("host")) || !IsAllowedOrigin(request.Headers.GetValueOrDefault("origin")))
        {
            await RespondAsync(client, 403, "Forbidden", JsonContent, Encoding.UTF8.GetBytes(ForbiddenBody));
            return;
        }

        if (request.Method == "OPTIONS")
        {
            await RespondAsync(client, 204, "No Content", new Dictionary<string, string>
            {
                ["Access-Control-Allow-Origin"] = "http://127.0.0.1",
                ["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS",
                ["Access-Control-Allow-Headers"] = "Content-Type, Authorization, Mcp-Session-Id, MCP-Protocol-Version",
            }, []);
            return;
        }

        if (request.Method == "GET" && path == "/health")
        {
            await RespondAsync(client, 200, "OK", JsonContent, """{"status":"ok","server":"zdmcpterm"}"""u8.ToArray());
            return;
        }

        if (path != "/mcp")
        {
            await RespondAsync(client, 404, "Not Found", JsonContent, """{"error":"Not Found"}"""u8.ToArray());
            return;
        }

        if (!IsAuthorized(request.Headers.GetValueOrDefault("authorization")))
        {
            await RespondAsync(client, 401, "Unauthorized", new Dictionary<string, string>
            {
                ["Content-Type"] = "application/json",
                ["WWW-Authenticate"] = "Bearer realm=\"zdmcpterm\"",
            }, Encoding.UTF8.GetBytes(UnauthorizedBody));
            return;
        }

        switch (request.Method)
        {
            case "POST":
                await PostAsync(request, client);
                break;
            case "GET":
                await StreamAsync(client, stop);
                break;
            case "DELETE":
                // macOS forgets the session id here; it never reads its list of ids, so this port keeps none.
                await RespondAsync(client, 204, "No Content", NoHeaders, []);
                break;
            default:
                await RespondAsync(client, 405, "Method Not Allowed", new Dictionary<string, string> { ["Allow"] = "GET, POST, DELETE, OPTIONS" }, []);
                break;
        }
    }

    private async Task PostAsync(MCPHTTPRequest request, Socket client)
    {
        JSONRPCRequest call;
        try
        {
            call = JSONRPCRequest.Parse(request.Body);
        }
        catch (FormatException)
        {
            var error = new JSONRPCResponse(null, new JSONRPCErrorObject(-32700, "Parse error: invalid JSON-RPC 2.0 request"));
            await RespondAsync(client, 400, "Bad Request", JsonContent, Encoding.UTF8.GetBytes(error.ToJson()));
            return;
        }

        var headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" };
        if (call.Method == "initialize") headers["Mcp-Session-Id"] = SwiftText.UuidString(Guid.NewGuid());
        else if (request.Headers.TryGetValue("mcp-session-id", out var sessionId)) headers["Mcp-Session-Id"] = sessionId;

        JSONRPCResponse? response;
        try
        {
            response = await Task.Factory.StartNew(
                () => _router.HandleAsync(call), CancellationToken.None, TaskCreationOptions.DenyChildAttach, _routerScheduler).Unwrap();
        }
        catch (Exception error)
        {
            // The macOS handlers cannot throw. Here one that does (a program that fails to start, a file that cannot
            // be written) is answered as a JSON-RPC internal error rather than with a closed connection.
            response = new JSONRPCResponse(call.Id, new JSONRPCErrorObject(-32603, $"Internal error: {error.Message}"));
        }
        if (response is null) await RespondAsync(client, 202, "Accepted", headers, []);
        else await RespondAsync(client, 200, "OK", headers, Encoding.UTF8.GetBytes(response.ToJson()));
    }

    private async Task StreamAsync(Socket client, CancellationToken stop)
    {
        var id = Guid.NewGuid();
        bool registered;
        lock (_gate)
        {
            registered = _streams.Count < MaxSSEConnections && !stop.IsCancellationRequested;
            if (registered) _streams[id] = client;
        }
        if (!registered)
        {
            await RespondAsync(client, 429, "Too Many Requests", JsonContent, """{"error":"Too many concurrent SSE streams."}"""u8.ToArray());
            return;
        }

        try
        {
            await client.SendAsync(Encoding.UTF8.GetBytes(StreamHead), SocketFlags.None, stop);
            // Nothing is ever sent on the stream; it stays open until the client or Stop closes it.
            var discard = new byte[1024];
            while (await client.ReceiveAsync(discard, SocketFlags.None, stop) > 0)
            {
            }
        }
        finally
        {
            lock (_gate) _streams.Remove(id);
        }
    }

    // Checks

    private bool IsAuthorized(string? header)
    {
        string expected;
        lock (_gate)
        {
            if (!_requireAuthToken) return true;
            expected = _authToken;
        }
        if (expected.Length == 0 || header is null || !SwiftText.HasPrefix(header, "Bearer ")) return false;
        var supplied = SwiftText.TrimWhitespaces(header["Bearer ".Length..]);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>
    /// No Host, or one naming 127.0.0.1, localhost or [::1] with any port, read as macOS reads it: trimmed and
    /// lower-cased, a bracketed name up to its <c>]</c>, otherwise up to the first colon after any leading ones.
    /// </summary>
    internal static bool IsLoopbackHost(string? rawHost)
    {
        if (rawHost is null) return true;
        var host = SwiftText.Lower(SwiftText.Trim(rawHost));
        if (host.Length == 0) return true;
        string name;
        if (SwiftText.HasPrefix(host, "["))
        {
            var close = SwiftText.FirstIndexOf(host, ']');
            if (close < 0) return false;
            name = host[..(close + 1)];
        }
        else
        {
            var pieces = SwiftText.Split(host, ':', maxSplits: 1);
            name = pieces.Count > 0 ? pieces[0] : host;
        }
        return name is "127.0.0.1" or "localhost" or "[::1]";
    }

    /// <summary>
    /// No Origin, or an http or https URL whose host is 127.0.0.1 or localhost (any case, any port, any user info,
    /// path, query or fragment). The URL is read by a strict ASCII check that fails closed: a host written with
    /// percent escapes or non-ASCII letters, which Foundation decodes and macOS accepts, is refused here. A bracketed
    /// IPv6 host is refused on both (Foundation keeps the brackets).
    /// </summary>
    internal static bool IsAllowedOrigin(string? rawOrigin)
    {
        if (rawOrigin is null) return true;
        var origin = SwiftText.Trim(rawOrigin);
        if (origin.Length == 0) return true;
        if (origin.AsSpan().ContainsAnyInRange('\0', '\u001F') || origin.Contains('\u007F')) return false;

        var colon = origin.IndexOf(':');
        if (colon <= 0 || !char.IsAsciiLetter(origin[0])) return false;
        foreach (var c in origin.AsSpan(1, colon - 1))
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.')) return false;
        }
        var scheme = origin[..colon].ToLowerInvariant();
        if (scheme is not ("http" or "https")) return false;

        var rest = origin.AsSpan(colon + 1);
        if (!rest.StartsWith("//")) return false;
        rest = rest[2..];
        var authorityEnd = rest.IndexOfAny('/', '?', '#');
        var authority = authorityEnd < 0 ? rest : rest[..authorityEnd];
        foreach (var c in authority)
        {
            if (!char.IsAsciiLetterOrDigit(c) && !"-._~!$&'()*+,;=:@%".Contains(c)) return false;
        }

        var hostAndPort = authority[(authority.LastIndexOf('@') + 1)..];
        var portAt = hostAndPort.IndexOf(':');
        var host = portAt < 0 ? hostAndPort : hostAndPort[..portAt];
        if (portAt >= 0 && hostAndPort[(portAt + 1)..].ContainsAnyExceptInRange('0', '9')) return false;
        return host.Equals("127.0.0.1", StringComparison.Ordinal) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    // Answers

    /// <summary>Sends one answer (headers sorted, with Content-Length and Connection: close), then ends the connection.</summary>
    private static async Task RespondAsync(Socket client, int status, string reason, IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        var merged = new Dictionary<string, string>(headers)
        {
            ["Content-Length"] = body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Connection"] = "close",
        };
        var head = new StringBuilder($"HTTP/1.1 {status} {reason}\r\n");
        foreach (var (name, value) in merged.OrderBy(pair => pair.Key, StringComparer.Ordinal)) head.Append($"{name}: {value}\r\n");
        head.Append("\r\n");
        var bytes = Encoding.UTF8.GetBytes(head.ToString()).Concat(body).ToArray();
        try
        {
            await client.SendAsync(bytes, SocketFlags.None);
            client.Shutdown(SocketShutdown.Send);
            await DrainAsync(client);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Reads what the client still sends (a body past a 413, say) for a moment before closing, so the close does not
    /// reset the connection and lose the answer on its way.
    /// </summary>
    private static async Task DrainAsync(Socket client)
    {
        using var linger = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var discard = new byte[64 * 1024];
        try
        {
            while (await client.ReceiveAsync(discard, SocketFlags.None, linger.Token) > 0)
            {
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException)
        {
        }
    }

    private static void Close(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
        }
        socket.Dispose();
    }
}
