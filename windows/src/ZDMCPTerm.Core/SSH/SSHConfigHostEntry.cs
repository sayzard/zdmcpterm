using System.Text.Json.Serialization;

namespace ZDMCPTerm.Core.SSH;

/// <summary>A <c>Host</c> block from <c>~/.ssh/config</c>.</summary>
public sealed record SSHConfigHostEntry
{
    [JsonRequired, JsonPropertyName("alias")] public string Alias { get; init; } = "";
    [JsonPropertyName("hostName")] public string? HostName { get; init; }
    [JsonPropertyName("user")] public string? User { get; init; }
    [JsonPropertyName("port")] public int? Port { get; init; }
    [JsonPropertyName("identityFile")] public string? IdentityFile { get; init; }
    [JsonPropertyName("proxyJump")] public string? ProxyJump { get; init; }

    [JsonIgnore]
    public string Id => Alias;
}
