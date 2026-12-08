using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Models;

/// <summary>
/// A terminal colour theme (libghostty-spm <c>GhosttyThemeDefinition</c>, which the macOS app uses). Colours are hex
/// without <c>#</c>; the palette holds ANSI colours 0–15.
/// </summary>
public sealed record TerminalTheme
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("background")] public required string Background { get; init; }
    [JsonPropertyName("foreground")] public required string Foreground { get; init; }
    [JsonPropertyName("cursorColor")] public string? CursorColor { get; init; }
    [JsonPropertyName("cursorText")] public string? CursorText { get; init; }
    [JsonPropertyName("selectionBackground")] public string? SelectionBackground { get; init; }
    [JsonPropertyName("selectionForeground")] public string? SelectionForeground { get; init; }
    [JsonPropertyName("palette")] public IReadOnlyDictionary<int, string> Palette { get; init; } = new Dictionary<int, string>();

    /// <summary>Dark by the background's luminance (macOS <c>isDark</c>: 0.299 R + 0.587 G + 0.114 B under 128;
    /// a colour that does not parse counts as dark).</summary>
    public bool IsDark => ParseHex(Background) is not { } rgb || 0.299 * rgb.R + 0.587 * rgb.G + 0.114 * rgb.B < 128;

    /// <summary><c>1e1e2e</c> or <c>#1e1e2e</c>; null when it is not six hex digits.</summary>
    public static Rgb? ParseHex(string? hex)
    {
        if (hex is null) return null;
        var digits = hex.StartsWith('#') ? hex[1..] : hex;
        if (digits.Length < 6) return null;
        if (!byte.TryParse(digits.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            || !byte.TryParse(digits.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            || !byte.TryParse(digits.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return null;
        }
        return new Rgb(r, g, b);
    }
}

/// <summary>
/// The themes the macOS app offers (libghostty-spm <c>GhosttyThemeCatalog</c>, from iTerm2-Color-Schemes), in its
/// order. <c>Resources/ghostty-themes.json</c> is written from the Swift sources by
/// <c>scripts/windows-generate-themes.py</c>; its licence is <c>ghostty-themes-LICENSE.txt</c> beside it.
/// </summary>
public static class TerminalThemeCatalog
{
    /// <summary>The theme a new workspace starts with, and the one a name that matches nothing falls back to.</summary>
    public const string DefaultThemeName = "Catppuccin Mocha";

    private static readonly Lazy<IReadOnlyList<TerminalTheme>> Themes = new(Load);

    public static IReadOnlyList<TerminalTheme> AllThemes => Themes.Value;

    /// <summary>The theme of exactly that name (macOS <c>theme(named:)</c>).</summary>
    public static TerminalTheme? Theme(string name) => AllThemes.FirstOrDefault(theme => theme.Name == name);

    /// <summary>The themes whose name holds the query, ignoring case (macOS <c>search</c>).</summary>
    public static IReadOnlyList<TerminalTheme> Search(string query)
    {
        var trimmed = query.Trim();
        return trimmed.Length == 0
            ? AllThemes
            : AllThemes.Where(theme => theme.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// The theme a workspace's name stands for (macOS <c>SessionManager.resolveThemeDefinition</c>): that name, the
    /// name ignoring case, <see cref="DefaultThemeName"/>, then the first theme.
    /// </summary>
    public static TerminalTheme Resolve(string? name) =>
        (name is null ? null : Theme(name))
        ?? (name is null ? null : AllThemes.FirstOrDefault(theme => theme.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        ?? Theme(DefaultThemeName)
        ?? AllThemes[0];

    private static IReadOnlyList<TerminalTheme> Load()
    {
        using var stream = typeof(TerminalThemeCatalog).Assembly.GetManifestResourceStream("Themes.ghostty-themes.json")
            ?? throw new InvalidOperationException("the theme catalog is not embedded");
        var catalog = JsonSerializer.Deserialize<Catalog>(stream) ?? throw new InvalidOperationException("the theme catalog is empty");
        return catalog.Themes;
    }

    private sealed record Catalog
    {
        [JsonPropertyName("themes")] public required List<TerminalTheme> Themes { get; init; }
    }
}
