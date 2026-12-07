using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.SSH;

/// <summary>
/// Port of the macOS <c>SSHConfigParser</c>: the concrete <c>Host</c> aliases of an OpenSSH client configuration,
/// for importing them as terminals. The first value of each option wins, as in OpenSSH; wildcard and negated
/// patterns and <c>Match</c> blocks are skipped.
/// </summary>
/// <remarks>
/// Text is handled as Swift handles it: characters are grapheme clusters, lines end at any of Foundation's
/// <c>.newlines</c>, and aliases that are canonically equal are one alias. A file is read as Foundation reads it:
/// strict UTF-8 (a file with invalid UTF-8 gives no hosts), with a leading byte order mark dropped.
/// </remarks>
public static class SSHConfigParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary><c>%USERPROFILE%\.ssh\config</c> (<c>~/.ssh/config</c>), where Windows' OpenSSH client reads it.</summary>
    public static string DefaultConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    public static IReadOnlyList<SSHConfigHostEntry> ParseDefaultConfig() => ParseFile(DefaultConfigPath);

    /// <summary>The hosts in a file and the files it includes; none when it cannot be read.</summary>
    public static IReadOnlyList<SSHConfigHostEntry> ParseFile(string path) =>
        ParseFile(path, new HashSet<string>(ExecutablePath.PathComparer));

    /// <summary>
    /// The hosts in <paramref name="content"/>. <c>Include</c> lines are followed only with a
    /// <paramref name="baseDirectory"/>: relative patterns are resolved against it, as macOS resolves them against
    /// the including file's directory.
    /// </summary>
    public static IReadOnlyList<SSHConfigHostEntry> Parse(string content, string? baseDirectory = null) =>
        Parse(content, baseDirectory, new HashSet<string>(ExecutablePath.PathComparer));

    private static List<SSHConfigHostEntry> ParseFile(string path, HashSet<string> visitedPaths)
    {
        string canonical;
        string content;
        try
        {
            canonical = Path.GetFullPath(path);
            if (visitedPaths.Contains(canonical)) return [];
            var bytes = File.ReadAllBytes(canonical);
            var start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            content = StrictUtf8.GetString(bytes, start, bytes.Length - start);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or DecoderFallbackException)
        {
            return [];
        }
        // Each include branch gets its own copy, as macOS passes the set by value.
        var visited = new HashSet<string>(visitedPaths, visitedPaths.Comparer) { canonical };
        return Parse(content, Path.GetDirectoryName(canonical), visited);
    }

    private static List<SSHConfigHostEntry> Parse(string content, string? baseDirectory, HashSet<string> visitedPaths)
    {
        List<string> orderedAliases = [];
        var entriesByAlias = new Dictionary<string, SSHConfigHostEntry>(SwiftText.Canonical);
        List<string> activeAliases = [];

        void SetFirst(Func<SSHConfigHostEntry, bool> isUnset, Func<SSHConfigHostEntry, SSHConfigHostEntry> set)
        {
            foreach (var alias in activeAliases)
            {
                if (entriesByAlias.TryGetValue(alias, out var entry) && isUnset(entry)) entriesByAlias[alias] = set(entry);
            }
        }

        foreach (var rawLine in SwiftText.SplitNewlines(content))
        {
            var trimmed = SwiftText.TrimWhitespaces(StripComment(rawLine));
            if (trimmed.Length == 0) continue;

            var (keyword, value) = SplitKeyValue(trimmed);
            if (keyword.Length == 0 || value.Length == 0) continue;

            switch (SwiftText.Lower(keyword))
            {
                case "include":
                    if (baseDirectory is null) break;
                    foreach (var pattern in SplitArguments(value))
                    {
                        foreach (var included in ExpandIncludePaths(pattern, baseDirectory))
                        {
                            foreach (var entry in ParseFile(included, visitedPaths))
                            {
                                if (entriesByAlias.TryAdd(entry.Alias, entry)) orderedAliases.Add(entry.Alias);
                            }
                        }
                    }
                    break;

                case "match":
                    // Options in a Match block do not belong to the Host entries above it.
                    activeAliases = [];
                    break;

                case "host":
                    activeAliases = [.. SplitArguments(value).Where(IsConcreteHostAlias)];
                    foreach (var alias in activeAliases)
                    {
                        if (entriesByAlias.TryAdd(alias, new SSHConfigHostEntry { Alias = alias })) orderedAliases.Add(alias);
                    }
                    break;

                case "hostname":
                {
                    var cleaned = Unquote(value);
                    SetFirst(entry => entry.HostName is null, entry => entry with { HostName = cleaned });
                    break;
                }

                case "user":
                {
                    var cleaned = Unquote(value);
                    SetFirst(entry => entry.User is null, entry => entry with { User = cleaned });
                    break;
                }

                case "port":
                    if (TryParseSwiftInt(Unquote(value), out var port))
                    {
                        SetFirst(entry => entry.Port is null, entry => entry with { Port = port });
                    }
                    break;

                case "identityfile":
                {
                    var cleaned = Unquote(value);
                    SetFirst(entry => entry.IdentityFile is null, entry => entry with { IdentityFile = cleaned });
                    break;
                }

                case "proxyjump":
                {
                    var cleaned = Unquote(value);
                    SetFirst(entry => entry.ProxyJump is null, entry => entry with { ProxyJump = cleaned });
                    break;
                }
            }
        }

        return [.. orderedAliases.Select(alias => entriesByAlias[alias])];
    }

    private static bool IsConcreteHostAlias(string pattern) =>
        pattern.Length > 0 && !StartsWithCharacter(pattern, "!") && !pattern.Contains('*') && !pattern.Contains('?');

    /// <summary>Everything before a <c>#</c> outside double quotes.</summary>
    private static string StripComment(string line)
    {
        var inQuotes = false;
        var result = new StringBuilder(line.Length);
        foreach (var character in SwiftText.Characters(line))
        {
            if (character == "\"") inQuotes = !inQuotes;
            else if (character == "#" && !inQuotes) break;
            result.Append(character);
        }
        return result.ToString();
    }

    /// <summary>The keyword up to the first space, tab or <c>=</c>, and the rest (OpenSSH allows <c>Key=value</c>).</summary>
    private static (string Keyword, string Value) SplitKeyValue(string line)
    {
        var key = new StringBuilder();
        var consumed = 0;
        foreach (var character in SwiftText.Characters(line))
        {
            if (character is "=" or " " or "\t") break;
            key.Append(character);
            consumed += character.Length;
        }
        var rest = SwiftText.TrimWhitespaces(line[consumed..]);
        if (StartsWithCharacter(rest, "=")) rest = SwiftText.TrimWhitespaces(rest[1..]);
        return (key.ToString(), rest);
    }

    /// <summary>Words separated by spaces and tabs; double quotes group words and are removed.</summary>
    private static List<string> SplitArguments(string value)
    {
        List<string> arguments = [];
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var character in SwiftText.Characters(value))
        {
            if (character == "\"")
            {
                inQuotes = !inQuotes;
            }
            else if (character is " " or "\t" && !inQuotes)
            {
                if (current.Length > 0)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(character);
            }
        }
        if (current.Length > 0) arguments.Add(current.ToString());
        return arguments;
    }

    private static string Unquote(string text)
    {
        var trimmed = SwiftText.TrimWhitespaces(text);
        return StartsWithCharacter(trimmed, "\"") && EndsWithCharacter(trimmed, "\"") && SwiftText.Count(trimmed) >= 2
            ? trimmed[1..^1]
            : trimmed;
    }

    private static bool StartsWithCharacter(string text, string character) =>
        text.Length > 0 && StringInfo.GetNextTextElement(text) == character;

    private static bool EndsWithCharacter(string text, string character) =>
        text.EndsWith(character, StringComparison.Ordinal) && SwiftText.Characters(text).Last() == character;

    /// <summary>
    /// Swift's <c>Int(String)</c>: an optional <c>+</c> or <c>-</c> and ASCII digits, nothing else. A value
    /// outside 32 bits (which Swift's 64-bit <c>Int</c> would keep) counts as not a number.
    /// </summary>
    private static bool TryParseSwiftInt(string text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    /// <summary>The files an <c>Include</c> pattern names: one path, or the matches of a <c>*</c> in its last part.</summary>
    private static List<string> ExpandIncludePaths(string pattern, string baseDirectory)
    {
        string expanded;
        if (pattern.StartsWith("~/", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && pattern.StartsWith(@"~\", StringComparison.Ordinal)))
        {
            expanded = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + pattern[1..];
        }
        else if (Path.IsPathRooted(pattern))
        {
            expanded = pattern;
        }
        else
        {
            expanded = Path.Join(baseDirectory, pattern);
        }

        try
        {
            if (!expanded.Contains('*')) return Path.Exists(expanded) ? [expanded] : [];

            var parent = Path.GetDirectoryName(expanded);
            if (string.IsNullOrEmpty(parent)) return [];
            var regex = new Regex("^" + Regex.Escape(Path.GetFileName(expanded)).Replace(@"\*", ".*", StringComparison.Ordinal) + "$",
                RegexOptions.CultureInvariant);
            return [.. Directory.EnumerateFileSystemEntries(parent)
                .Where(entry => regex.IsMatch(Path.GetFileName(entry)))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }
}
