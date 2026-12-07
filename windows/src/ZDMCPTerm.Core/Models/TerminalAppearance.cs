using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Localization;

namespace ZDMCPTerm.Core.Models;

/// <summary>Terminal look and UI language. Every key is optional and falls back to its default, as on macOS.</summary>
public sealed record TerminalAppearance
{
    [JsonPropertyName("themeName")] public string ThemeName { get; init; } = "Catppuccin Mocha";
    /// <summary>Shared with macOS, so it may name a font Windows lacks ("SF Mono"); the renderer falls back.</summary>
    [JsonPropertyName("fontFamily")] public string FontFamily { get; init; } = "SF Mono";
    [JsonPropertyName("fontSize")] public double FontSize { get; init; } = 13.0;
    [JsonPropertyName("backgroundOpacity")] public double BackgroundOpacity { get; init; } = 1.0;
    [JsonPropertyName("language")] public AppLanguage Language { get; init; } = AppLanguage.System;
}

public static class AppLanguageText
{
    extension(AppLanguage language)
    {
        public string DisplayName => language switch
        {
            AppLanguage.English => "English",
            AppLanguage.Korean => "한국어",
            _ => L10n.Tr("language.system"),
        };
    }
}
