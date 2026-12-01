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

    /// Optional hook notified after `importInventory` mutates groups/profiles (used by UI coordinator to sync tabs/sessions).
    public var onInventoryImported: ((WorkspaceImportResult) -> Void)?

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

    /// Moves a profile into `targetGroupId`, placing it before `beforeProfileId`,
    /// or at the end of the group when no anchor is given or the anchor is not in that group.
    public func moveProfile(id: UUID, toGroupId targetGroupId: UUID, beforeProfileId: UUID? = nil) {
        moveProfile(id: id, toGroupId: targetGroupId, anchorProfileId: beforeProfileId, insertAfterAnchor: false)
    }

    /// Moves a profile into `targetGroupId`, placing it right after `afterProfileId`,
    /// or at the end of the group when the anchor is not in that group.
    public func moveProfile(id: UUID, toGroupId targetGroupId: UUID, afterProfileId: UUID) {
        moveProfile(id: id, toGroupId: targetGroupId, anchorProfileId: afterProfileId, insertAfterAnchor: true)
    }

    private func moveProfile(id: UUID, toGroupId targetGroupId: UUID, anchorProfileId: UUID?, insertAfterAnchor: Bool) {
        guard groups.contains(where: { $0.id == targetGroupId }),
              let movingIdx = profiles.firstIndex(where: { $0.id == id })
        else { return }

        var moving = profiles[movingIdx]
        moving.groupId = targetGroupId
        profiles[movingIdx] = moving

        var groupItems = profiles(in: targetGroupId).filter { $0.id != id }
        if let anchorProfileId, let anchorIdx = groupItems.firstIndex(where: { $0.id == anchorProfileId }) {
            groupItems.insert(moving, at: insertAfterAnchor ? anchorIdx + 1 : anchorIdx)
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

    // MARK: - Group & Terminal Inventory Export / Import / Snapshots

    public var snapshotsDirectoryURL: URL {
        storageURL.deletingLastPathComponent().appendingPathComponent("snapshots", isDirectory: true)
    }

    public func isProtectedInternalURL(_ candidateURL: URL) -> Bool {
        let std = candidateURL.standardizedFileURL.path
        let wsPath = storageURL.standardizedFileURL.path
        let authPath = storageURL.deletingLastPathComponent()
            .appendingPathComponent("mcp-auth.json").standardizedFileURL.path
        return std == wsPath || std == authPath
    }

    public func exportInventory(groupFilter: Set<String>? = nil) -> WorkspaceInventoryBundle {
        let normalizedFilter = groupFilter.map { Set($0.map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }) }
        let selectedGroups = groups.filter { grp in
            guard let normalizedFilter, !normalizedFilter.isEmpty else { return true }
            return normalizedFilter.contains(grp.name.lowercased())
        }

        let exportedGroups: [ExportedGroupEntry] = selectedGroups.map { grp in
            let members = profiles(in: grp.id).map(ExportedTerminalEntry.init(from:))
            return ExportedGroupEntry(
                name: grp.name,
                iconName: grp.iconName,
                accentColor: grp.accentColor,
                isExpanded: grp.isExpanded,
                defaultMCPAccess: grp.defaultMCPAccess,
                terminals: members
            )
        }
        return WorkspaceInventoryBundle(groups: exportedGroups)
    }

    public func exportInventoryToFile(url: URL, groupFilter: Set<String>? = nil) throws -> WorkspaceInventoryBundle {
        if isProtectedInternalURL(url) {
            throw WorkspaceImportError.protectedFilePath(url.path)
        }
        let bundle = exportInventory(groupFilter: groupFilter)
        let data = try bundle.encodedJSONData()
        try SecureFileWriter.writeAtomic(data, to: url)
        return bundle
    }

    @discardableResult
    public func saveSnapshot(named rawName: String, groupFilter: Set<String>? = nil) throws -> WorkspaceSnapshotSummary {
        let cleanName = try Self.validateSnapshotName(rawName)
        let fileURL = snapshotsDirectoryURL.appendingPathComponent("\(cleanName).json")
        let bundle = try exportInventoryToFile(url: fileURL, groupFilter: groupFilter)
        return WorkspaceSnapshotSummary(
            name: cleanName,
            fileURL: fileURL,
            updatedAt: Date(),
            groupCount: bundle.groups.count,
            terminalCount: bundle.totalTerminalCount
        )
    }

    public func listSnapshots() -> [WorkspaceSnapshotSummary] {
        let fm = FileManager.default
        guard let urls = try? fm.contentsOfDirectory(
            at: snapshotsDirectoryURL,
            includingPropertiesForKeys: [.contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else {
            return []
        }

        var items: [WorkspaceSnapshotSummary] = []
        for url in urls where url.pathExtension.lowercased() == "json" {
            let name = url.deletingPathExtension().lastPathComponent
            let attrs = try? fm.attributesOfItem(atPath: url.path)
            let modDate = (attrs?[.modificationDate] as? Date) ?? Date.distantPast
            if let data = try? Data(contentsOf: url),
               let bundle = try? WorkspaceInventoryBundle.decodeFlexible(from: data)
            {
                items.append(WorkspaceSnapshotSummary(
                    name: name,
                    fileURL: url,
                    updatedAt: modDate,
                    groupCount: bundle.groups.count,
                    terminalCount: bundle.totalTerminalCount
                ))
            }
        }
        return items.sorted { $0.updatedAt > $1.updatedAt }
    }

    public func loadSnapshotBundle(named rawName: String) throws -> (bundle: WorkspaceInventoryBundle, url: URL) {
        let cleanName = try Self.validateSnapshotName(rawName)
        let fileURL = snapshotsDirectoryURL.appendingPathComponent("\(cleanName).json")
        guard FileManager.default.fileExists(atPath: fileURL.path) else {
            throw WorkspaceImportError.snapshotNotFound(cleanName)
        }
        let data = try Data(contentsOf: fileURL)
        let bundle = try WorkspaceInventoryBundle.decodeFlexible(from: data)
        return (bundle, fileURL)
    }

    public func deleteSnapshot(named rawName: String) throws {
        let cleanName = try Self.validateSnapshotName(rawName)
        let fileURL = snapshotsDirectoryURL.appendingPathComponent("\(cleanName).json")
        if FileManager.default.fileExists(atPath: fileURL.path) {
            try FileManager.default.removeItem(at: fileURL)
        }
    }

    public static func validateSnapshotName(_ rawName: String) throws -> String {
        var trimmed = rawName.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.lowercased().hasSuffix(".json") {
            trimmed = String(trimmed.dropLast(5)).trimmingCharacters(in: .whitespacesAndNewlines)
        }
        guard !trimmed.isEmpty,
              trimmed.count <= 64,
              !trimmed.hasPrefix("."),
              !trimmed.contains("/"),
              !trimmed.contains("\\"),
              !trimmed.contains(".."),
              trimmed.rangeOfCharacter(from: .controlCharacters) == nil
        else {
            throw WorkspaceImportError.invalidSnapshotName(rawName)
        }
        return trimmed
    }

    /// Validates all groups, names, shells, and SSH options in `bundle` without mutating state, returning normalized groups.
    public static func validateInventoryBundle(_ bundle: WorkspaceInventoryBundle) throws -> [ExportedGroupEntry] {
        guard !bundle.groups.isEmpty else {
            throw WorkspaceImportError.emptyGroups
        }

        // Coalesce duplicate group entries (case-insensitive) while preserving order
        var normalizedGroups: [ExportedGroupEntry] = []
        var groupIndexByLowerName: [String: Int] = [:]
        var seenTerminalNames: Set<String> = []

        for rawGroup in bundle.groups {
            let groupName = rawGroup.name.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !groupName.isEmpty, groupName.count <= 64, groupName.rangeOfCharacter(from: .controlCharacters) == nil else {
                throw WorkspaceImportError.invalidGroupName(rawGroup.name)
            }

            var validatedTerminals: [ExportedTerminalEntry] = []
            for var term in rawGroup.terminals {
                switch NameValidator.validate(term.uniqueName, existingProfiles: []) {
                case .success(let cleanName):
                    term.uniqueName = cleanName
                case .failure(let err):
                    throw WorkspaceImportError.invalidTerminalName(err.errorDescription ?? term.uniqueName)
                }

                let lowerTerm = term.uniqueName.lowercased()
                if seenTerminalNames.contains(lowerTerm) {
                    throw WorkspaceImportError.duplicateTerminalNameInBundle(term.uniqueName)
                }
                seenTerminalNames.insert(lowerTerm)

                if let shell = term.localShell, shell.rangeOfCharacter(from: .controlCharacters) != nil {
                    throw WorkspaceImportError.invalidShellPath(term.uniqueName)
                }
                if let cwd = term.workingDirectory, cwd.rangeOfCharacter(from: .controlCharacters) != nil {
                    throw WorkspaceImportError.invalidTerminalName("\(term.uniqueName): invalid workingDirectory")
                }

                if term.kind == .ssh {
                    guard let ssh = term.ssh else {
                        throw WorkspaceImportError.missingSSHConfig(term.uniqueName)
                    }
                    if let sshErr = SSHCommandBuilder.validateSSHConfig(ssh) {
                        throw WorkspaceImportError.invalidSSHConfig(term.uniqueName, sshErr)
                    }
                }

                validatedTerminals.append(term)
            }

            let lowerGroup = groupName.lowercased()
            if let existingIdx = groupIndexByLowerName[lowerGroup] {
                normalizedGroups[existingIdx].terminals.append(contentsOf: validatedTerminals)
            } else {
                groupIndexByLowerName[lowerGroup] = normalizedGroups.count
                normalizedGroups.append(ExportedGroupEntry(
                    name: groupName,
                    iconName: rawGroup.iconName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "folder.fill" : rawGroup.iconName,
                    accentColor: rawGroup.accentColor.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "#5E9EFF" : rawGroup.accentColor,
                    isExpanded: rawGroup.isExpanded,
                    defaultMCPAccess: rawGroup.defaultMCPAccess,
                    terminals: validatedTerminals
                ))
            }
        }

        return normalizedGroups
    }

    @discardableResult
    public func importInventory(
        _ bundle: WorkspaceInventoryBundle,
        mode: WorkspaceImportMode = .mergeUpdate,
        enforceReadOnlyProtection: Bool = false
    ) throws -> WorkspaceImportResult {
        let normalizedGroups = try Self.validateInventoryBundle(bundle)

        if enforceReadOnlyProtection {
            try verifyNoReadOnlyViolation(normalizedGroups: normalizedGroups, mode: mode)
        }

        var groupsCreated = 0
        var groupsUpdated = 0
        var groupsRemoved = 0
        var terminalsCreated = 0
        var terminalsUpdated = 0
        var terminalsSkipped = 0
        var terminalsRemoved = 0
        var movedProfiles: [(profileId: UUID, oldGroupId: UUID, newGroupId: UUID)] = []
        var removedProfileIds: [UUID] = []

        switch mode {
        case .replace:
            var newGroups: [TerminalGroup] = []
            var newProfiles: [TerminalProfile] = []

            let existingGroupsByLower = Dictionary(
                uniqueKeysWithValues: groups.map { ($0.name.lowercased(), $0) }
            )
            let existingProfilesByLower = Dictionary(
                uniqueKeysWithValues: profiles.map { ($0.uniqueName.lowercased(), $0) }
            )

            for (gOrder, entry) in normalizedGroups.enumerated() {
                let lowerName = entry.name.lowercased()
                let groupId: UUID
                if let existingGroup = existingGroupsByLower[lowerName] {
                    groupId = existingGroup.id
                    groupsUpdated += 1
                } else {
                    groupId = UUID()
                    groupsCreated += 1
                }

                let group = TerminalGroup(
                    id: groupId,
                    name: entry.name,
                    iconName: entry.iconName,
                    accentColor: entry.accentColor,
                    sortOrder: gOrder,
                    isExpanded: entry.isExpanded,
                    defaultMCPAccess: entry.defaultMCPAccess
                )
                newGroups.append(group)

                for (pOrder, term) in entry.terminals.enumerated() {
                    let lowerTerm = term.uniqueName.lowercased()
                    let profileId: UUID
                    if let existingProf = existingProfilesByLower[lowerTerm] {
                        profileId = existingProf.id
                        terminalsUpdated += 1
                        if existingProf.groupId != groupId {
                            movedProfiles.append((profileId, existingProf.groupId, groupId))
                        }
                    } else {
                        profileId = UUID()
                        terminalsCreated += 1
                    }

                    newProfiles.append(TerminalProfile(
                        id: profileId,
                        uniqueName: term.uniqueName,
                        groupId: groupId,
                        sortOrder: pOrder,
                        kind: term.kind,
                        localShell: term.localShell,
                        workingDirectory: term.workingDirectory,
                        startupCommand: term.startupCommand,
                        ssh: term.ssh,
                        mcpAccess: term.mcpAccess,
                        colorTag: term.colorTag
                    ))
                }
            }

            let keptGroupIds = Set(newGroups.map(\.id))
            let keptProfileIds = Set(newProfiles.map(\.id))
            groupsRemoved = groups.filter { !keptGroupIds.contains($0.id) }.count
            removedProfileIds = profiles.filter { !keptProfileIds.contains($0.id) }.map(\.id)
            terminalsRemoved = removedProfileIds.count

            self.groups = newGroups
            self.profiles = newProfiles
            saveQuietly()

        case .mergeUpdate, .mergeSkip:
            for entry in normalizedGroups {
                let targetGroupId: UUID
                if let gIdx = groups.firstIndex(where: { $0.name.lowercased() == entry.name.lowercased() }) {
                    targetGroupId = groups[gIdx].id
                    if mode == .mergeUpdate {
                        groups[gIdx].iconName = entry.iconName
                        groups[gIdx].accentColor = entry.accentColor
                        groups[gIdx].isExpanded = entry.isExpanded
                        groups[gIdx].defaultMCPAccess = entry.defaultMCPAccess
                        groupsUpdated += 1
                    }
                } else {
                    let nextOrder = (groups.map(\.sortOrder).max() ?? -1) + 1
                    let createdGroup = TerminalGroup(
                        name: entry.name,
                        iconName: entry.iconName,
                        accentColor: entry.accentColor,
                        sortOrder: nextOrder,
                        isExpanded: entry.isExpanded,
                        defaultMCPAccess: entry.defaultMCPAccess
                    )
                    groups.append(createdGroup)
                    targetGroupId = createdGroup.id
                    groupsCreated += 1
                }

                for term in entry.terminals {
                    if let pIdx = profiles.firstIndex(where: { $0.uniqueName.lowercased() == term.uniqueName.lowercased() }) {
                        if mode == .mergeSkip {
                            terminalsSkipped += 1
                            continue
                        }
                        let oldGroupId = profiles[pIdx].groupId
                        profiles[pIdx].uniqueName = term.uniqueName
                        profiles[pIdx].kind = term.kind
                        profiles[pIdx].localShell = term.localShell
                        profiles[pIdx].workingDirectory = term.workingDirectory
                        profiles[pIdx].startupCommand = term.startupCommand
                        profiles[pIdx].ssh = term.ssh
                        profiles[pIdx].mcpAccess = term.mcpAccess
                        profiles[pIdx].colorTag = term.colorTag
                        if oldGroupId != targetGroupId {
                            profiles[pIdx].groupId = targetGroupId
                            profiles[pIdx].sortOrder = (profiles(in: targetGroupId).map(\.sortOrder).max() ?? -1) + 1
                            movedProfiles.append((profiles[pIdx].id, oldGroupId, targetGroupId))
                        }
                        terminalsUpdated += 1
                    } else {
                        let nextOrder = (profiles(in: targetGroupId).map(\.sortOrder).max() ?? -1) + 1
                        profiles.append(TerminalProfile(
                            uniqueName: term.uniqueName,
                            groupId: targetGroupId,
                            sortOrder: nextOrder,
                            kind: term.kind,
                            localShell: term.localShell,
                            workingDirectory: term.workingDirectory,
                            startupCommand: term.startupCommand,
                            ssh: term.ssh,
                            mcpAccess: term.mcpAccess,
                            colorTag: term.colorTag
                        ))
                        terminalsCreated += 1
                    }
                }
            }
            reindexGroups()
            saveQuietly()
        }

        let result = WorkspaceImportResult(
            mode: mode,
            groupsCreated: groupsCreated,
            groupsUpdated: groupsUpdated,
            groupsRemoved: groupsRemoved,
            terminalsCreated: terminalsCreated,
            terminalsUpdated: terminalsUpdated,
            terminalsSkipped: terminalsSkipped,
            terminalsRemoved: terminalsRemoved,
            movedProfiles: movedProfiles,
            removedProfileIds: removedProfileIds
        )
        onInventoryImported?(result)
        return result
    }

    /// Resets groups and profiles back to factory defaults (`Local` with `local-main`, and empty `SSH` group).
    /// Optionally saves an automatic recovery snapshot beforehand when non-default items exist.
    @discardableResult
    public func resetInventoryToDefaults(
        saveBackupSnapshot: Bool = true,
        enforceReadOnlyProtection: Bool = false
    ) throws -> (result: WorkspaceImportResult, backupSnapshotName: String?) {
        if enforceReadOnlyProtection {
            for prof in profiles where effectiveMCPAccess(for: prof) == .readOnly {
                throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
            }
            for grp in groups where grp.defaultMCPAccess == .readOnly {
                throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
            }
        }

        var backupName: String?
        let isAlreadyDefault = groups.count == 2
            && groups.map(\.name) == ["Local", "SSH"]
            && profiles.count == 1
            && profiles.first?.uniqueName == "local-main"
            && profiles.first?.kind == .local

        if saveBackupSnapshot && !isAlreadyDefault && (!groups.isEmpty || !profiles.isEmpty) {
            let formatter = DateFormatter()
            formatter.locale = Locale(identifier: "en_US_POSIX")
            formatter.dateFormat = "yyyyMMdd-HHmmss"
            let candidateName = "before-reset-\(formatter.string(from: Date()))"
            if let summary = try? saveSnapshot(named: candidateName) {
                backupName = summary.name
            }
        }

        let defaultBundle = WorkspaceInventoryBundle(groups: [
            ExportedGroupEntry(
                name: "Local",
                iconName: "laptopcomputer",
                accentColor: "#34D399",
                isExpanded: true,
                defaultMCPAccess: .inheritPolicy,
                terminals: [
                    ExportedTerminalEntry(
                        uniqueName: "local-main",
                        kind: .local,
                        mcpAccess: .inheritPolicy
                    ),
                ]
            ),
            ExportedGroupEntry(
                name: "SSH",
                iconName: "server.rack",
                accentColor: "#5E9EFF",
                isExpanded: true,
                defaultMCPAccess: .inheritPolicy,
                terminals: []
            ),
        ])

        let result = try importInventory(
            defaultBundle,
            mode: .replace,
            enforceReadOnlyProtection: false
        )
        return (result, backupName)
    }

    private func verifyNoReadOnlyViolation(
        normalizedGroups: [ExportedGroupEntry],
        mode: WorkspaceImportMode
    ) throws {
        if mode == .replace {
            for prof in profiles where effectiveMCPAccess(for: prof) == .readOnly {
                throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
            }
            for grp in groups where grp.defaultMCPAccess == .readOnly {
                throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
            }
        }

        for entry in normalizedGroups {
            if let existingGrp = group(named: entry.name), existingGrp.defaultMCPAccess == .readOnly {
                if mode == .mergeUpdate && entry.defaultMCPAccess != .readOnly {
                    throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
                }
                if !entry.terminals.isEmpty {
                    throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
                }
            }
            if mode == .mergeUpdate {
                for term in entry.terminals {
                    if let existingProf = profile(named: term.uniqueName),
                       effectiveMCPAccess(for: existingProf) == .readOnly
                    {
                        throw WorkspaceImportError.readOnlyConflict(L10n.tr("risk.read_only"))
                    }
                }
            }
        }
    }
}
