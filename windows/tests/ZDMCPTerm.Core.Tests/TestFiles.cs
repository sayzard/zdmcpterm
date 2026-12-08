namespace ZDMCPTerm.Core.Tests;

/// <summary>Shared fixtures in the repository and temporary directories that are removed afterwards.</summary>
internal static class TestFiles
{
    /// <summary><c>Tests/Fixtures/workspace</c> at the repository root (shared with the macOS tests).</summary>
    public static string WorkspaceFixtures { get; } = FindUp(Path.Combine("Tests", "Fixtures", "workspace"));

    /// <summary><c>Tests/Fixtures/security</c>: decisions the macOS classifier made.</summary>
    public static string SecurityFixtures { get; } = FindUp(Path.Combine("Tests", "Fixtures", "security"));

    /// <summary><c>Tests/Fixtures/terminal</c>: text functions' inputs and the outputs macOS computed.</summary>
    public static string TerminalFixtures { get; } = FindUp(Path.Combine("Tests", "Fixtures", "terminal"));

    /// <summary><c>Tests/Fixtures/mcp</c>: the MCP wire format and tool list as macOS writes them.</summary>
    public static string McpFixtures { get; } = FindUp(Path.Combine("Tests", "Fixtures", "mcp"));

    private static string FindUp(string relative)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException($"{relative} not found above {AppContext.BaseDirectory}");
    }
}

/// <summary>
/// A fresh directory under the temp folder (or under <c>parent</c>, which is removed too once empty), deleted on
/// dispose.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    private readonly string? _parent;

    public TempDirectory(string? parent = null)
    {
        _parent = parent;
        Path = System.IO.Path.Combine(parent ?? System.IO.Path.GetTempPath(), $"zdmcpterm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    /// <summary>A <c>workspace.json</c> path in its own new subdirectory (not created yet).</summary>
    public string NewStorePath() => System.IO.Path.Combine(Path, Guid.NewGuid().ToString("N"), "workspace.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
            // Not recursive: another test may still be using it.
            if (_parent is not null) Directory.Delete(_parent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
