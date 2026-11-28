import Foundation

public enum MCPAccessLevel: String, Codable, Sendable, CaseIterable, Identifiable {
    case inheritPolicy
    case autoApprove
    case alwaysAsk
    case readOnly

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .inheritPolicy: L10n.tr("access.inherit")
        case .autoApprove: L10n.tr("access.auto_approve")
        case .alwaysAsk: L10n.tr("access.always_ask")
        case .readOnly: L10n.tr("access.read_only")
        }
    }
}

public struct TerminalGroup: Identifiable, Codable, Sendable, Equatable, Hashable {
    public let id: UUID
    public var name: String
    public var iconName: String
    public var accentColor: String
    public var sortOrder: Int
    public var isExpanded: Bool
    public var defaultMCPAccess: MCPAccessLevel

    public init(
        id: UUID = UUID(),
        name: String,
        iconName: String = "folder.fill",
        accentColor: String = "#5E9EFF",
        sortOrder: Int = 0,
        isExpanded: Bool = true,
        defaultMCPAccess: MCPAccessLevel = .inheritPolicy
    ) {
        self.id = id
        self.name = name
        self.iconName = iconName
        self.accentColor = accentColor
        self.sortOrder = sortOrder
        self.isExpanded = isExpanded
        self.defaultMCPAccess = defaultMCPAccess
    }

    public static let presetIcons: [String] = [
        "laptopcomputer",
        "server.rack",
        "network",
        "terminal.fill",
        "cloud.fill",
        "cpu.fill",
        "externaldrive.connected.to.line.below",
        "lock.shield.fill",
        "wrench.and.screwdriver.fill",
        "folder.fill",
    ]

    public static let presetColors: [String] = [
        "#5E9EFF", // Blue
        "#34D399", // Emerald
        "#F59E0B", // Amber
        "#F87171", // Red
        "#A78BFA", // Purple
        "#EC4899", // Pink
        "#38BDF8", // Sky
        "#94A3B8", // Slate
    ]
}
