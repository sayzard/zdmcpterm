using System.Buffers;
using System.Text;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>How a local shell reads a pasted path.</summary>
public enum LocalShellSyntax
{
    /// <summary>cmd.exe and anything not recognized: double quotes around a path that needs them.</summary>
    Cmd,

    /// <summary>Windows PowerShell and PowerShell 7: single quotes, a quote inside doubled.</summary>
    PowerShell,

    /// <summary>Git Bash, WSL and other POSIX shells: single quotes, a quote inside written <c>'\''</c>.</summary>
    Posix,
}

/// <summary>
/// Text for files dropped on a terminal, typed as a paste: the macOS app pastes paths shell-escaped (Ghostty), and
/// this is the Windows equivalent for the shell a local terminal runs (docs/WINDOWS_PORT.ko.md, 55).
/// </summary>
public static class DroppedPaths
{
    /// <summary>Characters that make cmd split or interpret a path (a path can never hold <c>"</c>).</summary>
    private static readonly SearchValues<char> CmdSensitive = SearchValues.Create(" \t&()[]{}^=;!'+,`~%");

    /// <summary>Characters PowerShell interprets in a bare word, with its typographic quotes.</summary>
    private static readonly SearchValues<char> PowerShellSensitive = SearchValues.Create(" \t'\"`$&(){}[];,@#<>|‘’‚‛“”„");

    private static readonly SearchValues<char> PosixSensitive = SearchValues.Create("\\ ()[]{}<>\"'`!#$&;|*?\t~=%");

    /// <summary>The syntax of the shell at <paramref name="shellPath"/>, by its file name (either separator, on any OS).</summary>
    public static LocalShellSyntax SyntaxOf(string? shellPath)
    {
        var file = (shellPath ?? "")[((shellPath ?? "").LastIndexOfAny(['\\', '/']) + 1)..];
        var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        return name switch
        {
            "powershell" or "pwsh" or "pwsh-preview" => LocalShellSyntax.PowerShell,
            "bash" or "sh" or "zsh" or "fish" or "wsl" or "dash" or "ksh" => LocalShellSyntax.Posix,
            _ => LocalShellSyntax.Cmd,
        };
    }

    /// <summary>The paths as one line for <paramref name="syntax"/>, space-separated; paths with control characters are left out.</summary>
    public static string Text(IEnumerable<string> paths, LocalShellSyntax syntax) =>
        string.Join(" ", paths.Where(path => path.Length > 0 && !SwiftText.ContainsControl(path)).Select(path => Quoted(path, syntax)));

    public static string Quoted(string path, LocalShellSyntax syntax) => syntax switch
    {
        LocalShellSyntax.PowerShell when path.AsSpan().IndexOfAny(PowerShellSensitive) >= 0 =>
            "'" + DoubledPowerShellQuotes(path) + "'",
        LocalShellSyntax.Posix when path.AsSpan().IndexOfAny(PosixSensitive) >= 0 =>
            "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'",
        LocalShellSyntax.Cmd when path.AsSpan().IndexOfAny(CmdSensitive) >= 0 => "\"" + path + "\"",
        _ => path,
    };

    /// <summary>
    /// The bytes a paste sends: the text without control characters, between <c>ESC [200~</c> and <c>ESC [201~</c>
    /// when the program turned on bracketed paste (mode 2004), so it knows the text was pasted, not typed.
    /// </summary>
    public static byte[] PasteBytes(string text, bool bracketed)
    {
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray());
        return Encoding.UTF8.GetBytes(bracketed ? $"\u001b[200~{clean}\u001b[201~" : clean);
    }

    private static string DoubledPowerShellQuotes(string path)
    {
        var builder = new StringBuilder(path.Length + 4);
        foreach (var c in path)
        {
            // PowerShell takes each of these as a single quote; doubling one keeps it as a character.
            if (c is '\'' or '‘' or '’' or '‚' or '‛') builder.Append(c);
            builder.Append(c);
        }
        return builder.ToString();
    }
}
