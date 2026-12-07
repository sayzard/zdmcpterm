using System.Text;
using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.SSH;

/// <summary>What OpenSSH is waiting for the user (or an agent) to answer.</summary>
[JsonConverter(typeof(StrictEnumConverter<SSHInteractivePromptKind>))]
public enum SSHInteractivePromptKind
{
    [JsonStringEnumMemberName("host_key_verification")] HostKeyVerification,
    [JsonStringEnumMemberName("password")] Password,
    [JsonStringEnumMemberName("passphrase")] Passphrase,
    [JsonStringEnumMemberName("otp")] Otp,
}

/// <summary>An SSH failure that retrying will not fix.</summary>
[JsonConverter(typeof(StrictEnumConverter<SSHFatalErrorKind>))]
public enum SSHFatalErrorKind
{
    [JsonStringEnumMemberName("host_key_changed")] HostKeyChanged,
    [JsonStringEnumMemberName("permission_denied")] PermissionDenied,
    [JsonStringEnumMemberName("could_not_resolve_hostname")] CouldNotResolveHostname,
}

public static class SSHStateKindText
{
    extension(SSHInteractivePromptKind kind)
    {
        /// <summary>The name MCP clients see.</summary>
        public string RawValue => kind switch
        {
            SSHInteractivePromptKind.HostKeyVerification => "host_key_verification",
            SSHInteractivePromptKind.Password => "password",
            SSHInteractivePromptKind.Passphrase => "passphrase",
            _ => "otp",
        };
    }

    extension(SSHFatalErrorKind kind)
    {
        /// <summary>The name MCP clients see.</summary>
        public string RawValue => kind switch
        {
            SSHFatalErrorKind.HostKeyChanged => "host_key_changed",
            SSHFatalErrorKind.PermissionDenied => "permission_denied",
            _ => "could_not_resolve_hostname",
        };
    }
}

/// <summary>
/// Port of the macOS <c>SSHConnectionStateDetector</c>: tells OpenSSH's handshake, prompts and errors apart from
/// output of an established remote session. Lines end at any of Foundation's <c>.newlines</c> and are compared in
/// lower case.
/// </summary>
public static class SSHConnectionStateDetector
{
    private static readonly string[] PreAuthLinePatterns =
    [
        "the authenticity of host",
        "key fingerprint is",
        "this key is not known by any other names",
        "are you sure you want to continue connecting",
        "warning: permanently added",
        "warning: remote host identification has changed",
        "remote host identification has changed",
        "it is possible that someone is doing something nasty",
        "someone could be eavesdropping on you",
        "it is also possible that a host key has just been changed",
        "please contact your system administrator",
        "add correct host key in",
        "offending ",
        "host key for ",
        "password:",
        "passphrase for key",
        "verification code:",
        "permission denied",
        "keyboard-interactive",
        "please type 'yes'",
        "banner",
        "debug1:",
        "kex_exchange_identification",
        "ssh_exchange_identification",
        "ssh: connect to host",
        "connection timed out",
        "connection refused",
        "connection closed by",
        "connection to ",
        "connection reset by peer",
        "client_loop: send disconnect",
        "broken pipe",
        "no route to host",
        "network is unreachable",
        "could not resolve hostname",
        "operation timed out",
        "host key verification failed",
        "@@@@@@@@@@@@@@@@@@@",
        "[zdmcpterm:",
        "[mcpterm:",
    ];

    private static readonly HashSet<string> PreAuthExactLines = new(["yes", "no"], SwiftText.Canonical);

    /// <summary>
    /// Whether raw PTY output (decoded as UTF-8 with U+FFFD for invalid bytes, then ANSI-stripped) shows remote
    /// shell, MOTD or prompt output beyond OpenSSH's handshake and authentication.
    /// </summary>
    public static bool HasEstablishedSession(ReadOnlySpan<byte> rawData) =>
        HasEstablishedSession(ANSIStripper.Strip(Encoding.UTF8.GetString(rawData)));

    /// <inheritdoc cref="HasEstablishedSession(ReadOnlySpan{byte})"/>
    public static bool HasEstablishedSession(string strippedText)
    {
        foreach (var line in NonEmptyLines(strippedText))
        {
            var lowered = SwiftText.Lower(line);
            if (PreAuthExactLines.Contains(lowered)) continue;
            if (lowered.All(c => c == '@')) continue;
            if (!PreAuthLinePatterns.Any(pattern => lowered.Contains(pattern, StringComparison.Ordinal))) return true;
        }
        return false;
    }

    /// <summary>The prompt OpenSSH is waiting at, judged from the last six non-empty lines, newest first.</summary>
    public static SSHInteractivePromptKind? DetectInteractivePrompt(string strippedText)
    {
        var recentLines = NonEmptyLines(strippedText).Select(SwiftText.Lower).TakeLast(6).Reverse();
        foreach (var line in recentLines)
        {
            if (line.Contains("are you sure you want to continue connecting", StringComparison.Ordinal)
                || line.Contains("please type 'yes'", StringComparison.Ordinal))
            {
                return SSHInteractivePromptKind.HostKeyVerification;
            }
            if (line.Contains("passphrase for key", StringComparison.Ordinal)) return SSHInteractivePromptKind.Passphrase;
            if (line.Contains("verification code:", StringComparison.Ordinal)) return SSHInteractivePromptKind.Otp;
            if (line.Contains("password:", StringComparison.Ordinal) || line.Contains("keyboard-interactive", StringComparison.Ordinal))
            {
                return SSHInteractivePromptKind.Password;
            }
        }
        return null;
    }

    /// <summary>An error where retrying without the user's help will not succeed.</summary>
    public static SSHFatalErrorKind? DetectFatalError(string strippedText)
    {
        var lowered = SwiftText.Lower(strippedText);
        if (lowered.Contains("remote host identification has changed", StringComparison.Ordinal)
            || lowered.Contains("host key verification failed", StringComparison.Ordinal))
        {
            return SSHFatalErrorKind.HostKeyChanged;
        }
        if (lowered.Contains("could not resolve hostname", StringComparison.Ordinal)) return SSHFatalErrorKind.CouldNotResolveHostname;
        if (lowered.Contains("permission denied (", StringComparison.Ordinal)
            || lowered.Contains("too many authentication failures", StringComparison.Ordinal)
            || lowered.Contains("no more authentication methods to try", StringComparison.Ordinal))
        {
            return SSHFatalErrorKind.PermissionDenied;
        }
        return null;
    }

    private static IEnumerable<string> NonEmptyLines(string text) =>
        SwiftText.SplitNewlines(text).Select(SwiftText.Trim).Where(line => line.Length > 0);
}
