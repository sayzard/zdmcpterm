using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.MCP;

/// <summary>
/// Port of the macOS <c>FocusContextProvider</c>: gives voice and AI tools the terminal the user is looking at,
/// including scrollback that is no longer on screen, the working directory and the Git branch.
/// <c>zdmcpterm-mcp focus-context</c> runs it: a client writes a JSON request to standard input and reads one JSON
/// object from standard output, <c>{"ok": true, "result": {...}}</c> or <c>{"ok": false, "error": {...}}</c>
/// (docs/FOCUS_CONTEXT.md). What it reads from a request and a tool response, and what it writes, is pinned by
/// <c>Tests/Fixtures/mcp/focus-context-macos.json</c>.
/// </summary>
public static class FocusContextProvider
{
    /// <summary>Characters of context returned when the request does not say.</summary>
    public const int DefaultMaxCharacters = 6000;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Asks the running app for the focused terminal and returns the response to print.</summary>
    public static async Task<byte[]> RunAsync(byte[]? input, Uri endpoint, string? token, TimeSpan? timeout = null)
    {
        var maxCharacters = RequestedMaxCharacters(input);
        var call = new JSONObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JSONObject
            {
                ["name"] = "read_focused_terminal",
                ["arguments"] = new JSONObject { ["lines"] = 400 },
            },
        };

