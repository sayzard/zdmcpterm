using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Models;

[JsonConverter(typeof(StrictEnumConverter<TerminalKind>))]
public enum TerminalKind
{
    [JsonStringEnumMemberName("local")] Local,
    [JsonStringEnumMemberName("ssh")] Ssh,
}

public static class TerminalKindText
{
    extension(TerminalKind kind)
    {
        public string DisplayName => kind switch
        {
            TerminalKind.Local => L10n.Tr("kind.local"),
            _ => L10n.Tr("kind.ssh"),
        };
    }
}

/// <summary>An SSH destination. <c>host</c>, <c>port</c>, <c>extraArgs</c> and <c>useSSHConfigAlias</c> are required.</summary>
public sealed record SSHConfig
{
    [JsonRequired, JsonPropertyName("host")] public string Host { get; init; } = "";
    [JsonRequired, JsonPropertyName("port")] public int Port { get; init; } = 22;
    [JsonPropertyName("username")] public string? Username { get; init; }
    [JsonPropertyName("identityFile")] public string? IdentityFile { get; init; }
    [JsonPropertyName("proxyJump")] public string? ProxyJump { get; init; }
    [JsonRequired, JsonPropertyName("extraArgs")] public ValueList<string> ExtraArgs { get; init; } = ValueList<string>.Empty;
    [JsonRequired, JsonPropertyName("useSSHConfigAlias")] public bool UseSSHConfigAlias { get; init; }

    [JsonIgnore]
    public string DisplayEndpoint
    {
        get
        {
            if (UseSSHConfigAlias)
            {
                return string.IsNullOrEmpty(Username) ? $"{Host} (ssh config)" : $"{Username}@{Host} (config)";
            }
            var user = string.IsNullOrEmpty(Username) ? "" : $"{Username}@";
            var port = Port != 22 ? $":{Port}" : "";
            return $"{user}{Host}{port}";
        }
    }
}

/// <summary>
/// A saved terminal. <c>id</c>, <c>uniqueName</c>, <c>groupId</c>, <c>sortOrder</c>, <c>kind</c> and <c>mcpAccess</c>
/// are required, as the macOS app's synthesized decoder requires them.
/// </summary>
public sealed record TerminalProfile
{
    [JsonRequired, JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonRequired, JsonPropertyName("uniqueName")] public string UniqueName { get; init; } = "";
    [JsonRequired, JsonPropertyName("groupId")] public Guid GroupId { get; init; }
    [JsonRequired, JsonPropertyName("sortOrder")] public int SortOrder { get; init; }
    [JsonRequired, JsonPropertyName("kind")] public TerminalKind Kind { get; init; } = TerminalKind.Local;
    [JsonPropertyName("localShell")] public string? LocalShell { get; init; }
    [JsonPropertyName("workingDirectory")] public string? WorkingDirectory { get; init; }
    [JsonPropertyName("startupCommand")] public string? StartupCommand { get; init; }
    [JsonPropertyName("ssh")] public SSHConfig? Ssh { get; init; }
    [JsonRequired, JsonPropertyName("mcpAccess")] public MCPAccessLevel McpAccess { get; init; } = MCPAccessLevel.InheritPolicy;
    [JsonPropertyName("colorTag")] public string? ColorTag { get; init; }

    /// <summary>The first 8 hex digits of the id, lower case.</summary>
    [JsonIgnore]
    public string ShortId => Id.ToString("N")[..8];

    [JsonIgnore]
    public string Subtitle
    {
        get
        {
            if (Kind == TerminalKind.Ssh) return Ssh?.DisplayEndpoint ?? "SSH";
            var shellName = Path.GetFileName(LocalShell ?? DefaultShell.Path());
            if (string.IsNullOrEmpty(WorkingDirectory)) return shellName;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var shortDir = string.IsNullOrEmpty(home) ? WorkingDirectory : WorkingDirectory.Replace(home, "~", StringComparison.Ordinal);
            return $"{shellName} · {shortDir}";
        }
    }
}
