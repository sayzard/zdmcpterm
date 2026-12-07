using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;

namespace ZDMCPTerm.Core.Models;

[JsonConverter(typeof(StrictEnumConverter<MCPAccessLevel>))]
public enum MCPAccessLevel
{
    [JsonStringEnumMemberName("inheritPolicy")] InheritPolicy,
    [JsonStringEnumMemberName("autoApprove")] AutoApprove,
    [JsonStringEnumMemberName("alwaysAsk")] AlwaysAsk,
    [JsonStringEnumMemberName("readOnly")] ReadOnly,
}

public static class MCPAccessLevelText
{
    extension(MCPAccessLevel level)
    {
        public string DisplayName => level switch
        {
            MCPAccessLevel.InheritPolicy => L10n.Tr("access.inherit"),
            MCPAccessLevel.AutoApprove => L10n.Tr("access.auto_approve"),
            MCPAccessLevel.AlwaysAsk => L10n.Tr("access.always_ask"),
            _ => L10n.Tr("access.read_only"),
        };
    }
}

/// <summary>A sidebar group. Every key is required, as the macOS app's synthesized decoder requires them.</summary>
public sealed record TerminalGroup
{
    [JsonRequired, JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonRequired, JsonPropertyName("name")] public string Name { get; init; } = "";
    /// <summary>An SF Symbols name (shared with macOS); the Windows UI maps it to its own icon.</summary>
    [JsonRequired, JsonPropertyName("iconName")] public string IconName { get; init; } = "folder.fill";
    [JsonRequired, JsonPropertyName("accentColor")] public string AccentColor { get; init; } = "#5E9EFF";
    [JsonRequired, JsonPropertyName("sortOrder")] public int SortOrder { get; init; }
    [JsonRequired, JsonPropertyName("isExpanded")] public bool IsExpanded { get; init; } = true;
    [JsonRequired, JsonPropertyName("defaultMCPAccess")] public MCPAccessLevel DefaultMCPAccess { get; init; } = MCPAccessLevel.InheritPolicy;

    public static readonly IReadOnlyList<string> PresetIcons =
    [
        "laptopcomputer",
        "server.rack",
        "network",
        "terminal.fill",
        "cloud.fill",
        "cpu.fill",
        "externaldrive.connected.to.line.below",
        "lock.shield.fill",
        "wrench.and.screwdriver.fill",
        "folder.fill",
    ];

    public static readonly IReadOnlyList<string> PresetColors =
    [
        "#5E9EFF", // Blue
        "#34D399", // Emerald
        "#F59E0B", // Amber
        "#F87171", // Red
        "#A78BFA", // Purple
        "#EC4899", // Pink
        "#38BDF8", // Sky
        "#94A3B8", // Slate
    ];
}
