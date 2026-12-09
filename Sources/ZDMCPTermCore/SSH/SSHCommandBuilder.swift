import Foundation

public struct ProcessLaunchSpec: Sendable, Equatable {
    public let executable: String
    public let arguments: [String]
    public let environment: [String: String]
    public let workingDirectory: String?

    public init(
        executable: String,
        arguments: [String],
        environment: [String: String],
        workingDirectory: String?
    ) {
        self.executable = executable
        self.arguments = arguments
        self.environment = environment
        self.workingDirectory = workingDirectory
    }
}

public enum SSHCommandBuilder {
    /// - Parameter controlPath: For an SSH profile, the socket through which the session shares its
    ///   connection (`ControlMaster=yes`), so file uploads reuse the login instead of asking for a password
    ///   again. Options in `extraArgs` come first and win, so `-o ControlMaster=no` there turns sharing off.
    public static func buildLaunchSpec(
        for profile: TerminalProfile,
        controlPath: String? = nil,
        baseEnvironment: [String: String] = ProcessInfo.processInfo.environment
    ) -> ProcessLaunchSpec {
        var env = baseEnvironment
        env["TERM"] = "xterm-256color"
        env["COLORTERM"] = "truecolor"
        env["TERM_PROGRAM"] = "zdmcpterm"
        if env["LANG"] == nil {
            env["LANG"] = "en_US.UTF-8"
        }

        switch profile.kind {
        case .local:
            let shell = nonEmpty(profile.localShell) ?? nonEmpty(env["SHELL"]) ?? "/bin/zsh"
            let cwd = expandTilde(nonEmpty(profile.workingDirectory) ?? NSHomeDirectory())
            return ProcessLaunchSpec(
                executable: shell,
                arguments: ["-l"],
                environment: env,
                workingDirectory: cwd
            )

        case .ssh:
            let ssh = profile.ssh ?? SSHConfig(host: profile.uniqueName, useSSHConfigAlias: true)
            var args: [String] = [
                "-o", "ConnectTimeout=10",
                "-o", "ServerAliveInterval=15",
                "-o", "ServerAliveCountMax=3",
            ]

            // ControlPersist=no keeps the master in the terminal: a ControlPersist from ~/.ssh/config would
            // move it to the background, where it would outlive the session.
            let sharingArgs = controlPath.map {
                ["-o", "ControlMaster=yes", "-o", "ControlPath=\($0)", "-o", "ControlPersist=no"]
            } ?? []

            if ssh.useSSHConfigAlias {
                args.append(contentsOf: ssh.extraArgs)
                args.append(contentsOf: sharingArgs)
                args.append("--")
                args.append(sanitizeDestinationToken(ssh.host))
            } else {
                if ssh.port > 0 && ssh.port != 22 {
                    args.append(contentsOf: ["-p", "\(ssh.port)"])
                }
                if let identity = nonEmpty(ssh.identityFile), !identity.hasPrefix("-") {
                    args.append(contentsOf: ["-i", expandTilde(identity)])
                }
                if let jump = nonEmpty(ssh.proxyJump), !jump.hasPrefix("-") {
                    args.append(contentsOf: ["-J", jump])
                }
                args.append(contentsOf: ssh.extraArgs)
                args.append(contentsOf: sharingArgs)
                args.append("--")
                let safeHost = sanitizeDestinationToken(ssh.host)
                if let user = nonEmpty(ssh.username), !user.hasPrefix("-") {
                    args.append("\(user)@\(safeHost)")
                } else {
                    args.append(safeHost)
                }
            }

            let cwd = nonEmpty(profile.workingDirectory).map(expandTilde) ?? NSHomeDirectory()
            return ProcessLaunchSpec(
                executable: "/usr/bin/ssh",
                arguments: args,
                environment: env,
                workingDirectory: cwd
            )
        }
    }

    public static func expandTilde(_ path: String) -> String {
        if path == "~" {
            return NSHomeDirectory()
        }
        if path.hasPrefix("~/") {
            return NSHomeDirectory() + String(path.dropFirst())
        }
        return path
    }

    static func nonEmpty(_ value: String?) -> String? {
        guard let trimmed = value?.trimmingCharacters(in: .whitespacesAndNewlines), !trimmed.isEmpty else {
            return nil
        }
        return trimmed
    }

