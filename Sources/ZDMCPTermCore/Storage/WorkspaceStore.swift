import Foundation
import Observation

public struct WorkspaceSnapshot: Codable, Sendable, Equatable {
    public var schemaVersion: Int
    public var groups: [TerminalGroup]
    public var profiles: [TerminalProfile]
    public var securityPolicy: MCPSecurityPolicy
    public var appearance: TerminalAppearance

    public init(
        schemaVersion: Int = 1,
        groups: [TerminalGroup],
        profiles: [TerminalProfile],
        securityPolicy: MCPSecurityPolicy = MCPSecurityPolicy(),
        appearance: TerminalAppearance = TerminalAppearance()
    ) {
        self.schemaVersion = schemaVersion
        self.groups = groups
        self.profiles = profiles
        self.securityPolicy = securityPolicy
        self.appearance = appearance
    }
}

public enum WorkspaceStoreError: LocalizedError, Equatable, Sendable {
    case invalidName(NameValidationError)
    case groupNotFound(String)
    case profileNotFound(String)
    case emptyGroupName
    case duplicateGroupName(String)
    case cannotDeleteLastGroup

    public var errorDescription: String? {
        switch self {
        case .invalidName(let err): err.errorDescription
        case .groupNotFound(let key): L10n.tr("err.store.group_not_found", key)
        case .profileNotFound(let key): L10n.tr("err.store.profile_not_found", key)
        case .emptyGroupName: L10n.tr("err.store.empty_group_name")
        case .duplicateGroupName(let name): L10n.tr("err.store.duplicate_group_name", name)
        case .cannotDeleteLastGroup: L10n.tr("err.store.cannot_delete_last_group")
        }
    }
}

@MainActor
@Observable
public final class WorkspaceStore {
    public private(set) var groups: [TerminalGroup] = []
    public private(set) var profiles: [TerminalProfile] = []
    public var securityPolicy: MCPSecurityPolicy = MCPSecurityPolicy() {
        didSet { saveQuietly() }
    }
    public var appearance: TerminalAppearance = TerminalAppearance() {
        didSet { saveQuietly() }
    }

    private let storageURL: URL
    private var isLoading = false

    public static func defaultStorageURL() -> URL {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return appSupport.appendingPathComponent("zdmcpterm", isDirectory: true).appendingPathComponent("workspace.json")
    }

    private static func legacyStorageURL() -> URL {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return appSupport.appendingPathComponent("MCPTerm", isDirectory: true).appendingPathComponent("workspace.json")
    }

