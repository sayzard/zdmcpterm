using System.Globalization;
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

    /// <summary><c>user@host:port</c>, leaving out an empty user and port 22.</summary>
    [JsonIgnore]
    public string Summary
    {
        get
        {
            var userPrefix = string.IsNullOrEmpty(User) ? "" : $"{User}@";
            var portSuffix = Port is { } port && port != 22 ? $":{port.ToString(CultureInfo.InvariantCulture)}" : "";
            return $"{userPrefix}{HostName ?? Alias}{portSuffix}";
        }
    }
}
