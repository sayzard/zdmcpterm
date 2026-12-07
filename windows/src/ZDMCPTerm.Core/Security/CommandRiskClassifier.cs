using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Security;

/// <summary>What an MCP write may do: run, ask the user first, or never run.</summary>
public abstract record CommandRiskEvaluation
{
    private CommandRiskEvaluation()
    {
    }

    public sealed record Safe : CommandRiskEvaluation;

    public sealed record RequiresConfirmation(ValueList<string> Reasons) : CommandRiskEvaluation;

    public sealed record Blocked(string Reason) : CommandRiskEvaluation;
}

/// <summary>
/// Port of the macOS <c>CommandRiskClassifier</c>: the same decision order and reasons, with three deliberate
/// differences.
/// <list type="bullet">
/// <item>A user pattern that cannot be checked (not valid .NET regex syntax, or slower than
/// <see cref="MatchTimeout"/>) counts as a match: a blocked pattern blocks, a confirmation pattern asks. macOS
/// skips a pattern it cannot compile, so a mistyped blocked pattern blocks nothing.</item>
/// <item><see cref="MCPSecurityPolicy.WindowsDangerousPatterns"/> are checked as well as the POSIX list.</item>
/// <item>A pattern matches if it matches any of three forms of the command (<see cref="Forms"/>): as sent, with its
/// line breaks turned into <c>\n</c>, and with continued lines joined. .NET only treats <c>\n</c> as a line break
/// for <c>^</c>, <c>$</c> and <c>.</c>; ICU (macOS) also treats <c>\r</c>, <c>\r\n</c> and U+2028 as one, so
/// without the second form <c>(?m)^rm</c> would miss <c>"echo\rrm -rf /"</c> here. The patterns stop at a line
/// break, so without the third they would miss a flag on a continuation line, the way agents often split a long
/// command.</item>
/// </list>
/// </summary>
public static class CommandRiskClassifier
{
    /// <summary>How long one pattern may take on one command before it counts as a match.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private const int MaxCachedUserPatterns = 256;

    /// <summary>What <see cref="string.ReplaceLineEndings(string)"/> treats as a line break, besides <c>\n</c>.</summary>
    private const string LineBreaks = "\r\f\u0085\u2028\u2029";

    private static readonly (string Name, Regex Regex)[] BuiltInPatterns =
    [
        .. MCPSecurityPolicy.DefaultDangerousPatterns.Concat(MCPSecurityPolicy.WindowsDangerousPatterns)
            .Select(pattern => (pattern.Name, new Regex(pattern.Pattern, Options, MatchTimeout))),
    ];

    /// <summary>
    /// A line break after a continuation character (a backtick in PowerShell, a caret in cmd, a backslash in POSIX
    /// shells), which goes too, after a pipe, or before a pipe that starts the next line.
    /// </summary>
    private static readonly Regex LineContinuation =
        new(@"[`^\\][ \t]*\n|(?<=\|)[ \t]*\n|\n(?=[ \t]*\|)", Options, Regex.InfiniteMatchTimeout);

    /// <summary>Compiled user patterns, and <c>null</c> for those that do not compile.</summary>
    private static readonly ConcurrentDictionary<string, Regex?> UserPatterns = new(StringComparer.Ordinal);

