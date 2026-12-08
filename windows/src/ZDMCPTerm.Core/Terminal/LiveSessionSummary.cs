using System.Globalization;
using System.Text;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// One live terminal session (a tab or split pane) of a saved <see cref="TerminalProfile"/>; a profile can have
/// several, numbered from 1.
/// </summary>
/// <param name="CustomTitle">The title the user gave the session's tab, or <c>null</c> for the default title.</param>
public sealed record LiveSessionSummary(
    Guid Id,
    Guid ProfileId,
    int SessionIndex,
    TerminalSessionStatus Status,
    int Cols,
    int Rows,
    bool IsOpenInTab,
    string? CustomTitle = null)
{
    public const int MaxCustomTitleLength = 64;

    /// <summary>The first 8 hex digits of the session id, lower case.</summary>
    public string ShortId => Id.ToString("N")[..8];

    /// <summary>The title in the tab bar: the custom title, or the default title.</summary>
    public string Title(string profileName) => CustomTitle ?? DefaultTitle(profileName, SessionIndex);

    /// <summary>The profile name, with <c>#index</c> from the second session on.</summary>
    public static string DefaultTitle(string profileName, int sessionIndex) =>
        sessionIndex > 1 ? $"{profileName} #{sessionIndex.ToString(CultureInfo.InvariantCulture)}" : profileName;

    /// <summary>
    /// Cleans up a title the user typed: control characters (Cc and Cf, so also ZWJ) become spaces, surrounding
    /// whitespace is trimmed, and the result is cut to <see cref="MaxCustomTitleLength"/> characters (grapheme
    /// clusters). <c>null</c> (use the default title) for no input, blank input, or input equal to
    /// <paramref name="defaultTitle"/> (compared as Swift compares strings).
    /// </summary>
    public static string? NormalizedCustomTitle(string? rawTitle, string defaultTitle)
    {
        if (rawTitle is null) return null;
        var printable = new StringBuilder(rawTitle.Length);
        foreach (var rune in rawTitle.EnumerateRunes())
        {
            if (SwiftText.IsControl(rune)) printable.Append(' ');
            else printable.Append(rune.ToString());
        }
        var trimmed = SwiftText.Trim(SwiftText.Prefix(SwiftText.Trim(printable.ToString()), MaxCustomTitleLength));
        return trimmed.Length == 0 || SwiftText.CanonicallyEquals(trimmed, defaultTitle) ? null : trimmed;
    }
}
