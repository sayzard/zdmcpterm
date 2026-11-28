import Foundation

public enum MCPSecurityMode: String, Codable, Sendable, CaseIterable, Identifiable {
    case strict
    case smart
    case autoApprove

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .strict: L10n.tr("security.mode.strict")
        case .smart: L10n.tr("security.mode.smart")
        case .autoApprove: L10n.tr("security.mode.auto")
        }
    }

    public var shortName: String {
        switch self {
        case .strict: "Strict"
        case .smart: "Smart"
        case .autoApprove: "Auto"
        }
    }
}

public struct MCPSecurityPolicy: Codable, Sendable, Equatable {
    public var mode: MCPSecurityMode
    public var approvalTimeoutSeconds: Int
    public var temporaryApprovalMinutes: Int
    public var customConfirmPatterns: [String]
    public var blockedPatterns: [String]
    public var requireAuthToken: Bool
    public var serverPort: UInt16
    public var autoStartServer: Bool

    public init(
        mode: MCPSecurityMode = .smart,
        approvalTimeoutSeconds: Int = 60,
        temporaryApprovalMinutes: Int = 10,
        customConfirmPatterns: [String] = [],
        blockedPatterns: [String] = [],
        requireAuthToken: Bool = true,
        serverPort: UInt16 = 24580,
        autoStartServer: Bool = true
    ) {
        self.mode = mode
        self.approvalTimeoutSeconds = approvalTimeoutSeconds
        self.temporaryApprovalMinutes = temporaryApprovalMinutes
        self.customConfirmPatterns = customConfirmPatterns
        self.blockedPatterns = blockedPatterns
        self.requireAuthToken = requireAuthToken
        self.serverPort = serverPort
        self.autoStartServer = autoStartServer
    }

    public static let defaultDangerousPatterns: [(name: String, pattern: String)] = [
        ("Recursive Force Delete", #"\brm\s+[^\n]*-[a-zA-Z]*r[a-zA-Z]*f|\brm\s+[^\n]*-[a-zA-Z]*f[a-zA-Z]*r"#),
        ("Privilege Escalation (sudo/su)", #"(?:^|[;&|]\s*)(sudo|su|doas)\b"#),
        ("Filesystem Format (mkfs)", #"\bmkfs(?:\.[a-z0-9]+)?\b"#),
        ("Raw Disk Write (dd)", #"\bdd\s+[^\n]*\bif="#),
        ("System Power Control", #"\b(shutdown|reboot|halt|poweroff)\b"#),
        ("World-Writable Recursive chmod", #"\bchmod\s+[^\n]*-R[^\n]*\b777\b"#),
        ("Pipe Remote Script to Shell", #"\b(curl|wget)\b[^\n]*\|\s*(ba|z|da|k)?sh\b"#),
        ("Git Force Push", #"\bgit\s+push\b[^\n]*(--force\b|-f\b|--force-with-lease\b)"#),
        ("SQL Destructive DDL", #"(?i)\b(DROP|TRUNCATE)\s+(TABLE|DATABASE|SCHEMA)\b"#),
        ("Kubernetes Delete", #"\bkubectl\s+delete\b"#),
        ("Docker Destructive Action", #"\bdocker\s+(rm|rmi|system\s+prune|volume\s+rm)\b"#),
        ("Kill All Processes", #"\b(killall|pkill\s+-9)\b"#),
        ("Shell Eval / Encoded Execution", #"\beval\s+|\bbase64\s+(-d|--decode|-D)\b[^\n]*\|\s*(ba|z|da|k)?sh\b"#),
        ("Interpreter One-Liner Execution", #"\b(python3?|perl|ruby|node|osascript)\s+(-c|-e)\b"#),
        ("macOS Persistence / LaunchControl", #"\b(launchctl|crontab)\b|LaunchAgents|LaunchDaemons"#),
        ("Git Hard Reset / Force Clean", #"\bgit\s+(reset\s+--hard|clean\s+-[a-zA-Z]*f)"#),
    ]
}
