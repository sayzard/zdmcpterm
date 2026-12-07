using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.MCP;

/// <summary>Port of the macOS <c>MCPAuthConfig</c>: the HTTP server's bearer token and port.</summary>
public sealed record MCPAuthConfig(string Token, ushort Port, DateTimeOffset UpdatedAt)
{
    public const ushort DefaultPort = 24580;
}

/// <summary>
/// Port of the macOS <c>MCPAuthStore</c>: <c>mcp-auth.json</c> in the app's data folder, written as macOS writes it
/// (pinned by <c>Tests/Fixtures/mcp/auth-macos.json</c>) through <see cref="SecureFileWriter"/>.
/// </summary>
public static class MCPAuthStore
{
    private static readonly DateTimeOffset ReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary><c>%LOCALAPPDATA%\zdmcpterm\mcp-auth.json</c>.</summary>
    public static string DefaultPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm", "mcp-auth.json");

    /// <summary>
    /// The saved config, with <paramref name="port"/> saved in it when it differs; or a new token, saved if it can be.
    /// </summary>
    /// <exception cref="IOException">The file exists but stays unreadable (see <see cref="Load"/>).</exception>
    public static MCPAuthConfig LoadOrCreate(ushort port = MCPAuthConfig.DefaultPort, string? path = null)
    {
        path ??= DefaultPath;
        if (Load(path) is { } existing)
        {
            if (existing.Port == port) return existing;
            var moved = existing with { Port = port, UpdatedAt = DateTimeOffset.UtcNow };
            TrySave(moved, path);
            return moved;
        }
        var created = new MCPAuthConfig(GenerateSecureToken(), port, DateTimeOffset.UtcNow);
        TrySave(created, path);
        return created;
    }

    /// <summary>
    /// The saved config; null when there is no file or it does not hold one as macOS reads it (a string
    /// <c>token</c>, a whole <c>port</c> from 0 to 65535 and a numeric <c>updatedAt</c>; other keys are ignored).
    /// </summary>
    /// <exception cref="IOException">
    /// The file stays locked or unreadable after a few tries. macOS treats any read failure as no file and makes a
    /// new token, which would lock out every client set up with the old one; here the caller sees the error.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be opened.</exception>
    public static MCPAuthConfig? Load(string? path = null)
    {
        path ??= DefaultPath;
        SecureFileWriter.TightenPermissionsIfExists(Path.GetDirectoryName(Path.GetFullPath(path))!, path);
        var data = ReadShared(path);
        return data is null ? null : Decode(data);
    }

    public static MCPAuthConfig RegenerateToken(ushort port, string? path = null)
    {
        var fresh = new MCPAuthConfig(GenerateSecureToken(), port, DateTimeOffset.UtcNow);
        TrySave(fresh, path ?? DefaultPath);
        return fresh;
    }

    public static void Save(MCPAuthConfig config, string? path = null)
    {
        var json = new JSONObject
        {
            ["port"] = (long)config.Port,
            ["token"] = config.Token,
            ["updatedAt"] = (config.UpdatedAt - ReferenceDate).Ticks / (double)TimeSpan.TicksPerSecond,
        };
        SecureFileWriter.WriteAtomic(Encoding.UTF8.GetBytes(new JSONValue.Object(json).ToJson(pretty: true)), path ?? DefaultPath);
    }

    /// <summary>Lower-case hex of <paramref name="byteCount"/> random bytes.</summary>
    public static string GenerateSecureToken(int byteCount = 32) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(byteCount));

    public static string StreamableHTTPClientConfigJson(ushort port, string token, bool requireAuth)
    {
        var url = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/mcp";
        return requireAuth
            ? "{\n  \"mcpServers\": {\n    \"zdmcpterm\": {\n      \"url\": \"" + url + "\",\n      \"headers\": {\n"
              + "        \"Authorization\": \"Bearer " + token + "\"\n      }\n    }\n  }\n}"
            : "{\n  \"mcpServers\": {\n    \"zdmcpterm\": {\n      \"url\": \"" + url + "\"\n    }\n  }\n}";
    }

    /// <summary>
    /// The stdio client config. macOS puts the path in as it is; a Windows path has backslashes, so here it is a
    /// JSON string (backslashes, quotes and control characters escaped; <c>/</c> left as it is).
    /// </summary>
    public static string StdioBridgeClientConfigJson(string helperPath) =>
        "{\n  \"mcpServers\": {\n    \"zdmcpterm\": {\n      \"command\": \"" + JsonEscaped(helperPath) + "\"\n    }\n  }\n}";

    private static string JsonEscaped(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case < ' ': builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: builder.Append(c); break;
            }
        }
        return builder.ToString();
    }

    private static void TrySave(MCPAuthConfig config, string path)
    {
        try
        {
            Save(config, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // As on macOS: the config is used for this run anyway.
        }
    }

    /// <summary>The file's bytes, or null when it does not exist; a file held by another program is retried.</summary>
    private static byte[]? ReadShared(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream();
                file.CopyTo(copy);
                return copy.ToArray();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    private static MCPAuthConfig? Decode(byte[] data)
    {
        if (!JSONValue.TryParse(data, out var value) || value.ObjectValue is not { } members) return null;
        if (members.GetValueOrDefault("token") is not JSONValue.String token) return null;
        if (members.GetValueOrDefault("port") is not JSONValue.Int { Value: >= 0 and <= ushort.MaxValue } port) return null;
        if (members.GetValueOrDefault("updatedAt") is not { DoubleValue: { } seconds }) return null;
        return new MCPAuthConfig(token.Value, (ushort)port.Value, DateFromReferenceSeconds(seconds));
    }

    /// <summary>A Foundation <c>Date</c> (seconds since 2001-01-01 UTC), clamped to what <see cref="DateTimeOffset"/> holds.</summary>
    private static DateTimeOffset DateFromReferenceSeconds(double seconds)
    {
        var ticks = Math.Round(seconds * TimeSpan.TicksPerSecond);
        var lowest = (DateTimeOffset.MinValue - ReferenceDate).Ticks;
        var highest = (DateTimeOffset.MaxValue - ReferenceDate).Ticks;
        return ReferenceDate.AddTicks(ticks <= lowest ? lowest : ticks >= highest ? highest : (long)ticks);
    }
}
