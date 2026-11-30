import Foundation

public enum WorkspaceImportMode: String, Codable, Sendable, CaseIterable, Identifiable {
    case mergeUpdate = "merge_update"
    case mergeSkip = "merge_skip"
    case replace = "replace"

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .mergeUpdate: L10n.tr("backup.mode.merge_update")
        case .mergeSkip: L10n.tr("backup.mode.merge_skip")
        case .replace: L10n.tr("backup.mode.replace")
        }
    }
}

public struct ExportedTerminalEntry: Codable, Sendable, Equatable {
    public var uniqueName: String
    public var kind: TerminalKind
    public var localShell: String?
    public var workingDirectory: String?
    public var startupCommand: String?
    public var ssh: SSHConfig?
    public var mcpAccess: MCPAccessLevel
    public var colorTag: String?

    public init(
        uniqueName: String,
        kind: TerminalKind,
        localShell: String? = nil,
        workingDirectory: String? = nil,
        startupCommand: String? = nil,
        ssh: SSHConfig? = nil,
        mcpAccess: MCPAccessLevel = .inheritPolicy,
        colorTag: String? = nil
    ) {
        self.uniqueName = uniqueName
        self.kind = kind
        self.localShell = localShell
        self.workingDirectory = workingDirectory
        self.startupCommand = startupCommand
        self.ssh = ssh
        self.mcpAccess = mcpAccess
        self.colorTag = colorTag
    }

    private enum CodingKeys: String, CodingKey {
        case uniqueName
        case kind
        case localShell
        case workingDirectory
        case startupCommand
        case ssh
        case mcpAccess
        case colorTag
    }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.uniqueName = try container.decode(String.self, forKey: .uniqueName)
        self.kind = try container.decode(TerminalKind.self, forKey: .kind)
        self.localShell = try container.decodeIfPresent(String.self, forKey: .localShell)
        self.workingDirectory = try container.decodeIfPresent(String.self, forKey: .workingDirectory)
        self.startupCommand = try container.decodeIfPresent(String.self, forKey: .startupCommand)
        self.ssh = try container.decodeIfPresent(SSHConfig.self, forKey: .ssh)
        self.mcpAccess = try container.decodeIfPresent(MCPAccessLevel.self, forKey: .mcpAccess) ?? .inheritPolicy
        self.colorTag = try container.decodeIfPresent(String.self, forKey: .colorTag)
    }

    public init(from profile: TerminalProfile) {
        self.uniqueName = profile.uniqueName
        self.kind = profile.kind
        self.localShell = profile.localShell
        self.workingDirectory = profile.workingDirectory
        self.startupCommand = profile.startupCommand
        self.ssh = profile.ssh
        self.mcpAccess = profile.mcpAccess
        self.colorTag = profile.colorTag
    }
}

public struct ExportedGroupEntry: Codable, Sendable, Equatable {
    public var name: String
    public var iconName: String
    public var accentColor: String
    public var isExpanded: Bool
    public var defaultMCPAccess: MCPAccessLevel
    public var terminals: [ExportedTerminalEntry]

    public init(
        name: String,
        iconName: String = "folder.fill",
        accentColor: String = "#5E9EFF",
        isExpanded: Bool = true,
        defaultMCPAccess: MCPAccessLevel = .inheritPolicy,
        terminals: [ExportedTerminalEntry] = []
    ) {
        self.name = name
        self.iconName = iconName
        self.accentColor = accentColor
        self.isExpanded = isExpanded
        self.defaultMCPAccess = defaultMCPAccess
        self.terminals = terminals
    }

    private enum CodingKeys: String, CodingKey {
        case name
        case iconName
        case accentColor
        case isExpanded
        case defaultMCPAccess
        case terminals
    }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.name = try container.decode(String.self, forKey: .name)
        self.iconName = try container.decodeIfPresent(String.self, forKey: .iconName) ?? "folder.fill"
        self.accentColor = try container.decodeIfPresent(String.self, forKey: .accentColor) ?? "#5E9EFF"
        self.isExpanded = try container.decodeIfPresent(Bool.self, forKey: .isExpanded) ?? true
        self.defaultMCPAccess = try container.decodeIfPresent(MCPAccessLevel.self, forKey: .defaultMCPAccess) ?? .inheritPolicy
        self.terminals = try container.decodeIfPresent([ExportedTerminalEntry].self, forKey: .terminals) ?? []
    }
}

public struct WorkspaceInventoryBundle: Codable, Sendable, Equatable {
    public static let currentFormat = "zdmcpterm-inventory"
    public static let currentVersion = 1

    public var format: String
    public var version: Int
    public var exportedAt: String
    public var groups: [ExportedGroupEntry]

    public init(
        format: String = WorkspaceInventoryBundle.currentFormat,
        version: Int = WorkspaceInventoryBundle.currentVersion,
        exportedAt: String = ISO8601DateFormatter().string(from: Date()),
        groups: [ExportedGroupEntry]
    ) {
        self.format = format
        self.version = version
        self.exportedAt = exportedAt
        self.groups = groups
    }

    public var totalTerminalCount: Int {
        groups.reduce(0) { $0 + $1.terminals.count }
    }

    public func encodedJSONData() throws -> Data {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        return try encoder.encode(self)
    }

    public func encodedJSONString() throws -> String {
        let data = try encodedJSONData()
        return String(decoding: data, as: UTF8.self)
    }

