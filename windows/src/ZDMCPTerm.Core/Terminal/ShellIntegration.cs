using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// Makes a local shell mark its commands with OSC 133, so <c>run_command</c> knows when a command ended and with which
/// exit code. The Windows counterpart of the macOS <c>ShellIntegration</c>.
/// </summary>
/// <remarks>
/// <para>Nothing in the user's startup files changes:</para>
/// <list type="bullet">
/// <item>PowerShell: a <c>-Command</c> that runs after the profile and wraps <c>PSConsoleHostReadLine</c>, the function
/// PSReadLine reads a command line with, so a prompt set later keeps the marks. Without PSReadLine (a screen reader is
/// on) or in constrained language mode it wraps the prompt function instead.</item>
/// <item>cmd: marks around the prompt in <c>PROMPT</c>. cmd cannot report an exit code.</item>
/// <item>Git Bash: <c>PROMPT_COMMAND</c> and <c>PS0</c>, as on macOS.</item>
/// </list>
/// <para>No <c>A</c> mark is sent: the terminal engine starts a new line at one when the cursor is not in the first
/// column, and the pseudoconsole would not know of it.</para>
/// </remarks>
public static class ShellIntegration
{
    /// <summary>
    /// The <c>B</c> mark of a shell that cannot mark a command's start: a private option tells
    /// <see cref="ShellActivityTracker"/> that the next line break, which Enter shows, is the start.
    /// </summary>
    internal const string PromptEndAwaitingLine = "133;B;zdmcpterm=line";

    /// <summary>
    /// Sets <c>$mark</c> to the mark for the command that just ended. <c>$?</c> is read first, since any statement
    /// changes it, and is put back for what runs next. A failed cmdlet leaves <c>$LASTEXITCODE</c> from an earlier
    /// program, so it counts as 1.
    /// </summary>
    private const string PowerShellEndMark =
        "$ok = $?; $code = $global:LASTEXITCODE; "
        + "Microsoft.PowerShell.Core\\Set-StrictMode -Off; "
        + "if ($ok) { $code = 0 } else { "
        + "$last = Get-History -Count 1; "
        + "if (-not $code -or ($last -and $Error.Count -and $Error[0].InvocationInfo.HistoryId -eq $last.Id)) { $code = 1 } }; "
        + "$mark = '{0}]133;D;{1}{2}' -f [char]27, $code, [char]7; ";

    private const string PowerShellRestoreStatus = "if (-not $ok) { Write-Error 'failed' -ErrorAction Ignore }; ";

    /// <summary>No double quotes, which would need escaping on the command line.</summary>
    internal const string PowerShellCommand =
        "if ($function:PSConsoleHostReadLine -and $ExecutionContext.SessionState.LanguageMode -eq 'FullLanguage') { "
        + "$global:__zdmcptermReadLine = $function:PSConsoleHostReadLine; "
        + "function global:PSConsoleHostReadLine { "
        + PowerShellEndMark
        + "[Console]::Write($mark); "
        + PowerShellRestoreStatus
        + "$line = & $global:__zdmcptermReadLine; "
        + "[Console]::Write(('{0}]133;C{1}' -f [char]27, [char]7)); "
        + "$line } } else { "
        + "$global:__zdmcptermPrompt = $function:prompt; "
        + "function global:prompt { "
        + PowerShellEndMark
        + PowerShellRestoreStatus
        + "$prompt = [string](& $global:__zdmcptermPrompt); "
        + "if (-not $prompt) { $prompt = 'PS>' }; "
        + "$mark + $prompt + ('{0}]" + PromptEndAwaitingLine + "{1}' -f [char]27, [char]7) } }";

    internal const string BashPromptCommand =
        "__zdmcpterm_status=$?; export -n PROMPT_COMMAND PS0; "
        + @"printf '\033]133;D;%s\007' ""$__zdmcpterm_status""; "
        + @"[ ""$__zdmcpterm_status"" = 0 ] || (exit ""$__zdmcpterm_status"")";

    /// <summary><paramref name="spec"/> with the marks turned on, or null for a program this has no integration for.</summary>
    public static ProcessLaunchSpec? Applied(ProcessLaunchSpec spec)
    {
        // Only a plain shell; the builder gives a local shell no arguments on Windows.
        if (spec.Arguments.Count > 0) return null;
        var environment = new Dictionary<string, string>(spec.Environment, ExecutablePath.PathComparer);
        switch (SwiftText.Lower(Path.GetFileName(spec.Executable)))
        {
            case "pwsh.exe" or "powershell.exe":
                return spec with { Arguments = ["-NoExit", "-Command", PowerShellCommand] };
            case "cmd.exe":
                var prompt = environment.GetValueOrDefault("PROMPT") is { Length: > 0 } own ? own : "$P$G";
                environment["PROMPT"] = $@"$e]133;D$e\{prompt}$e]{PromptEndAwaitingLine}$e\";
                return spec with { Environment = environment };
            // The bash.exe in the system folder runs WSL, which does not pass these variables on.
            case "bash.exe" or "sh.exe" when !IsInSystemDirectory(spec.Executable):
                var inherited = SSHCommandBuilder.NonEmpty(environment.GetValueOrDefault("PROMPT_COMMAND")) is { } command ? $"; {command}" : "";
                environment["PROMPT_COMMAND"] = BashPromptCommand + inherited;
                environment["PS0"] = @"\e]133;C\a" + environment.GetValueOrDefault("PS0");
                return spec with { Environment = environment };
            default:
                return null;
        }
    }

    private static bool IsInSystemDirectory(string executable) =>
        ExecutablePath.PathComparer.Equals(Path.GetDirectoryName(executable), Environment.SystemDirectory);
}
