using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ZDMCPTerm.Core.MCP;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// <c>mcp-auth.json</c> and the client configs against macOS (<c>Tests/Fixtures/mcp/auth-macos.json</c>, written by
/// <c>MCPHTTPFixtureTests.swift</c>), and how the token is kept.
/// </summary>
public sealed class MCPAuthStoreTests : IDisposable
{
    private static readonly DateTimeOffset ReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    private string AuthPath => Path.Combine(_temp.Path, "zdmcpterm", "mcp-auth.json");

    public void Dispose() => _temp.Dispose();

    /// <summary>The same config; the time goes through a double of seconds in the file, so to within a millisecond.</summary>
    private static void AssertSame(MCPAuthConfig expected, MCPAuthConfig? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Token, actual.Token);
        Assert.Equal(expected.Port, actual.Port);
        Assert.InRange((actual.UpdatedAt - expected.UpdatedAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
    }

    private static JsonElement Fixture { get; } =
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.McpFixtures, "auth-macos.json"))).RootElement;

    [Fact]
    public void WritesTheFileAndClientConfigsAsMacOSDoes()
    {
        var token = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
        MCPAuthStore.Save(new MCPAuthConfig(token, 24580, ReferenceDate.AddTicks(7_865_432_101_250_000)), AuthPath);

        Assert.Equal(Fixture.GetProperty("authFile").GetString(), File.ReadAllText(AuthPath, Encoding.UTF8));
        Assert.Equal(Fixture.GetProperty("httpConfig").GetString(), MCPAuthStore.StreamableHTTPClientConfigJson(24580, token, requireAuth: true));
        Assert.Equal(Fixture.GetProperty("httpConfigWithoutAuth").GetString(), MCPAuthStore.StreamableHTTPClientConfigJson(24580, token, requireAuth: false));
        Assert.Equal(Fixture.GetProperty("stdioConfig").GetString(),
            MCPAuthStore.StdioBridgeClientConfigJson("/Applications/ZDMCPTerm.app/Contents/MacOS/zdmcpterm-mcp"));
    }

    [Fact]
    public void ReadsTheFilesMacOSReads()
    {
        var mismatches = new List<string>();
        foreach (var row in Fixture.GetProperty("reads").EnumerateArray())
        {
            var file = row.GetProperty("file").GetString()!;
            Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
            File.WriteAllBytes(AuthPath, Encoding.UTF8.GetBytes(file));
            var read = MCPAuthStore.Load(AuthPath);
            var expected = row.GetProperty("read");
            var matches = expected.ValueKind == JsonValueKind.Null
                ? read is null
                : read is not null
                  && read.Token == expected.GetProperty("token").GetString()
                  && read.Port == expected.GetProperty("port").GetInt32()
                  && (read.UpdatedAt - ReferenceDate).Ticks == (long)(expected.GetProperty("updatedAt").GetDouble() * TimeSpan.TicksPerSecond);
            if (!matches) mismatches.Add($"{file} → {read}");
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    [Fact]
    public void EscapesAWindowsHelperPath() =>
        Assert.Equal("{\n  \"mcpServers\": {\n    \"zdmcpterm\": {\n      \"command\": \"C:\\\\Program Files\\\\ZDMCPTerm\\\\zdmcpterm-mcp.exe\"\n    }\n  }\n}",
            MCPAuthStore.StdioBridgeClientConfigJson(@"C:\Program Files\ZDMCPTerm\zdmcpterm-mcp.exe"));

    [Fact]
    public void KeepsTheTokenAcrossRunsAndPortChanges()
    {
        Assert.Null(MCPAuthStore.Load(AuthPath));
        var created = MCPAuthStore.LoadOrCreate(24580, AuthPath);
        Assert.Matches("^[0-9a-f]{64}$", created.Token);

        AssertSame(created, MCPAuthStore.LoadOrCreate(24580, AuthPath));

        var moved = MCPAuthStore.LoadOrCreate(25000, AuthPath);
        Assert.Equal(created.Token, moved.Token);
        Assert.Equal(25000, moved.Port);
        AssertSame(moved, MCPAuthStore.Load(AuthPath));

        var fresh = MCPAuthStore.RegenerateToken(25000, AuthPath);
        Assert.NotEqual(created.Token, fresh.Token);
        Assert.Equal(fresh.Token, MCPAuthStore.Load(AuthPath)!.Token);
    }

    [Fact]
    public void ReplacesAFileThatHoldsNoConfig()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        File.WriteAllText(AuthPath, """{"port":24580,"token":null,"updatedAt":1}""");

        var created = MCPAuthStore.LoadOrCreate(24580, AuthPath);

        AssertSame(created, MCPAuthStore.Load(AuthPath));
    }

    /// <summary>macOS would make a new token here and lock out every client set up with the old one.</summary>
    [Fact]
    public void DoesNotReplaceATokenItCannotRead()
    {
        var created = MCPAuthStore.LoadOrCreate(24580, AuthPath);
        var saved = File.ReadAllBytes(AuthPath);

        using (new FileStream(AuthPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => MCPAuthStore.LoadOrCreate(24580, AuthPath));
        }

        Assert.Equal(saved, File.ReadAllBytes(AuthPath));
        AssertSame(created, MCPAuthStore.LoadOrCreate(24580, AuthPath));
    }

    [Fact]
    public void KeepsTheFileToTheUser()
    {
        if (!OperatingSystem.IsWindows())
        {
            MCPAuthStore.LoadOrCreate(24580, AuthPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(AuthPath)!));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AuthPath));
            return;
        }
        AssertOnlyTheUserSystemAndAdministratorsGetIn();
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOnlyTheUserSystemAndAdministratorsGetIn()
    {
        // Under %LOCALAPPDATA%, as the real file is, so it inherits what that folder grants.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"zdmcpterm-test-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(folder, "mcp-auth.json");
            MCPAuthStore.LoadOrCreate(24580, path);
            var allowed = new HashSet<string>
            {
                WindowsIdentity.GetCurrent().User!.Value,
                "S-1-5-18", // SYSTEM
                "S-1-5-32-544", // Administrators
            };
            var rules = new FileInfo(path).GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                .ToList();
            Assert.NotEmpty(rules);
            Assert.All(rules, rule => Assert.Contains(rule.IdentityReference.Value, allowed));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
