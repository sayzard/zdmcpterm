using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/PastedImageStagingTests.swift</c>, with the cases Windows adds.</summary>
public sealed class PastedImageStagingTests
{
    private static string[] FileNames(string directory) =>
        [.. Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    [Fact]
    public void StagedImageIsPrivateAndKeepsItsBytes()
    {
        // On Windows the files are private because of where they are: the ACL the app's folder under
        // %LOCALAPPDATA% inherits. So the test stages there, not in %TEMP%.
        using var parent = OperatingSystem.IsWindows() ? new TempDirectory(LocalAppDataTestRoot) : new TempDirectory();
        var directory = Path.Combine(parent.Path, "paste");
        byte[] bytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        var path = PastedImageStaging.Stage(bytes, "png", directory);

        Assert.Equal(directory, Path.GetDirectoryName(path));
        Assert.Equal(".png", Path.GetExtension(path));
        Assert.StartsWith("clipboard-", Path.GetFileName(path), StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        if (OperatingSystem.IsWindows())
        {
            AssertOnlyUserSystemAndAdministrators(path);
            AssertOnlyUserSystemAndAdministrators(directory);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        }
    }

    [Fact]
    public void PastingTheSameImageAgainReusesItsFile()
    {
        using var temp = new TempDirectory();

        var first = PastedImageStaging.Stage([1, 2, 3], "png", temp.Path);
        var again = PastedImageStaging.Stage([1, 2, 3], "png", temp.Path);
        var other = PastedImageStaging.Stage([4, 5, 6], "png", temp.Path);

        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.Equal(2, FileNames(temp.Path).Length);
        Assert.Equal([4, 5, 6], File.ReadAllBytes(other));
    }

    [Fact]
    public void StagingRemovesFilesOlderThanADay()
    {
        using var temp = new TempDirectory();
        var now = DateTimeOffset.UtcNow;

        var old = PastedImageStaging.Stage([1], "png", temp.Path, now - PastedImageStaging.StaleFileAge - TimeSpan.FromSeconds(60));
        var recent = PastedImageStaging.Stage([2], "png", temp.Path, now - TimeSpan.FromSeconds(60));
        PastedImageStaging.Stage([3], "png", temp.Path, now);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public void PastingAnOldImageAgainKeepsItFromTheNextSweep()
    {
        using var temp = new TempDirectory();
        var now = DateTimeOffset.UtcNow;

        var path = PastedImageStaging.Stage([7], "png", temp.Path, now - PastedImageStaging.StaleFileAge + TimeSpan.FromSeconds(60));
        PastedImageStaging.Stage([7], "png", temp.Path, now);
        PastedImageStaging.Stage([8], "png", temp.Path, now + TimeSpan.FromSeconds(120));

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void RemoveAllFilesEmptiesTheDirectory()
    {
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Path, "paste");
        PastedImageStaging.Stage([1], "png", directory);
        PastedImageStaging.Stage([2], "jpg", directory);

        PastedImageStaging.RemoveAllFiles(directory);

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void ShellEscapingMatchesWhatATypedPathNeeds()
    {
        Assert.Equal("/tmp/zdmcpterm-paste/clipboard-1.png", PastedImageStaging.ShellEscaped("/tmp/zdmcpterm-paste/clipboard-1.png"));
        Assert.Equal("/Users/a\\ b/it\\'s\\ \\(1\\).png", PastedImageStaging.ShellEscaped("/Users/a b/it's (1).png"));
    }

    // Windows port.

    [Fact]
    public void DefaultDirectoryIsInTheAppFolderOnWindows()
    {
        var expected = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm", "paste")
            : Path.Combine(Path.GetTempPath(), "zdmcpterm-paste");
        Assert.Equal(expected, PastedImageStaging.DefaultDirectory);
    }

    [Fact]
    public void TheSweepKeepsHiddenFiles()
    {
        using var temp = new TempDirectory();
        var old = DateTime.UtcNow - PastedImageStaging.StaleFileAge - TimeSpan.FromHours(1);
        var partial = Path.Combine(temp.Path, ".clipboard-0.png.tmp.0");
        File.WriteAllBytes(partial, [0]);
        File.SetLastWriteTimeUtc(partial, old);
        var hidden = Path.Combine(temp.Path, "hidden.png");
        File.WriteAllBytes(hidden, [0]);
        File.SetLastWriteTimeUtc(hidden, old);
        if (OperatingSystem.IsWindows()) File.SetAttributes(hidden, FileAttributes.Hidden);
        var stale = Path.Combine(temp.Path, "stale.png");
        File.WriteAllBytes(stale, [0]);
        File.SetLastWriteTimeUtc(stale, old);

        PastedImageStaging.Stage([9], "png", temp.Path);

        Assert.True(File.Exists(partial));
        Assert.Equal(OperatingSystem.IsWindows(), File.Exists(hidden));
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void RemoveAllFilesSkipsAFileAnotherProgramHasOpen()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows refuses to delete an open file; macOS does not");
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.Path, "paste");
        var open = PastedImageStaging.Stage([1], "png", directory);
        var closed = PastedImageStaging.Stage([2], "png", directory);

        using (new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            PastedImageStaging.RemoveAllFiles(directory);
            Assert.True(File.Exists(open));
            Assert.False(File.Exists(closed));

            // The sweep skips it the same way.
            PastedImageStaging.Stage([3], "png", directory, DateTimeOffset.UtcNow + PastedImageStaging.StaleFileAge * 2);
            Assert.True(File.Exists(open));
        }

        PastedImageStaging.RemoveAllFiles(directory);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void RemovesLinksWithoutTouchingWhatTheyPointTo()
    {
        using var temp = new TempDirectory();
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "keep.png");
        File.WriteAllBytes(keep, [1]);

        var directory = Path.Combine(temp.Path, "paste");
        PastedImageStaging.Stage([2], "png", directory);
        var linkedDirectory = Path.Combine(directory, "linked-dir");
        var linkedFile = Path.Combine(directory, "linked.png");
        var linkedParent = Path.Combine(temp.Path, "paste-link");
        try
        {
            Directory.CreateSymbolicLink(linkedDirectory, outside);
            File.CreateSymbolicLink(linkedFile, keep);
            Directory.CreateSymbolicLink(linkedParent, outside);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"cannot create symbolic links here (Windows needs Developer Mode): {e.Message}");
        }

        PastedImageStaging.RemoveAllFiles(directory);
        Assert.False(Directory.Exists(directory));
        Assert.True(File.Exists(keep));

        // The staging directory itself is a link: the link goes, the folder it points to stays as it was.
        PastedImageStaging.RemoveAllFiles(linkedParent);
        Assert.False(Path.Exists(linkedParent));
        Assert.Equal(["keep.png"], FileNames(outside));
    }

    /// <summary><c>%LOCALAPPDATA%\zdmcpterm-tests</c>: where Windows tests put files that must get the app folder's ACL.</summary>
    private static string LocalAppDataTestRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm-tests");

    [SupportedOSPlatform("windows")]
    private static void AssertOnlyUserSystemAndAdministrators(string path)
    {
        SecurityIdentifier[] allowed =
        [
            WindowsIdentity.GetCurrent().User!,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        ];
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .ToList();
        Assert.NotEmpty(rules);
        var others = rules.Where(rule => !allowed.Contains(rule.IdentityReference)).Select(rule => $"{rule.IdentityReference} {rule.FileSystemRights}");
        Assert.Empty(others);
    }
}
