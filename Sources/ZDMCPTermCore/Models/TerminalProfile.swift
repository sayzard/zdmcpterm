import Foundation

public enum TerminalKind: String, Codable, Sendable, CaseIterable, Identifiable {
    case local
    case ssh

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .local: L10n.tr("kind.local")
        case .ssh: L10n.tr("kind.ssh")
        }
    }
}

public struct SSHConfig: Codable, Sendable, Equatable, Hashable {
    public var host: String
    public var port: Int
    public var username: String?
    public var identityFile: String?
    public var proxyJump: String?
    public var extraArgs: [String]
    public var useSSHConfigAlias: Bool

    public init(
        host: String,
        port: Int = 22,
        username: String? = nil,
        identityFile: String? = nil,
        proxyJump: String? = nil,
        extraArgs: [String] = [],
        useSSHConfigAlias: Bool = false
    ) {
        self.host = host
        self.port = port
        self.username = username
        self.identityFile = identityFile
        self.proxyJump = proxyJump
        self.extraArgs = extraArgs
        self.useSSHConfigAlias = useSSHConfigAlias
    }

    public var displayEndpoint: String {
        if useSSHConfigAlias {
            if let username, !username.isEmpty {
                return "\(username)@\(host) (config)"
            }
            return "\(host) (ssh config)"
        }
        let userPrefix = (username?.isEmpty == false) ? "\(username!)@" : ""
        let portSuffix = port != 22 ? ":\(port)" : ""
        return "\(userPrefix)\(host)\(portSuffix)"
    }
}

public struct TerminalProfile: Identifiable, Codable, Sendable, Equatable, Hashable {
    public let id: UUID
    public var uniqueName: String
    public var groupId: UUID
    public var sortOrder: Int
    public var kind: TerminalKind
    public var localShell: String?
    public var workingDirectory: String?
    public var startupCommand: String?
    public var ssh: SSHConfig?
    public var mcpAccess: MCPAccessLevel
    public var colorTag: String?

    public init(
        id: UUID = UUID(),
        uniqueName: String,
        groupId: UUID,
        sortOrder: Int = 0,
        kind: TerminalKind = .local,
        localShell: String? = nil,
        workingDirectory: String? = nil,
        startupCommand: String? = nil,
        ssh: SSHConfig? = nil,
        mcpAccess: MCPAccessLevel = .inheritPolicy,
        colorTag: String? = nil
    ) {
        self.id = id
        self.uniqueName = uniqueName
        self.groupId = groupId
        self.sortOrder = sortOrder
        self.kind = kind
        self.localShell = localShell
        self.workingDirectory = workingDirectory
        self.startupCommand = startupCommand
        self.ssh = ssh
        self.mcpAccess = mcpAccess
        self.colorTag = colorTag
    }

    public var shortId: String {
        String(id.uuidString.prefix(8)).lowercased()
    }

    public var subtitle: String {
        switch kind {
        case .local:
            let shellName = URL(fileURLWithPath: localShell ?? ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh").lastPathComponent
            if let dir = workingDirectory, !dir.isEmpty {
                let shortDir = dir.replacingOccurrences(of: NSHomeDirectory(), with: "~")
                return "\(shellName) · \(shortDir)"
            }
            return shellName
        case .ssh:
            return ssh?.displayEndpoint ?? "SSH"
        }
    }
}

public enum TerminalSessionStatus: Equatable, Sendable, Codable {
    case idle
    case connecting
    case running
    case awaitingApproval
    case disconnected(exitCode: Int32?)

    public var statusString: String {
        switch self {
        case .idle: "idle"
        case .connecting: "connecting"
        case .running: "running"
        case .awaitingApproval: "awaiting_approval"
        case .disconnected: "disconnected"
        }
    }

    public var isActive: Bool {
        switch self {
        case .connecting, .running, .awaitingApproval: true
        case .idle, .disconnected: false
        }
    }

    public var isDisconnected: Bool {
        if case .disconnected = self { return true }
        return false
    }

    public var exitCode: Int32? {
        if case .disconnected(let code) = self { return code }
        return nil
    }
}