    public static CommandRiskEvaluation Evaluate(
        string toolName,
        string? command,
        TerminalKind? targetKind,
        bool isBroadcast,
        MCPAccessLevel effectiveAccess,
        MCPSecurityPolicy policy,
        bool hasTemporaryApproval = false,
        IReadOnlyList<string>? extraRiskReasons = null)
    {
        // 1. A read-only terminal or group refuses every write.
        if (effectiveAccess == MCPAccessLevel.ReadOnly)
        {
            return new CommandRiskEvaluation.Blocked(L10n.Tr("risk.read_only"));
        }

        string[] forms = string.IsNullOrEmpty(command) ? [] : Forms(command);

        // 2. Blocked patterns apply in every mode and access level.
        if (forms.Length > 0)
        {
            foreach (var pattern in policy.BlockedPatterns)
            {
                if (IsBlank(pattern)) continue;
                switch (Match(UserPattern(pattern), forms))
                {
                    case PatternMatch.Matched:
                        return new CommandRiskEvaluation.Blocked(L10n.Tr("risk.blocked_pattern", pattern));
                    case PatternMatch.Unusable:
                        return new CommandRiskEvaluation.Blocked(L10n.Tr("risk.blocked_pattern_unusable", pattern));
                }
            }
        }

        // 2.5 A trusted terminal or group skips the prompt, except for a broadcast.
        if (effectiveAccess == MCPAccessLevel.AutoApprove && !isBroadcast)
        {
            return new CommandRiskEvaluation.Safe();
        }

        List<string> reasons = [.. extraRiskReasons ?? []];

        // 3–5. Per-terminal Always Ask, broadcast, remote SSH.
        if (effectiveAccess == MCPAccessLevel.AlwaysAsk) reasons.Add(L10n.Tr("risk.always_ask"));
        if (isBroadcast) reasons.Add(L10n.Tr("risk.broadcast"));
        if (targetKind == TerminalKind.Ssh) reasons.Add(L10n.Tr("risk.ssh_remote"));

        // 6. Built-in and custom patterns.
        if (forms.Length > 0)
        {
            foreach (var (name, regex) in BuiltInPatterns)
            {
                if (Match(regex, forms) != PatternMatch.NoMatch)
                {
                    reasons.Add(L10n.Tr("risk.dangerous_pattern", name));
                }
            }
            foreach (var pattern in policy.CustomConfirmPatterns)
            {
                if (IsBlank(pattern)) continue;
                switch (Match(UserPattern(pattern), forms))
                {
                    case PatternMatch.Matched:
                        reasons.Add(L10n.Tr("risk.custom_pattern", pattern));
                        break;
                    case PatternMatch.Unusable:
                        reasons.Add(L10n.Tr("risk.custom_pattern_unusable", pattern));
                        break;
                }
            }
        }

        // 7. The global mode.
        var temporaryApprovalApplies = hasTemporaryApproval && !isBroadcast && effectiveAccess != MCPAccessLevel.AlwaysAsk;
        switch (policy.Mode)
        {
            case MCPSecurityMode.Strict:
                if (reasons.Count == 0) reasons.Add(L10n.Tr("risk.strict_mode", toolName));
                return temporaryApprovalApplies
                    ? new CommandRiskEvaluation.Safe()
                    : new CommandRiskEvaluation.RequiresConfirmation(reasons.ToValueList());

            case MCPSecurityMode.Smart:
                return reasons.Count == 0 || temporaryApprovalApplies
                    ? new CommandRiskEvaluation.Safe()
                    : new CommandRiskEvaluation.RequiresConfirmation(reasons.ToValueList());

            case MCPSecurityMode.AutoApprove:
                // A per-terminal Always Ask still asks in Auto-Approve mode.
                return effectiveAccess == MCPAccessLevel.AlwaysAsk
                    ? new CommandRiskEvaluation.RequiresConfirmation([L10n.Tr("risk.always_ask")])
                    : new CommandRiskEvaluation.Safe();

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy.Mode, "unknown security mode");
        }
    }

    /// <summary>
    /// Why <paramref name="pattern"/> is not a valid .NET regular expression, or <c>null</c> if it is (for the
    /// settings screen, so a mistyped blocked pattern is caught before it blocks every command).
    /// </summary>
    public static string? PatternError(string pattern)
    {
        TryCompile(pattern, out var error);
        return error;
    }

    private static Regex? TryCompile(string pattern, out string? error)
    {
        try
        {
            error = null;
            return new Regex(pattern, Options, MatchTimeout);
        }
        catch (ArgumentException e)
        {
            error = e.Message;
            return null;
        }
    }

    internal enum PatternMatch
    {
        NoMatch,
        Matched,

        /// <summary>The pattern does not compile, or matching timed out.</summary>
        Unusable,
    }

    /// <summary>
    /// The command as sent, with its line breaks turned into <c>\n</c>, and with continued lines joined
    /// (<c>"rm \\\n-rf /x"</c> becomes <c>"rm  -rf /x"</c>), without repeats.
    /// </summary>
    internal static string[] Forms(string command)
    {
        var normalized = command.AsSpan().IndexOfAny(LineBreaks) >= 0 ? command.ReplaceLineEndings("\n") : command;
        var joined = normalized.Contains('\n') ? LineContinuation.Replace(normalized, " ") : normalized;
        List<string> forms = [command];
        if (normalized != command) forms.Add(normalized);
        if (joined != normalized) forms.Add(joined);
        return [.. forms];
    }

    internal static PatternMatch Match(Regex? regex, string[] forms)
    {
        if (regex is null) return PatternMatch.Unusable;
        try
        {
            foreach (var form in forms)
            {
                if (regex.IsMatch(form)) return PatternMatch.Matched;
            }
            return PatternMatch.NoMatch;
        }
        catch (RegexMatchTimeoutException)
        {
            return PatternMatch.Unusable;
        }
    }

    private static Regex? UserPattern(string pattern)
    {
        if (UserPatterns.TryGetValue(pattern, out var cached)) return cached;
        if (UserPatterns.Count >= MaxCachedUserPatterns) UserPatterns.Clear();
        return UserPatterns.GetOrAdd(pattern, static source => TryCompile(source, out _));
    }

    /// <summary>macOS skips a pattern that is empty after <c>trimmingCharacters(in: .whitespaces)</c>.</summary>
    private static bool IsBlank(string pattern) => pattern.EnumerateRunes().All(SwiftText.IsWhitespace);
}