    private static func migrateLegacyWorkspaceIfNeeded(targetURL: URL) {
        guard targetURL.standardizedFileURL == defaultStorageURL().standardizedFileURL else { return }
        let fm = FileManager.default
        guard !fm.fileExists(atPath: targetURL.path) else { return }
        let legacyURL = legacyStorageURL()
        guard fm.fileExists(atPath: legacyURL.path) else { return }
        do {
            try fm.createDirectory(at: targetURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try fm.copyItem(at: legacyURL, to: targetURL)
        } catch {
            // Non-fatal; caller will fall back to fresh workspace
        }
    }

    public init(storageURL: URL = WorkspaceStore.defaultStorageURL(), seedDefaultsIfEmpty: Bool = true) {
        self.storageURL = storageURL
        load()
        if groups.isEmpty && seedDefaultsIfEmpty {
            seedDefaults()
            saveQuietly()
        }
    }

    private func seedDefaults() {
        let localGroup = TerminalGroup(
            name: "Local",
            iconName: "laptopcomputer",
            accentColor: "#34D399",
            sortOrder: 0
        )
        let sshGroup = TerminalGroup(
            name: "SSH",
            iconName: "server.rack",
            accentColor: "#5E9EFF",
            sortOrder: 1
        )
        groups = [localGroup, sshGroup]
        profiles = [
            TerminalProfile(
                uniqueName: "local-main",
                groupId: localGroup.id,
                sortOrder: 0,
                kind: .local
            )
        ]
    }

    // MARK: - Persistence

    public func load() {
        isLoading = true
        defer { isLoading = false }

        Self.migrateLegacyWorkspaceIfNeeded(targetURL: storageURL)
        SecureFileWriter.tightenPermissionsIfExists(
            directoryURL: storageURL.deletingLastPathComponent(),
            fileURL: storageURL
        )
        guard FileManager.default.fileExists(atPath: storageURL.path) else { return }
        do {
            let data = try Data(contentsOf: storageURL)
            let decoder = JSONDecoder()
            let snapshot = try decoder.decode(WorkspaceSnapshot.self, from: data)
            self.groups = snapshot.groups.sorted { $0.sortOrder < $1.sortOrder }
            self.profiles = snapshot.profiles.sorted { $0.sortOrder < $1.sortOrder }
            self.securityPolicy = snapshot.securityPolicy
            self.appearance = snapshot.appearance
        } catch {
            // Preserve empty state if corrupted; caller may seed defaults
        }
    }

    public func save() throws {
        guard !isLoading else { return }
        let snapshot = WorkspaceSnapshot(
            groups: groups,
            profiles: profiles,
            securityPolicy: securityPolicy,
            appearance: appearance
        )
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(snapshot)
        try SecureFileWriter.writeAtomic(data, to: storageURL)
    }

    private func saveQuietly() {
        try? save()
    }

    // MARK: - Queries

    public func profiles(in groupId: UUID) -> [TerminalProfile] {
        profiles
            .filter { $0.groupId == groupId }
            .sorted { $0.sortOrder < $1.sortOrder }
    }

    public func group(byId id: UUID) -> TerminalGroup? {
        groups.first { $0.id == id }
    }

    public func group(named name: String) -> TerminalGroup? {
        let target = name.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return groups.first { $0.name.lowercased() == target }
    }

    public func profile(byId id: UUID) -> TerminalProfile? {
        profiles.first { $0.id == id }
    }

    public func profile(named uniqueName: String) -> TerminalProfile? {
        let target = NameValidator.normalize(uniqueName).lowercased()
        return profiles.first { $0.uniqueName.lowercased() == target }
    }

    public func effectiveMCPAccess(for profile: TerminalProfile) -> MCPAccessLevel {
        if profile.mcpAccess != .inheritPolicy {
            return profile.mcpAccess
        }
        if let group = group(byId: profile.groupId), group.defaultMCPAccess != .inheritPolicy {
            return group.defaultMCPAccess
        }
        return .inheritPolicy
    }

    // MARK: - Group CRUD

    @discardableResult
    public func createGroup(
        name: String,
        iconName: String = "folder.fill",
        accentColor: String = "#5E9EFF",
        defaultMCPAccess: MCPAccessLevel = .inheritPolicy
    ) throws -> TerminalGroup {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw WorkspaceStoreError.emptyGroupName }
        if groups.contains(where: { $0.name.lowercased() == trimmed.lowercased() }) {
            throw WorkspaceStoreError.duplicateGroupName(trimmed)
        }
        let nextOrder = (groups.map(\.sortOrder).max() ?? -1) + 1
        let group = TerminalGroup(
            name: trimmed,
            iconName: iconName,
            accentColor: accentColor,
            sortOrder: nextOrder,
            isExpanded: true,
            defaultMCPAccess: defaultMCPAccess
        )
        groups.append(group)
        saveQuietly()
        return group
    }

    public func findOrCreateGroup(
        named name: String,
        iconName: String = "server.rack",
        accentColor: String = "#5E9EFF"
    ) throws -> TerminalGroup {
        if let existing = group(named: name) {
            return existing
        }
        return try createGroup(name: name, iconName: iconName, accentColor: accentColor)
    }

