using System.Diagnostics;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The Windows port's stricter file checks: the many spellings Windows accepts for <c>workspace.json</c> and
/// <c>mcp-auth.json</c>, and snapshot names that are not valid or safe Windows file names.
/// </summary>
public sealed class WindowsPathRulesTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly WorkspaceStore _store;
    private readonly string _directory;

    public WindowsPathRulesTests()
    {
        _store = new WorkspaceStore(_temp.NewStorePath());
        _directory = Path.GetDirectoryName(_store.StoragePath)!;
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ProtectsTheStoreFilesInPlainSpellings()
    {
        Assert.True(_store.IsProtectedInternalPath(_store.StoragePath));
        Assert.True(_store.IsProtectedInternalPath(Path.Combine(_directory, "mcp-auth.json")));
        Assert.True(_store.IsProtectedInternalPath(Path.Combine(_directory, "sub", "..", "workspace.json")));
        Assert.True(_store.IsProtectedInternalPath(Path.Combine(_directory, "WORKSPACE.JSON")));
        Assert.False(_store.IsProtectedInternalPath(Path.Combine(_directory, "export.json")));
        Assert.False(_store.IsProtectedInternalPath(Path.Combine(_directory, "snapshots", "workspace.json")));
    }

    [Fact]
    public void ProtectsTheStoreFilesInWindowsSpellings()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows path syntax");
        var path = _store.StoragePath;
        Assert.True(_store.IsProtectedInternalPath(path.Replace('\\', '/')));
        Assert.True(_store.IsProtectedInternalPath(path + "."));
        Assert.True(_store.IsProtectedInternalPath(path + " . "));
        Assert.True(_store.IsProtectedInternalPath(@"\\?\" + path));
        Assert.True(_store.IsProtectedInternalPath(@"\\.\" + path));
        Assert.True(_store.IsProtectedInternalPath(path + "::$DATA"));
        Assert.True(_store.IsProtectedInternalPath(path + ":extra"));
        Assert.True(_store.IsProtectedInternalPath(Path.Combine(_directory, "mcp-auth.json") + "::$DATA"));
    }

    [Fact]
    public void ProtectsTheStoreFileThroughAHardLink()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "mklink is Windows-only");
        var link = Path.Combine(_temp.Path, "alias.json");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{_store.StoragePath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.True(_store.IsProtectedInternalPath(link));
    }

    [Fact]
    public void ProtectsTheStoreFileThroughASymbolicLink()
    {
        var link = Path.Combine(_temp.Path, "alias.json");
        try
        {
            File.CreateSymbolicLink(link, _store.StoragePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"cannot create symbolic links here (Windows needs Developer Mode or elevation): {e.Message}");
        }
        Assert.True(_store.IsProtectedInternalPath(link));
    }

    [Theory]
    [InlineData("nightly", "nightly")]
    [InlineData("  nightly.JSON ", "nightly")]
    [InlineData("v1.2", "v1.2")]
    [InlineData("운영-백업", "운영-백업")]
    [InlineData("console", "console")]
    [InlineData("com10", "com10")]
    public void AcceptsSnapshotNames(string raw, string expected) => Assert.Equal(expected, WorkspaceStore.ValidateSnapshotName(raw));

    [Theory]
    [InlineData("")]
    [InlineData(".json")]
    [InlineData(".hidden")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("a..b")]
    [InlineData("tab\tname")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a\"b")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("com1.backup")]
    [InlineData("LPT9")]
    [InlineData("aux .old")]
    public void RejectsSnapshotNames(string raw)
    {
        var error = Assert.Throws<WorkspaceImportException>(() => WorkspaceStore.ValidateSnapshotName(raw));
        Assert.Equal(new WorkspaceImportError.InvalidSnapshotName(raw), error.Error);
    }

    [Fact]
    public void RejectsSnapshotNamesLongerThan64Characters()
    {
        Assert.Equal(new string('가', 64), WorkspaceStore.ValidateSnapshotName(new string('가', 64)));
        Assert.Throws<WorkspaceImportException>(() => WorkspaceStore.ValidateSnapshotName(new string('a', 65)));
    }
}
