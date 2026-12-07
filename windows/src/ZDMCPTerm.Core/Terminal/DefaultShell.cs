namespace ZDMCPTerm.Core.Terminal;

/// <summary>The shell a local terminal runs when its profile names none.</summary>
public static class DefaultShell
{
    /// <summary>
    /// Windows: PowerShell 7 (<c>pwsh.exe</c> on PATH) if installed, else Windows PowerShell. Elsewhere (tests on
    /// macOS): <c>$SHELL</c>, else <c>/bin/zsh</c>, as the macOS app does.
    /// </summary>
    public static string Path()
    {
        if (!OperatingSystem.IsWindows())
        {
            var shell = Environment.GetEnvironmentVariable("SHELL");
            return string.IsNullOrEmpty(shell) ? "/bin/zsh" : shell;
        }
        var pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => System.IO.Path.Combine(dir.Trim(), "pwsh.exe"))
            .FirstOrDefault(File.Exists);
        return pwsh ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
    }
}
