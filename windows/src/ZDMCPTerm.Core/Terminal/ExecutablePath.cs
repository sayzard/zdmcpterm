namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// Turns a program name or path into the absolute path of the file that will run, so the trust check and the launch
/// judge the same file. <c>CreateProcess</c> given a bare name looks in the app's directory and the current
/// directory before PATH, which would run a planted <c>ssh.exe</c> or <c>pwsh.exe</c>; every launch passes the
/// resolved path instead.
/// </summary>
public static class ExecutablePath
{
    /// <summary>
    /// The absolute path of an existing file for <paramref name="nameOrPath"/>, or <c>null</c>.
    /// <list type="bullet">
    /// <item>An absolute path is taken as it is (normalised).</item>
    /// <item>A bare name is looked up in the system directories (Windows) and then in the absolute PATH entries;
    /// relative PATH entries and the current directory are skipped. On Windows <c>.exe</c> is added to a name
    /// without an extension, as <c>CreateProcess</c> does.</item>
    /// <item>A relative path (<c>.\x.exe</c>, <c>bin/sh</c>, <c>C:x.exe</c>) is refused: relative to what would
    /// depend on the app's current directory.</item>
    /// </list>
    /// The value is one program, never a command line: <c>"pwsh -NoLogo"</c> names a file that does not exist.
    /// </summary>
    public static string? Resolve(string nameOrPath)
    {
        if (nameOrPath.Length == 0 || nameOrPath.Contains('\0')) return null;
        try
        {
            if (Path.IsPathFullyQualified(nameOrPath))
            {
                var full = Path.GetFullPath(nameOrPath);
                return File.Exists(full) ? full : null;
            }
            if (HasDirectoryPart(nameOrPath)) return null;

            var fileName = OperatingSystem.IsWindows() && !Path.HasExtension(nameOrPath) ? nameOrPath + ".exe" : nameOrPath;
            foreach (var directory in SearchDirectories())
            {
                var candidate = Path.Join(directory, fileName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            return null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// The OpenSSH client: Windows' own <c>System32\OpenSSH\ssh.exe</c> first, then <c>ssh</c> found as
    /// <see cref="Resolve"/> finds a bare name.
    /// </summary>
    public static string? Ssh()
    {
        if (OperatingSystem.IsWindows())
        {
            var bundled = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
            if (File.Exists(bundled)) return bundled;
        }
        return Resolve("ssh");
    }

    /// <summary>Path spellings ignore case on Windows.</summary>
    internal static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool HasDirectoryPart(string name) =>
        name.Contains(Path.DirectorySeparatorChar)
        || name.Contains(Path.AltDirectorySeparatorChar)
        || (OperatingSystem.IsWindows() && name.Contains(Path.VolumeSeparatorChar));

    private static IEnumerable<string> SearchDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Environment.SystemDirectory;
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // Windows allows quoted entries ("C:\Program Files\x").
            var directory = entry.Trim().Trim('"');
            if (directory.Length > 0 && Path.IsPathFullyQualified(directory)) yield return directory;
        }
    }
}
