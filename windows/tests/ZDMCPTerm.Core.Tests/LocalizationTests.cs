using System.Text.Json;
using System.Text.RegularExpressions;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Tests that change <see cref="L10n.Language"/> run one at a time.</summary>
[CollectionDefinition(nameof(LanguageCollection), DisableParallelization = true)]
public sealed class LanguageCollection;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/LocalizationTests.swift</c>.</summary>
[Collection(nameof(LanguageCollection))]
public sealed class LocalizationTests
{
    [Fact]
    public void EnglishAndKoreanStringTablesHaveCompleteKeyAndFormatParity()
    {
        var en = L10n.Table("en");
        var ko = L10n.Table("ko");
        Assert.True(en.Count >= 200);

        var missingInKo = en.Keys.Except(ko.Keys).Order().ToArray();
        var extraInKo = ko.Keys.Except(en.Keys).Order().ToArray();
        Assert.True(missingInKo.Length == 0, $"Keys missing in ko: {string.Join(", ", missingInKo)}");
        Assert.True(extraInKo.Length == 0, $"Extra keys only in ko: {string.Join(", ", extraInKo)}");

        foreach (var (key, enValue) in en)
        {
            Assert.False(string.IsNullOrEmpty(enValue), $"Empty English translation for key: {key}");
            var koValue = ko[key];
            Assert.False(string.IsNullOrEmpty(koValue), $"Empty Korean translation for key: {key}");
            Assert.True(ExtractFormatSpecifiers(enValue).SequenceEqual(ExtractFormatSpecifiers(koValue)),
                $"Format specifier mismatch for key '{key}': en={enValue} ko={koValue}");
        }
    }

    [Fact]
    public void LanguageSwitchingResolvesEnglishDefaultAndKoreanLive()
    {
        var previous = L10n.Language;
        var changes = 0;
        void OnChanged() => changes++;
        L10n.LanguageChanged += OnChanged;
        try
        {
            L10n.SetLanguage(AppLanguage.English);
            Assert.Equal("en", L10n.EffectiveLanguageCode);
            Assert.StartsWith("Smart", MCPSecurityMode.Smart.DisplayName);
            Assert.Equal("Always Allow", MCPAccessLevel.AutoApprove.DisplayName);
            Assert.Equal("Read-Only", MCPAccessLevel.ReadOnly.DisplayName);

            var slot = new SpecialKeySlot(1, "sudo", "TopSecret!123", appendEnter: true);
            Assert.Contains("Key #1", slot.MaskedSummary());
            Assert.Contains("+Enter", slot.MaskedSummary());
            Assert.DoesNotContain("TopSecret!123", slot.MaskedSummary());

            var enTimeout = L10n.Tr("router.pre_term.timeout_err", "prod-db", 45);
            Assert.Contains("45s", enTimeout);
            Assert.Contains("prod-db", enTimeout);

            var changesBefore = changes;
            L10n.SetLanguage(AppLanguage.Korean);
            Assert.Equal("ko", L10n.EffectiveLanguageCode);
            Assert.True(changes > changesBefore);
            Assert.StartsWith("스마트", MCPSecurityMode.Smart.DisplayName);
            Assert.Equal("항상 허용", MCPAccessLevel.AutoApprove.DisplayName);
            Assert.Equal("읽기 전용", MCPAccessLevel.ReadOnly.DisplayName);

            Assert.Contains("특수키 #1", slot.MaskedSummary());
            Assert.Contains("Enter 포함", slot.MaskedSummary());
            Assert.DoesNotContain("TopSecret!123", slot.MaskedSummary());

            slot = slot with { Label = "" };
            Assert.Equal("특수키 1", slot.DisplayName);

            // Positional arguments reordered (%2$d before %1$@ in Korean)
            var koTimeout = L10n.Tr("router.pre_term.timeout_err", "prod-db", 45);
            Assert.Contains("'prod-db'", koTimeout);
            Assert.Contains("45초", koTimeout);
        }
        finally
        {
            L10n.LanguageChanged -= OnChanged;
            L10n.SetLanguage(previous);
        }
    }

    [Fact]
    public void TerminalAppearancePersistsLanguageWithLegacyFallback()
    {
        var legacyJson = """
            {
              "themeId": "catppuccin-mocha",
              "fontName": "SF Mono",
              "fontSize": 13,
              "backgroundOpacity": 0.96
            }
            """u8.ToArray();

        var decodedLegacy = SwiftJson.Deserialize<TerminalAppearance>(legacyJson);
        Assert.Equal(AppLanguage.System, decodedLegacy.Language);

        var updated = decodedLegacy with { Language = AppLanguage.English };
        var roundTripped = SwiftJson.Deserialize<TerminalAppearance>(SwiftJson.Serialize(updated));
        Assert.Equal(AppLanguage.English, roundTripped.Language);
    }

    [Fact]
    public void ReadsTheStringsFileEscapesAsFoundationDoes()
    {
        Assert.Equal(552, L10n.Table("en").Count);
        Assert.Equal(@"e.g., \bdeploy\b" + "\n" + @"e.g., \bterraform\s+apply\b", L10n.Table("en")["mcp_settings.custom_confirm_placeholder"]);
        Assert.Equal(@"e.g., \brm\s+-rf\s+/" + "\n" + @"e.g., \bDROP\s+DATABASE\b", L10n.Table("en")["mcp_settings.blocked_placeholder"]);

        var parsed = StringsFile.Parse("""
            /* comment "with" quotes */
            // line comment
            "a" = "x\"y\\zé";
            "b"="tab\there";
            """);
        Assert.Equal("x\"y\\zé", parsed["a"]);
        Assert.Equal("tab\there", parsed["b"]);
    }

    [Fact]
    public void FormatsEverySpecifierTheTablesUse()
    {
        // Every specifier in the tables is one PrintfFormat replaces (none is left in the output as text).
        foreach (var (key, value) in L10n.Table("en").Concat(L10n.Table("ko")))
        {
            var count = ExtractFormatSpecifiers(value).Count;
            Assert.True(count == PrintfFormat.Specifiers(value).Count, $"unsupported specifier in '{key}': {value}");
        }

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal("a=x b=3 c=2.5 d=7 %", PrintfFormat.Format("a=%@ b=%d c=%.1f d=%llu %%", culture, "x", 3, 2.46, 7UL));
        Assert.Equal("2 then 1", PrintfFormat.Format("%2$@ then %1$@", culture, "1", "2"));
    }

    /// <summary>
    /// Port of the Swift helper: printf specifiers as "index:type", sorted by argument index, so positional
    /// reordering (<c>%2$d</c> … <c>%1$@</c>) is checked against the argument types.
    /// </summary>
    private static List<string> ExtractFormatSpecifiers(string template)
    {
        var indexed = new List<(int Index, string Type)>();
        var autoIndex = 0;
        foreach (Match match in Regex.Matches(template, @"%(\d+\$)?[-+#0 ]*\d*(?:\.\d+)?(@|d|i|u|f|ld|lu|lld|llu|s|%)"))
        {
            var type = match.Groups[2].Value;
            if (type == "%") continue;
            if (match.Groups[1].Success)
            {
                indexed.Add((int.Parse(match.Groups[1].Value.TrimEnd('$'), System.Globalization.CultureInfo.InvariantCulture), type));
            }
            else
            {
                autoIndex++;
                indexed.Add((autoIndex, type));
            }
        }
        return indexed.OrderBy(item => item.Index).Select(item => $"{item.Index}:{item.Type}").ToList();
    }
}
