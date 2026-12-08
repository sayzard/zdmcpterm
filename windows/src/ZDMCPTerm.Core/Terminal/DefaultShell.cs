namespace ZDMCPTerm.Core.Terminal;

/// <summary>The shell a local terminal runs when its profile names none.</summary>
public static class DefaultShell
{
    /// <summary>
    /// Windows: PowerShell 7 (<c>pwsh.exe</c>, found as <see cref="ExecutablePath.Resolve"/> finds a bare name) if
    /// installed, else Windows PowerShell. Elsewhere (tests on macOS): <c>$SHELL</c>, else <c>/bin/zsh</c>, as the
    /// macOS app does.
    /// </summary>
    public static string Path()
    {
        if (!OperatingSystem.IsWindows())
        {
            var shell = Environment.GetEnvironmentVariable("SHELL");
            return string.IsNullOrEmpty(shell) ? "/bin/zsh" : shell;
        }
        return ExecutablePath.Resolve("pwsh.exe")
            ?? System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    }
}
