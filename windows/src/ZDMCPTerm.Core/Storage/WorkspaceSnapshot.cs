using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.Storage;

/// <summary>The contents of <c>workspace.json</c>. Every key is required, as the macOS app's synthesized decoder requires them.</summary>
public sealed record WorkspaceSnapshot
{
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = 1;
    [JsonRequired, JsonPropertyName("groups")] public ValueList<TerminalGroup> Groups { get; init; } = ValueList<TerminalGroup>.Empty;
    [JsonRequired, JsonPropertyName("profiles")] public ValueList<TerminalProfile> Profiles { get; init; } = ValueList<TerminalProfile>.Empty;
    [JsonRequired, JsonPropertyName("securityPolicy")] public MCPSecurityPolicy SecurityPolicy { get; init; } = new();
    [JsonRequired, JsonPropertyName("appearance")] public TerminalAppearance Appearance { get; init; } = new();
}
