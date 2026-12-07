using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.SSH;

/// <summary>Builds and checks <c>ssh</c> invocations.</summary>
public static partial class SSHCommandBuilder
{
    /// <summary>
    /// Why <paramref name="ssh"/> is unsafe or unusable (prefixed <c>INVALID_SSH_CONFIG:</c>, the text MCP clients see),
    /// or null when it is fine.
    /// </summary>
    public static string? ValidateSSHConfig(SSHConfig ssh)
    {
        var host = SwiftText.Trim(ssh.Host);
        if (host.Length == 0) return "INVALID_SSH_CONFIG: 'ssh_host' cannot be empty.";
        if (host.StartsWith('-')) return "INVALID_SSH_CONFIG: 'ssh_host' must not start with '-'.";
        if (SwiftText.ContainsWhitespaceOrControl(host))
        {
            return "INVALID_SSH_CONFIG: 'ssh_host' must not contain spaces or control characters.";
        }
        if (ssh.Port is < 1 or > 65535) return "INVALID_SSH_CONFIG: 'ssh_port' must be between 1 and 65535.";
        if (NonEmpty(ssh.Username) is { } user && (user.StartsWith('-') || SwiftText.ContainsWhitespaceOrControl(user)))
        {
            return "INVALID_SSH_CONFIG: 'ssh_user' must not start with '-' or contain spaces/control characters.";
        }
        if (NonEmpty(ssh.ProxyJump) is { } jump && (jump.StartsWith('-') || SwiftText.ContainsControl(jump)))
        {
            return "INVALID_SSH_CONFIG: 'ssh_proxy_jump' must not start with '-' or contain control characters.";
        }
        if (NonEmpty(ssh.IdentityFile) is { } identity && (identity.StartsWith('-') || SwiftText.ContainsControl(identity)))
        {
            return "INVALID_SSH_CONFIG: 'ssh_identity_file' must not start with '-' or contain control characters.";
        }
        foreach (var arg in ssh.ExtraArgs)
        {
            if (SwiftText.ContainsControl(arg)) return "INVALID_SSH_CONFIG: 'extraArgs' must not contain control characters.";
            var lowered = SwiftText.Lower(arg).Replace(" ", "", StringComparison.Ordinal);
            if (lowered.Contains("proxycommand=", StringComparison.Ordinal)
                || lowered.Contains("localcommand=", StringComparison.Ordinal)
                || lowered.Contains("permitlocalcommand=", StringComparison.Ordinal))
            {
                return $"INVALID_SSH_CONFIG: Disallowed command-execution SSH option in 'extraArgs': {arg}";
            }
        }
        return null;
    }

    /// <summary>The value trimmed, or null when nothing is left.</summary>
    internal static string? NonEmpty(string? value) =>
        value is null || SwiftText.Trim(value) is not { Length: > 0 } trimmed ? null : trimmed;
}
