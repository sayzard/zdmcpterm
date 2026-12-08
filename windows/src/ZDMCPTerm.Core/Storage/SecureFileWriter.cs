namespace ZDMCPTerm.Core.Storage;

/// <summary>
/// Writes configuration files so a crash never leaves a half-written file: the data goes to a new temporary file
/// in the same directory, which then replaces the target.
/// </summary>
/// <remarks>
/// On Unix (tests on macOS) the directory is 0700 and the file 0600 from creation, as in the macOS app. On Windows
/// the files live under <c>%LOCALAPPDATA%</c>, whose inherited ACL already limits them to the user, SYSTEM and
/// Administrators, so no ACL is set here.
/// </remarks>
public static class SecureFileWriter
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void WriteAtomic(ReadOnlySpan<byte> data, string path)
    {
        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target) ?? throw new ArgumentException($"no directory in {path}", nameof(path));
        CreatePrivateDirectory(directory);

        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.tmp.{Guid.NewGuid():N}");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, PrivateFile);
            MoveIntoPlace(temp, target);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Resets the modes of an existing directory and file to 0700/0600 (no-op on Windows).</summary>
    public static void TightenPermissionsIfExists(string directory, string file)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            if (Directory.Exists(directory)) File.SetUnixFileMode(directory, PrivateDirectory);
            if (File.Exists(file)) File.SetUnixFileMode(file, PrivateFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort, as on macOS.
        }
    }

    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }
        Directory.CreateDirectory(directory, PrivateDirectory);
        try
        {
            File.SetUnixFileMode(directory, PrivateDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A directory we do not own (e.g. the parent of an export target) keeps its mode.
        }
    }

    /// <summary>
    /// Replaces <paramref name="target"/> with <paramref name="temp"/>. On Windows an antivirus or indexer can hold the
    /// target open for a moment, so a sharing failure is retried a few times before it is reported.
    /// </summary>
    private static void MoveIntoPlace(string temp, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 4 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(25 << attempt);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