    /// Defense-in-depth sanitizer preventing a destination string starting with `-` from being parsed as an OpenSSH flag.
    static func sanitizeDestinationToken(_ raw: String) -> String {
        var cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        while cleaned.hasPrefix("-") {
            cleaned.removeFirst()
        }
        return cleaned
    }

    /// Validates SSH configuration parameters against CLI option injection (`-oProxyCommand=...`) and control characters.
    /// Returns `nil` when valid, or an actionable error message when unsafe.
    public static func validateSSHConfig(_ ssh: SSHConfig) -> String? {
        let host = ssh.host.trimmingCharacters(in: .whitespacesAndNewlines)
        if host.isEmpty {
            return "INVALID_SSH_CONFIG: 'ssh_host' cannot be empty."
        }
        if host.hasPrefix("-") {
            return "INVALID_SSH_CONFIG: 'ssh_host' must not start with '-'."
        }
        if host.rangeOfCharacter(from: .whitespacesAndNewlines.union(.controlCharacters)) != nil {
            return "INVALID_SSH_CONFIG: 'ssh_host' must not contain spaces or control characters."
        }
        if !(1...65535).contains(ssh.port) {
            return "INVALID_SSH_CONFIG: 'ssh_port' must be between 1 and 65535."
        }
        if let user = nonEmpty(ssh.username) {
            if user.hasPrefix("-") || user.rangeOfCharacter(from: .whitespacesAndNewlines.union(.controlCharacters)) != nil {
                return "INVALID_SSH_CONFIG: 'ssh_user' must not start with '-' or contain spaces/control characters."
            }
        }
        if let jump = nonEmpty(ssh.proxyJump) {
            if jump.hasPrefix("-") || jump.rangeOfCharacter(from: .controlCharacters) != nil {
                return "INVALID_SSH_CONFIG: 'ssh_proxy_jump' must not start with '-' or contain control characters."
            }
        }
        if let identity = nonEmpty(ssh.identityFile) {
            if identity.hasPrefix("-") || identity.rangeOfCharacter(from: .controlCharacters) != nil {
                return "INVALID_SSH_CONFIG: 'ssh_identity_file' must not start with '-' or contain control characters."
            }
        }
        for arg in ssh.extraArgs {
            if arg.rangeOfCharacter(from: .controlCharacters) != nil {
                return "INVALID_SSH_CONFIG: 'extraArgs' must not contain control characters."
            }
            let lowered = arg.lowercased().replacingOccurrences(of: " ", with: "")
            if lowered.contains("proxycommand=")
                || lowered.contains("localcommand=")
                || lowered.contains("permitlocalcommand=")
            {
                return "INVALID_SSH_CONFIG: Disallowed command-execution SSH option in 'extraArgs': \(arg)"
            }
        }
        return nil
    }

    /// Returns `true` when `shellPath` is `nil`/empty or a standard system login shell (`/etc/shells` + common Homebrew paths).
    public static func isStandardTrustedShell(_ shellPath: String?) -> Bool {
        guard let trimmed = nonEmpty(shellPath) else { return true }
        var allowed: Set<String> = [
            "/bin/sh", "/bin/zsh", "/bin/bash", "/bin/dash", "/bin/ksh", "/bin/csh", "/bin/tcsh",
            "/usr/bin/sh", "/usr/bin/zsh", "/usr/bin/bash",
            "/opt/homebrew/bin/bash", "/opt/homebrew/bin/zsh", "/opt/homebrew/bin/fish", "/opt/homebrew/bin/nu",
            "/usr/local/bin/bash", "/usr/local/bin/zsh", "/usr/local/bin/fish", "/usr/local/bin/nu",
        ]
        if let etcShells = try? String(contentsOfFile: "/etc/shells", encoding: .utf8) {
            for line in etcShells.components(separatedBy: .newlines) {
                let entry = line.trimmingCharacters(in: .whitespacesAndNewlines)
                if !entry.isEmpty && !entry.hasPrefix("#") {
                    allowed.insert(entry)
                }
            }
        }
        let resolved = URL(fileURLWithPath: expandTilde(trimmed)).standardizedFileURL.path
        return allowed.contains(trimmed) || allowed.contains(resolved)
    }
}
