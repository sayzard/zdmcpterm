using System.Collections;
using System.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// Builds the command line and environment block that <c>CreateProcessW</c> takes. Pure string work, so it
/// is tested on every platform.
/// </summary>
public static class WindowsCommandLine
{
    /// <summary>
    /// Joins a program and its arguments into one command line that <c>CommandLineToArgvW</c> and the
    /// Microsoft C runtime split back into the same arguments.
    /// </summary>
    /// <remarks><c>cmd.exe</c> parses its own command line differently; callers that pass text to
    /// <c>cmd /c</c> must escape cmd's metacharacters themselves.</remarks>
    public static string Build(string program, IEnumerable<string> arguments)
    {
        var builder = new StringBuilder(QuoteArgument(program));
        foreach (var argument in arguments)
        {
            builder.Append(' ');
            builder.Append(QuoteArgument(argument));
        }
        return builder.ToString();
    }

    /// <summary>Quotes one argument when it needs quoting, doubling the backslashes that precede a quote.</summary>
    public static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return argument;

        var builder = new StringBuilder(argument.Length + 2);
        builder.Append('"');
        for (var i = 0; ; i++)
        {
            var backslashes = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                i++;
                backslashes++;
            }

            if (i == argument.Length)
            {
                // Backslashes before the closing quote are doubled so they stay literal.
                builder.Append('\\', backslashes * 2);
                break;
            }

            if (argument[i] == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(argument[i]);
            }
        }
        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// The current environment with <paramref name="overrides"/> applied (a null value removes the variable),
    /// as a <c>CREATE_UNICODE_ENVIRONMENT</c> block: <c>NAME=value\0</c> entries sorted case-insensitively,
    /// then one more <c>\0</c>.
    /// </summary>
    public static string BuildEnvironmentBlock(IEnumerable<KeyValuePair<string, string?>> overrides) =>
        BuildEnvironmentBlock(CurrentEnvironment(), overrides);

    public static string BuildEnvironmentBlock(
        IEnumerable<KeyValuePair<string, string>> baseEnvironment,
        IEnumerable<KeyValuePair<string, string?>> overrides)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in baseEnvironment) variables[name] = value;
        foreach (var (name, value) in overrides)
        {
            // Only the hidden per-drive variables ("=C:") may start with '='; no name may contain one after that.
            if (string.IsNullOrEmpty(name) || name.IndexOf('=', 1) >= 0)
                throw new ArgumentException($"invalid environment variable name: {name}", nameof(overrides));
            if (value is null) variables.Remove(name);
            else variables[name] = value;
        }

        var builder = new StringBuilder();
        foreach (var (name, value) in variables.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(name).Append('=').Append(value).Append('\0');
        }
        if (variables.Count == 0) builder.Append('\0');
        builder.Append('\0');
        return builder.ToString();
    }

    private static IEnumerable<KeyValuePair<string, string>> CurrentEnvironment()
    {
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value) yield return new(name, value);
        }
    }
}