        byte[] data;
        try
        {
            using var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(2) };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(call.ToString())),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(token)) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return Failure("not_running", "The zdmcpterm MCP server refused the request.");
            }
            data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // As on macOS, any failure to get an answer (refused, timed out, a bad address) means the app is not there.
            return Failure("not_running", "zdmcpterm is not running, or its MCP server is off.");
        }
        if (FocusedTerminal(data) is not { } terminal)
        {
            return Failure("unsupported", "zdmcpterm did not return the focused terminal.");
        }
        return Response(terminal, maxCharacters);
    }

    /// <summary>
    /// The <c>maxCharacters</c> of a request, within 500 to 50000. Read as <c>JSONSerialization</c> and Swift's
    /// <c>as? Int</c> read it: UTF-8 (a byte order mark allowed), or UTF-16 or UTF-32 with a byte order mark; an
    /// integral number, <c>true</c> (1) or <c>false</c> (0); the first of a repeated key.
    /// </summary>
    public static int RequestedMaxCharacters(byte[]? input)
    {
        if (input is null || input.Length == 0
            || !JSONValue.TryParse(AsUtf8(input), out var value)
            || value.ObjectValue?.GetValueOrDefault("maxCharacters") is not { } raw
            || SwiftInt(raw) is not { } requested)
        {
            return DefaultMaxCharacters;
        }
        return (int)Math.Min(Math.Max(requested, 500), 50000);
    }

    /// <summary>The object inside a <c>tools/call</c> response of <c>read_focused_terminal</c>, or null.</summary>
    public static JSONObject? FocusedTerminal(ReadOnlySpan<byte> response)
    {
        if (!JSONValue.TryParse(response, out var value)
            || value.ObjectValue?.GetValueOrDefault("result")?.ObjectValue is not { } result
            || SwiftBool(result.GetValueOrDefault("isError")) == true
            || result.GetValueOrDefault("content")?.ArrayValue is not { } content
            // Swift's `as? [[String: Any]]` fails when any item is not an object.
            || content.Any(item => item.ObjectValue is null)
            || content.Count == 0
            || content[0]["text"]?.StringValue is not { } text
            || !JSONValue.TryParse(Encoding.UTF8.GetBytes(text), out var inner))
        {
            return null;
        }
        return inner.ObjectValue;
    }

    /// <summary>The protocol response for a focused terminal: a project section, then the newest screen lines.</summary>
    /// <param name="branch">The Git branch of a directory; <see cref="GitBranch"/> by default.</param>
    public static byte[] Response(JSONObject terminal, int maxCharacters, Func<string, string?>? branch = null)
    {
        branch ??= GitBranch;
        if (SwiftBool(terminal.GetValueOrDefault("focused")) != true) return Failure("no_focus", "No terminal tab is open.");
        var tabTitle = Str(terminal, "custom_title") ?? Str(terminal, "title") ?? Str(terminal, "unique_name") ?? "Terminal";
        var directory = Str(terminal, "working_directory");

        List<string> details = [];
        if (Str(terminal, "group") is { } group) details.Add($"group {group}");
        if (Str(terminal, "kind") == "ssh" && Str(terminal, "ssh_host") is { } host)
        {
            var user = Str(terminal, "ssh_user") is { } name ? $"{name}@" : "";
            details.Add($"SSH {user}{host}");
        }
        List<string> lines = [$"Terminal: {tabTitle}" + (details.Count == 0 ? "" : $" ({string.Join(", ", details)})")];
        if (directory is not null)
        {
            lines.Add($"Working directory: {directory}");
            if (branch(directory) is { } name) lines.Add($"Git branch: {name}");
        }
        var project = string.Join("\n", lines);

        List<JSONValue> sections = [new JSONObject { ["kind"] = "project", ["title"] = "zdmcpterm", ["text"] = project }];
        var room = maxCharacters - SwiftText.Count(project);
        if (Str(terminal, "screen") is { } screen && room > 0)
        {
            var recent = NewestLines(screen, room);
            if (recent.Length > 0) sections.Add(new JSONObject { ["kind"] = "terminal", ["title"] = tabTitle, ["text"] = recent });
        }

        var title = tabTitle;
        if (directory is not null && LastPathComponent(directory) is { } folder && !SwiftText.ContainsCharacters(tabTitle, folder))
        {
            title += $" \u2014 {folder}";
        }
        var response = new JSONObject
        {
            ["ok"] = true,
            ["result"] = new JSONObject { ["version"] = 1, ["title"] = title, ["sections"] = ValueList<JSONValue>.From(sections) },
        };
        return Encoding.UTF8.GetBytes(response.ToString());
    }

    /// <summary>
    /// The end of <paramref name="text"/> within <paramref name="limit"/> characters (grapheme clusters), starting
    /// after its first line break, without trailing white space (Unicode <c>White_Space</c>, as ICU's <c>\s</c>).
    /// A CR LF pair is one character, so it is not a line break here, as in Swift.
    /// </summary>
    public static string NewestLines(string text, int limit)
    {
        var end = text.Length;
        while (end > 0 && Rune.DecodeLastFromUtf16(text.AsSpan(0, end), out var rune, out var used) == System.Buffers.OperationStatus.Done
               && Rune.IsWhiteSpace(rune))
        {
            end -= used;
        }
        var trimmed = text[..end];
        if (SwiftText.Count(trimmed) <= limit) return trimmed;
        var tail = SwiftText.Suffix(trimmed, limit);
        var newline = SwiftText.FirstIndexOf(tail, '\n');
        return newline < 0 ? tail : tail[(newline + 1)..];
    }

    /// <summary>
    /// The branch checked out in the repository that contains <paramref name="directory"/>, read from
    /// <c>.git/HEAD</c> without running <c>git</c>; <c>detached at</c> and the first 7 characters for any other HEAD.
    /// </summary>
    /// <remarks>
    /// A linked worktree or submodule has a <c>.git</c> file that says <c>gitdir: &lt;path&gt;</c>. macOS reads only
    /// its first <c>\n</c>-separated line and an absolute path starting with <c>/</c>; here the line may end in CR LF
    /// and the path may be a Windows one (<c>C:/…</c> as Git for Windows writes it, or <c>C:\…</c>).
    /// </remarks>
    public static string? GitBranch(string directory)
    {
        string? folder;
        try
        {
            folder = Path.GetFullPath(directory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        while (folder is not null)
        {
            var marker = Path.Combine(folder, ".git");
            var isDirectory = Directory.Exists(marker);
            if (isDirectory || File.Exists(marker))
            {
                var gitDirectory = marker;
                if (!isDirectory)
                {
                    var line = ReadText(marker)?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (line is null || !SwiftText.HasPrefix(line, "gitdir:")) return null;
                    var path = SwiftText.TrimWhitespaces(line["gitdir:".Length..]);
                    try
                    {
                        gitDirectory = Path.GetFullPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(folder, path));
                    }
                    catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        return null;
                    }
                }
                if (ReadText(Path.Combine(gitDirectory, "HEAD")) is not { } head) return null;
                var value = SwiftText.Trim(head);
                if (SwiftText.HasPrefix(value, "ref: refs/heads/")) return value["ref: refs/heads/".Length..];
                return value.Length == 0 ? null : $"detached at {SwiftText.Prefix(value, 7)}";
            }
            folder = Path.GetDirectoryName(folder);
        }
        return null;
    }

    /// <summary><c>{"ok": false, "error": {"code": …, "message": …}}</c>.</summary>
    public static byte[] Failure(string code, string message) =>
        Encoding.UTF8.GetBytes(new JSONObject
        {
            ["ok"] = false,
            ["error"] = new JSONObject { ["code"] = code, ["message"] = message },
        }.ToString());

    /// <summary>
    /// The last part of a path, split at <c>/</c> as on macOS and also at <c>\</c> for a Windows path; null when it
    /// has none (<c>/</c>, an empty path).
    /// </summary>
    private static string? LastPathComponent(string directory) =>
        SwiftText.Split(directory, '/').LastOrDefault() is { } last ? SwiftText.Split(last, '\\').LastOrDefault() : null;

    private static string? Str(JSONObject terminal, string key) => terminal.GetValueOrDefault(key)?.StringValue;

    /// <summary>Swift's <c>as? Int</c> of a <c>JSONSerialization</c> number: an integral value, or a bool as 1 or 0.</summary>
    private static long? SwiftInt(JSONValue value) => value switch
    {
        JSONValue.Int number => number.Value,
        JSONValue.Double number when double.IsInteger(number.Value) && number.Value >= long.MinValue && number.Value < 9.2233720368547758E18
            => (long)number.Value,
        JSONValue.Bool flag => flag.Value ? 1 : 0,
        _ => null,
    };

    /// <summary>Swift's <c>as? Bool</c> of a <c>JSONSerialization</c> value: a bool, or a number that is 0 or 1.</summary>
    private static bool? SwiftBool(JSONValue? value) => value switch
    {
        JSONValue.Bool flag => flag.Value,
        JSONValue.Int { Value: 0 or 1 } number => number.Value == 1,
        JSONValue.Double { Value: 0 or 1 } number => number.Value == 1,
        _ => null,
    };

    /// <summary>A request as UTF-8: UTF-16 and UTF-32 with a byte order mark are converted, as <c>JSONSerialization</c> reads them.</summary>
    private static byte[] AsUtf8(byte[] data)
    {
        (Encoding Encoding, int Mark)? source = data switch
        {
            [0xFF, 0xFE, 0x00, 0x00, ..] => (new UTF32Encoding(bigEndian: false, byteOrderMark: false), 4),
            [0x00, 0x00, 0xFE, 0xFF, ..] => (new UTF32Encoding(bigEndian: true, byteOrderMark: false), 4),
            [0xFF, 0xFE, ..] => (Encoding.Unicode, 2),
            [0xFE, 0xFF, ..] => (Encoding.BigEndianUnicode, 2),
            _ => null,
        };
        return source is { } found ? Encoding.UTF8.GetBytes(found.Encoding.GetString(data, found.Mark, data.Length - found.Mark)) : data;
    }

    /// <summary>A file's text if it is UTF-8 and can be read, as <c>String(contentsOf:encoding: .utf8)</c>.</summary>
    private static string? ReadText(string path)
    {
        try
        {
            return StrictUtf8.GetString(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }
}
