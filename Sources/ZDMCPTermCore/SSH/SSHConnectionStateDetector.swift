import Foundation

public enum SSHInteractivePromptKind: String, Sendable, Equatable {
    case hostKeyVerification = "host_key_verification"
    case password = "password"
    case passphrase = "passphrase"
    case otp = "otp"
}

public enum SSHFatalErrorKind: String, Sendable, Equatable {
    case hostKeyChanged = "host_key_changed"
    case permissionDenied = "permission_denied"
    case couldNotResolveHostname = "could_not_resolve_hostname"
}

/// Distinguishes OpenSSH pre-authentication / handshake / error messages from an established remote shell session.
public enum SSHConnectionStateDetector {
    private static let preAuthLinePatterns: [String] = [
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
    ]

    private static let preAuthExactLines: Set<String> = [
        "yes",
        "no",
    ]

    /// Returns `true` when the accumulated ANSI-stripped output from an SSH PTY contains
    /// non-empty remote shell / MOTD / prompt output beyond OpenSSH's handshake & auth prompts.
    public static func hasEstablishedSession(in rawData: Data) -> Bool {
        let stripped = ANSIStripper.strip(String(decoding: rawData, as: UTF8.self))
        return hasEstablishedSession(inStrippedText: stripped)
    }

    public static func hasEstablishedSession(inStrippedText text: String) -> Bool {
        let lines = text
            .components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }

        guard !lines.isEmpty else { return false }

        for line in lines {
            let lowered = line.lowercased()
            if preAuthExactLines.contains(lowered) {
                continue
            }
            if lowered.allSatisfy({ $0 == "@" }) {
                continue
            }
            let isPreAuth = preAuthLinePatterns.contains { lowered.contains($0) }
            if !isPreAuth {
                return true
            }
        }
        return false
    }

    /// Detects whether OpenSSH is currently paused awaiting interactive user/agent input
    /// (host-key confirmation, password, key passphrase, or 2FA OTP).
    public static func detectInteractivePrompt(inStrippedText text: String) -> SSHInteractivePromptKind? {
        let recentLines = text
            .components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
            .filter { !$0.isEmpty }
            .suffix(6)

        for line in recentLines.reversed() {
            if line.contains("are you sure you want to continue connecting") || line.contains("please type 'yes'") {
                return .hostKeyVerification
            }
            if line.contains("passphrase for key") {
                return .passphrase
            }
            if line.contains("verification code:") {
                return .otp
            }
            if line.contains("password:") || line.contains("keyboard-interactive") {
                return .password
            }
        }
        return nil
    }

    /// Detects non-transient SSH errors where blind retry polling will not succeed without intervention.
    public static func detectFatalError(inStrippedText text: String) -> SSHFatalErrorKind? {
        let lowered = text.lowercased()
        if lowered.contains("remote host identification has changed")
            || lowered.contains("host key verification failed")
        {
            return .hostKeyChanged
        }
        if lowered.contains("could not resolve hostname") {
            return .couldNotResolveHostname
        }
        if lowered.contains("permission denied (")
            || lowered.contains("too many authentication failures")
            || lowered.contains("no more authentication methods to try")
        {
            return .permissionDenied
        }
        return nil
    }
}
