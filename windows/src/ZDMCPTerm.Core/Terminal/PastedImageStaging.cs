using System.Buffers;
using System.Security.Cryptography;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// Port of the macOS <c>PastedImageStaging</c>: writes an image pasted into a terminal to a file, so the program in
/// the terminal (Claude Code attaches a pasted image path as an image) gets a path it can open.
/// </summary>
/// <remarks>
/// Files are named after their content, so pasting the same image again reuses its file. The app empties the
/// directory when it starts and quits; while it runs, files older than <see cref="StaleFileAge"/> go whenever
/// another image is staged. Only the user may read the files: on Windows the default directory is in the app's
/// folder under <c>%LOCALAPPDATA%</c>, whose inherited ACL allows only the user, SYSTEM and Administrators (as for
/// <c>workspace.json</c>); <c>%TEMP%</c> is not used because it can point to a shared folder. Elsewhere (tests on
/// macOS) it is the temp directory, with modes 0700 and 0600 as on macOS.
/// </remarks>
public static class PastedImageStaging
{
    public static readonly TimeSpan StaleFileAge = TimeSpan.FromHours(24);

    public static string DefaultDirectory => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm", "paste")
        : Path.Combine(Path.GetTempPath(), "zdmcpterm-paste");

    /// <summary>The characters a POSIX shell would otherwise interpret in a word: the set Ghostty escapes for a dropped file.</summary>
    private static readonly SearchValues<char> ShellSensitive = SearchValues.Create("\\ ()[]{}<>\"'`!#$&;|*?\t");

    /// <summary>
    /// The path of a file in <paramref name="directory"/> (default <see cref="DefaultDirectory"/>) that holds
    /// <paramref name="data"/>. An image staged before is reused and its time refreshed. Files older than
    /// <see cref="StaleFileAge"/> are removed first, each one only if no other program has it open.
    /// </summary>
    public static string Stage(ReadOnlySpan<byte> data, string fileExtension, string? directory = null, DateTimeOffset? now = null)
    {
        directory = Path.GetFullPath(directory ?? DefaultDirectory);
        var time = (now ?? DateTimeOffset.UtcNow).UtcDateTime;
        RemoveFiles(directory, time - StaleFileAge);

        var path = FilePath(data, fileExtension, directory);
        if (!File.Exists(path)) SecureFileWriter.WriteAtomic(data, path);
        // Pasted again: keep it out of the next sweep.
        File.SetLastWriteTimeUtc(path, time);
        return path;
    }

    /// <summary>Removes the directory with every staged image in it, skipping a file another program has open.</summary>
    public static void RemoveAllFiles(string? directory = null)
    {
        var info = new DirectoryInfo(directory ?? DefaultDirectory);
        try
        {
            if (!info.Exists) return;
            if (info.LinkTarget is not null)
            {
                // A link to a directory elsewhere: remove the link, never what it points to.
                info.Delete();
                return;
            }
            foreach (var entry in info.EnumerateFileSystemInfos()) TryDelete(entry);
            info.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort, as on macOS.
        }
    }

    /// <summary>
    /// The path as typed at a POSIX shell prompt, with shell-sensitive characters backslash-escaped. It doubles
    /// every backslash, so it is wrong for a Windows path in cmd or PowerShell; what to paste there is decided when
    /// paste is wired into the UI, against the program that receives it.
    /// </summary>
    public static string ShellEscaped(string path)
    {
        if (path.AsSpan().IndexOfAny(ShellSensitive) < 0) return path;
        var result = new System.Text.StringBuilder(path.Length + 8);
        foreach (var c in path)
        {
            if (ShellSensitive.Contains(c)) result.Append('\\');
            result.Append(c);
        }
        return result.ToString();
    }

    /// <summary><c>clipboard-</c> and the first 16 bytes of the SHA-256 of the data in lower-case hex.</summary>
    internal static string FilePath(ReadOnlySpan<byte> data, string fileExtension, string directory) =>
        Path.Combine(directory, $"clipboard-{Convert.ToHexStringLower(SHA256.HashData(data).AsSpan(0, 16))}.{fileExtension}");

    /// <summary>Removes entries last written before <paramref name="cutoffUtc"/>; hidden ones (such as a write in progress) stay.</summary>
    internal static void RemoveFiles(string directory, DateTime cutoffUtc)
    {
        List<FileSystemInfo> entries;
        try
        {
            entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos()];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var entry in entries)
        {
            if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.Hidden)) continue;
            if (entry.LastWriteTimeUtc < cutoffUtc) TryDelete(entry);
        }
    }

    private static void TryDelete(FileSystemInfo entry)
    {
        try
        {
            // A link inside is removed as a link (Directory.Delete does not follow it).
            if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
            else entry.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Open in another program (Windows refuses to delete it); the next sweep tries again.
        }
    }
}
