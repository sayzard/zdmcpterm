using System.Globalization;
using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;

namespace ZDMCPTerm.Core.Localization;

[JsonConverter(typeof(StrictEnumConverter<AppLanguage>))]
public enum AppLanguage
{
    [JsonStringEnumMemberName("system")] System,
    [JsonStringEnumMemberName("en")] English,
    [JsonStringEnumMemberName("ko")] Korean,
}

/// <summary>
/// Translations from the macOS app's <c>en.lproj</c>/<c>ko.lproj</c> <c>Localizable.strings</c>, embedded as they
/// are (one source for both platforms). English is the default and the fallback for a missing key.
/// </summary>
public static class L10n
{
    public static readonly IReadOnlyList<string> SupportedCodes = ["en", "ko"];

    private static readonly Lazy<IReadOnlyDictionary<string, string>> English = new(() => LoadTable("en"));
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Korean = new(() => LoadTable("ko"));
    private static readonly Lock Gate = new();
    private static AppLanguage _language = AppLanguage.System;

    /// <summary>Raised after <see cref="SetLanguage"/> changes the language, on the caller's thread.</summary>
    public static event Action? LanguageChanged;

    public static AppLanguage Language
    {
        get { lock (Gate) return _language; }
    }

    public static void SetLanguage(AppLanguage language)
    {
        lock (Gate)
        {
            if (_language == language) return;
            _language = language;
        }
        LanguageChanged?.Invoke();
    }

    /// <summary>"en" or "ko", from the chosen language or, for System, the UI culture.</summary>
    public static string EffectiveLanguageCode => Language switch
    {
        AppLanguage.English => "en",
        AppLanguage.Korean => "ko",
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ko", StringComparison.OrdinalIgnoreCase) ? "ko" : "en",
    };

    public static CultureInfo EffectiveCulture => CultureInfo.GetCultureInfo(EffectiveLanguageCode);

    /// <summary>The string table of a language ("en" or anything starting with "ko").</summary>
    public static IReadOnlyDictionary<string, string> Table(string code) =>
        code.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? Korean.Value : English.Value;

    /// <summary>Translates <paramref name="key"/> in the active language, falling back to English, then to the key.</summary>
    public static string Tr(string key, params object?[] args)
    {
        var code = EffectiveLanguageCode;
        if (!Table(code).TryGetValue(key, out var template) && !English.Value.TryGetValue(key, out template))
        {
            template = key;
        }
        return args.Length == 0 ? template : PrintfFormat.Format(template, CultureInfo.GetCultureInfo(code), args);
    }

    private static IReadOnlyDictionary<string, string> LoadTable(string code)
    {
        var name = $"Localization.{code}.strings";
        using var stream = typeof(L10n).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"missing embedded resource {name}");
        using var reader = new StreamReader(stream);
        return StringsFile.Parse(reader.ReadToEnd());
    }
}