    /// Decodes either a `WorkspaceInventoryBundle` (`zdmcpterm-inventory`) OR a raw `WorkspaceSnapshot` (`workspace.json`).
    public static func decodeFlexible(from data: Data) throws -> WorkspaceInventoryBundle {
        let decoder = JSONDecoder()

        // 1. Check if payload is a WorkspaceSnapshot (has top-level `profiles` array + `groups` with UUIDs)
        if let rawObj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           rawObj["profiles"] != nil,
           let snapshot = try? decoder.decode(WorkspaceSnapshot.self, from: data)
        {
            let sortedGroups = snapshot.groups.sorted { $0.sortOrder < $1.sortOrder }
            let entries: [ExportedGroupEntry] = sortedGroups.map { grp in
                let members = snapshot.profiles
                    .filter { $0.groupId == grp.id }
                    .sorted { $0.sortOrder < $1.sortOrder }
                    .map(ExportedTerminalEntry.init(from:))
                return ExportedGroupEntry(
                    name: grp.name,
                    iconName: grp.iconName,
                    accentColor: grp.accentColor,
                    isExpanded: grp.isExpanded,
                    defaultMCPAccess: grp.defaultMCPAccess,
                    terminals: members
                )
            }
            return WorkspaceInventoryBundle(groups: entries)
        }

        // 2. Standard WorkspaceInventoryBundle (also tolerates minimal `{ "groups": [...] }`)
        struct LooseBundle: Decodable {
            var format: String?
            var version: Int?
            var exportedAt: String?
            var groups: [ExportedGroupEntry]
        }

        do {
            let loose = try decoder.decode(LooseBundle.self, from: data)
            return WorkspaceInventoryBundle(
                format: loose.format ?? Self.currentFormat,
                version: loose.version ?? Self.currentVersion,
                exportedAt: loose.exportedAt ?? ISO8601DateFormatter().string(from: Date()),
                groups: loose.groups
            )
        } catch {
            throw WorkspaceImportError.invalidJSONFormat(error.localizedDescription)
        }
    }
}

public struct WorkspaceSnapshotSummary: Identifiable, Sendable, Equatable {
    public var id: String { name }
    public let name: String
    public let fileURL: URL
    public let updatedAt: Date
    public let groupCount: Int
    public let terminalCount: Int

    public init(
        name: String,
        fileURL: URL,
        updatedAt: Date,
        groupCount: Int,
        terminalCount: Int
    ) {
        self.name = name
        self.fileURL = fileURL
        self.updatedAt = updatedAt
        self.groupCount = groupCount
        self.terminalCount = terminalCount
    }
}

public struct WorkspaceImportResult: Sendable, Equatable {
    public let mode: WorkspaceImportMode
    public let groupsCreated: Int
    public let groupsUpdated: Int
    public let groupsRemoved: Int
    public let terminalsCreated: Int
    public let terminalsUpdated: Int
    public let terminalsSkipped: Int
    public let terminalsRemoved: Int
    public let movedProfiles: [(profileId: UUID, oldGroupId: UUID, newGroupId: UUID)]
    public let removedProfileIds: [UUID]

    public static func == (lhs: WorkspaceImportResult, rhs: WorkspaceImportResult) -> Bool {
        lhs.mode == rhs.mode
            && lhs.groupsCreated == rhs.groupsCreated
            && lhs.groupsUpdated == rhs.groupsUpdated
            && lhs.groupsRemoved == rhs.groupsRemoved
            && lhs.terminalsCreated == rhs.terminalsCreated
            && lhs.terminalsUpdated == rhs.terminalsUpdated
            && lhs.terminalsSkipped == rhs.terminalsSkipped
            && lhs.terminalsRemoved == rhs.terminalsRemoved
            && lhs.removedProfileIds == rhs.removedProfileIds
            && lhs.movedProfiles.count == rhs.movedProfiles.count
    }
}

public enum WorkspaceImportError: LocalizedError, Equatable, Sendable {
    case invalidJSONFormat(String)
    case emptyGroups
    case invalidGroupName(String)
    case duplicateTerminalNameInBundle(String)
    case invalidTerminalName(String)
    case missingSSHConfig(String)
    case invalidSSHConfig(String, String)
    case invalidShellPath(String)
    case invalidSnapshotName(String)
    case snapshotNotFound(String)
    case protectedFilePath(String)
    case readOnlyConflict(String)

    public var errorDescription: String? {
        switch self {
        case .invalidJSONFormat(let detail):
            L10n.tr("err.backup.invalid_json", detail)
        case .emptyGroups:
            L10n.tr("err.backup.empty_groups")
        case .invalidGroupName(let name):
            L10n.tr("err.backup.invalid_group", name)
        case .duplicateTerminalNameInBundle(let name):
            L10n.tr("err.backup.duplicate_terminal", name)
        case .invalidTerminalName(let msg):
            msg
        case .missingSSHConfig(let name):
            L10n.tr("err.backup.missing_ssh", name)
        case .invalidSSHConfig(let name, let reason):
            "\(name): \(reason)"
        case .invalidShellPath(let name):
            L10n.tr("err.backup.invalid_shell", name)
        case .invalidSnapshotName(let name):
            L10n.tr("err.backup.invalid_snapshot_name", name)
        case .snapshotNotFound(let name):
            L10n.tr("err.backup.snapshot_not_found", name)
        case .protectedFilePath(let path):
            L10n.tr("err.backup.protected_path", path)
        case .readOnlyConflict(let target):
            "MCP_ACCESS_DENIED: \(target)"
        }
    }
}