    public func updateGroup(_ updated: TerminalGroup) throws {
        guard let idx = groups.firstIndex(where: { $0.id == updated.id }) else {
            throw WorkspaceStoreError.groupNotFound(updated.id.uuidString)
        }
        let trimmed = updated.name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw WorkspaceStoreError.emptyGroupName }
        if groups.contains(where: { $0.id != updated.id && $0.name.lowercased() == trimmed.lowercased() }) {
            throw WorkspaceStoreError.duplicateGroupName(trimmed)
        }
        var copy = updated
        copy.name = trimmed
        groups[idx] = copy
        saveQuietly()
    }

    public func toggleGroupExpanded(_ groupId: UUID) {
        guard let idx = groups.firstIndex(where: { $0.id == groupId }) else { return }
        groups[idx].isExpanded.toggle()
        saveQuietly()
    }

    public func deleteGroup(id: UUID, moveProfilesTo fallbackGroupId: UUID? = nil) throws {
        guard groups.count > 1 else { throw WorkspaceStoreError.cannotDeleteLastGroup }
        guard let idx = groups.firstIndex(where: { $0.id == id }) else {
            throw WorkspaceStoreError.groupNotFound(id.uuidString)
        }

        if let targetId = fallbackGroupId, targetId != id, groups.contains(where: { $0.id == targetId }) {
            var nextOrder = (profiles(in: targetId).map(\.sortOrder).max() ?? -1) + 1
            for pIdx in profiles.indices where profiles[pIdx].groupId == id {
                profiles[pIdx].groupId = targetId
                profiles[pIdx].sortOrder = nextOrder
                nextOrder += 1
            }
        } else {
            profiles.removeAll { $0.groupId == id }
        }

        groups.remove(at: idx)
        reindexGroups()
        saveQuietly()
    }

    public func moveGroup(id: UUID, toIndex destinationIndex: Int) {
        guard let sourceIndex = groups.firstIndex(where: { $0.id == id }) else { return }
        let group = groups.remove(at: sourceIndex)
        let clamped = min(max(destinationIndex, 0), groups.count)
        groups.insert(group, at: clamped)
        reindexGroups()
        saveQuietly()
    }

    public func moveGroup(id: UUID, offset: Int) {
        guard offset != 0,
              let currentIndex = groups.firstIndex(where: { $0.id == id })
        else { return }
        let targetIndex = min(max(currentIndex + offset, 0), groups.count - 1)
        guard targetIndex != currentIndex else { return }
        let group = groups.remove(at: currentIndex)
        groups.insert(group, at: targetIndex)
        reindexGroups()
        saveQuietly()
    }

    public func moveGroup(id: UUID, beforeGroupId targetGroupId: UUID) {
        guard id != targetGroupId,
              let sourceIndex = groups.firstIndex(where: { $0.id == id }),
              let targetIndex = groups.firstIndex(where: { $0.id == targetGroupId })
        else { return }
        let group = groups.remove(at: sourceIndex)
        groups.insert(group, at: min(targetIndex, groups.count))
        reindexGroups()
        saveQuietly()
    }

    private func reindexGroups() {
        for idx in groups.indices {
            groups[idx].sortOrder = idx
        }
    }

    // MARK: - Profile CRUD

    @discardableResult
    public func createProfile(
        uniqueName: String,
        groupId: UUID,
        kind: TerminalKind,
        localShell: String? = nil,
        workingDirectory: String? = nil,
        startupCommand: String? = nil,
        ssh: SSHConfig? = nil,
        mcpAccess: MCPAccessLevel = .inheritPolicy,
        colorTag: String? = nil
    ) throws -> TerminalProfile {
        guard groups.contains(where: { $0.id == groupId }) else {
            throw WorkspaceStoreError.groupNotFound(groupId.uuidString)
        }
        let validatedName: String
        switch NameValidator.validate(uniqueName, existingProfiles: profiles) {
        case .success(let name): validatedName = name
        case .failure(let err): throw WorkspaceStoreError.invalidName(err)
        }

        let nextOrder = (profiles(in: groupId).map(\.sortOrder).max() ?? -1) + 1
        let profile = TerminalProfile(
            uniqueName: validatedName,
            groupId: groupId,
            sortOrder: nextOrder,
            kind: kind,
            localShell: localShell,
            workingDirectory: workingDirectory,
            startupCommand: startupCommand,
            ssh: ssh,
            mcpAccess: mcpAccess,
            colorTag: colorTag
        )
        profiles.append(profile)
        saveQuietly()
        return profile
    }

    public func updateProfile(_ updated: TerminalProfile) throws {
        guard let idx = profiles.firstIndex(where: { $0.id == updated.id }) else {
            throw WorkspaceStoreError.profileNotFound(updated.id.uuidString)
        }
        guard groups.contains(where: { $0.id == updated.groupId }) else {
            throw WorkspaceStoreError.groupNotFound(updated.groupId.uuidString)
        }
        let validatedName: String
        switch NameValidator.validate(updated.uniqueName, existingProfiles: profiles, excludingId: updated.id) {
        case .success(let name): validatedName = name
        case .failure(let err): throw WorkspaceStoreError.invalidName(err)
        }
        var copy = updated
        copy.uniqueName = validatedName
        profiles[idx] = copy
        saveQuietly()
    }

    public func renameProfile(id: UUID, newUniqueName: String? = nil, newGroupId: UUID? = nil) throws -> TerminalProfile {
        guard var target = profile(byId: id) else {
            throw WorkspaceStoreError.profileNotFound(id.uuidString)
        }
        if let newUniqueName {
            target.uniqueName = newUniqueName
        }
        if let newGroupId, newGroupId != target.groupId {
            guard groups.contains(where: { $0.id == newGroupId }) else {
                throw WorkspaceStoreError.groupNotFound(newGroupId.uuidString)
            }
            target.groupId = newGroupId
            target.sortOrder = (profiles(in: newGroupId).map(\.sortOrder).max() ?? -1) + 1
        }
        try updateProfile(target)
        return profile(byId: id)!
    }

    public func duplicateProfile(id: UUID) throws -> TerminalProfile {
        guard let original = profile(byId: id) else {
            throw WorkspaceStoreError.profileNotFound(id.uuidString)
        }
        let newName = NameValidator.suggestUniqueName(base: original.uniqueName, existingProfiles: profiles)
        return try createProfile(
            uniqueName: newName,
            groupId: original.groupId,
            kind: original.kind,
            localShell: original.localShell,
            workingDirectory: original.workingDirectory,
            startupCommand: original.startupCommand,
            ssh: original.ssh,
            mcpAccess: original.mcpAccess,
            colorTag: original.colorTag
        )
    }

    public func deleteProfile(id: UUID) {
        profiles.removeAll { $0.id == id }
        saveQuietly()
    }

    public func moveProfile(id: UUID, toGroupId targetGroupId: UUID, beforeProfileId: UUID? = nil) {
        guard groups.contains(where: { $0.id == targetGroupId }),
              let movingIdx = profiles.firstIndex(where: { $0.id == id })
        else { return }

        var moving = profiles[movingIdx]
        moving.groupId = targetGroupId
        profiles[movingIdx] = moving

        var groupItems = profiles(in: targetGroupId).filter { $0.id != id }
        if let beforeProfileId, let insertIdx = groupItems.firstIndex(where: { $0.id == beforeProfileId }) {
            groupItems.insert(moving, at: insertIdx)
        } else {
            groupItems.append(moving)
        }

        for (order, item) in groupItems.enumerated() {
            if let idx = profiles.firstIndex(where: { $0.id == item.id }) {
                profiles[idx].groupId = targetGroupId
                profiles[idx].sortOrder = order
            }
        }
        saveQuietly()
    }

    @discardableResult
    public func importSSHHosts(
        _ entries: [SSHConfigHostEntry],
        intoGroupId groupId: UUID
    ) throws -> [TerminalProfile] {
        guard groups.contains(where: { $0.id == groupId }) else {
            throw WorkspaceStoreError.groupNotFound(groupId.uuidString)
        }
        var created: [TerminalProfile] = []
        for entry in entries {
            let uniqueName = NameValidator.suggestUniqueName(base: entry.alias, existingProfiles: profiles)
            let ssh = SSHConfig(
                host: entry.alias,
                port: entry.port ?? 22,
                username: entry.user,
                identityFile: entry.identityFile,
                proxyJump: entry.proxyJump,
                extraArgs: [],
                useSSHConfigAlias: true
            )
            let profile = try createProfile(
                uniqueName: uniqueName,
                groupId: groupId,
                kind: .ssh,
                ssh: ssh
            )
            created.append(profile)
        }
        return created
    }
}
