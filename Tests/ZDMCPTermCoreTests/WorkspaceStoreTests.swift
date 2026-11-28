import Foundation
import Testing
@testable import ZDMCPTermCore

@MainActor
struct WorkspaceStoreTests {
    private func makeTempStoreURL() -> URL {
        FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-test-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")
    }

    @Test func enforcesCaseInsensitiveUniqueNames() throws {
        let url = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: true)
        let localGroup = try #require(store.group(named: "Local"))

        _ = try store.createProfile(uniqueName: "prod-api-1", groupId: localGroup.id, kind: .local)

        #expect(throws: WorkspaceStoreError.self) {
            try store.createProfile(uniqueName: "PROD-API-1", groupId: localGroup.id, kind: .local)
        }
        #expect(throws: WorkspaceStoreError.self) {
            try store.createProfile(uniqueName: "   ", groupId: localGroup.id, kind: .local)
        }
        #expect(throws: WorkspaceStoreError.self) {
            try store.createProfile(uniqueName: "bad/name", groupId: localGroup.id, kind: .local)
        }
    }

    @Test func renameAndMoveAcrossGroupsAndPersist() throws {
        let url = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: true)
        let localGroup = try #require(store.group(named: "Local"))
        let prodGroup = try store.createGroup(name: "Production", iconName: "server.rack", accentColor: "#F87171")

        let p1 = try store.createProfile(uniqueName: "api-1", groupId: localGroup.id, kind: .local)
        let p2 = try store.createProfile(uniqueName: "api-2", groupId: localGroup.id, kind: .local)

        // Duplicate rename rejected
        #expect(throws: WorkspaceStoreError.self) {
            _ = try store.renameProfile(id: p2.id, newUniqueName: "API-1")
        }

        // Valid rename + move
        let renamed = try store.renameProfile(id: p1.id, newUniqueName: "prod-api-1", newGroupId: prodGroup.id)
        #expect(renamed.uniqueName == "prod-api-1")
        #expect(renamed.groupId == prodGroup.id)

        // Drag move p2 to Production before p1
        store.moveProfile(id: p2.id, toGroupId: prodGroup.id, beforeProfileId: p1.id)
        let prodMembers = store.profiles(in: prodGroup.id)
        #expect(prodMembers.map(\.uniqueName) == ["api-2", "prod-api-1"])

        // Reload from disk and verify full persistence
        let reloaded = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: false)
        #expect(reloaded.groups.count == 3)
        #expect(reloaded.profile(named: "PROD-API-1")?.groupId == prodGroup.id)
        #expect(reloaded.profiles(in: prodGroup.id).map(\.uniqueName) == ["api-2", "prod-api-1"])
    }

    @Test func deleteGroupMovesProfilesToFallback() throws {
        let url = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: true)
        let localGroup = try #require(store.group(named: "Local"))
        let tempGroup = try store.createGroup(name: "Temp")
        _ = try store.createProfile(uniqueName: "temp-box", groupId: tempGroup.id, kind: .local)

        try store.deleteGroup(id: tempGroup.id, moveProfilesTo: localGroup.id)
        #expect(store.group(named: "Temp") == nil)
        #expect(store.profile(named: "temp-box")?.groupId == localGroup.id)
    }

    @Test func importSSHHostsResolvesNameCollisions() throws {
        let url = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: true)
        let sshGroup = try #require(store.group(named: "SSH"))

        _ = try store.createProfile(uniqueName: "bastion", groupId: sshGroup.id, kind: .ssh, ssh: SSHConfig(host: "bastion"))
        let imported = try store.importSSHHosts([
            SSHConfigHostEntry(alias: "bastion", hostName: "10.0.0.1", user: "ubuntu", port: 2222),
            SSHConfigHostEntry(alias: "db-primary", hostName: "10.0.0.2", user: "postgres"),
        ], intoGroupId: sshGroup.id)

        #expect(imported.map(\.uniqueName) == ["bastion-2", "db-primary"])
        #expect(imported[0].ssh?.useSSHConfigAlias == true)
        #expect(imported[0].ssh?.port == 2222)
    }

    @Test func reorderGroupsUpDownAndDragAndPersist() throws {
        let url = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: true)
        let g3 = try store.createGroup(name: "Prod-East")
        let g4 = try store.createGroup(name: "Staging")
        #expect(store.groups.map(\.name) == ["Local", "SSH", "Prod-East", "Staging"])

        // Move Staging up by 1
        store.moveGroup(id: g4.id, offset: -1)
        #expect(store.groups.map(\.name) == ["Local", "SSH", "Staging", "Prod-East"])

        // Move Prod-East to top via drag-before Local
        let localId = try #require(store.group(named: "Local")?.id)
        store.moveGroup(id: g3.id, beforeGroupId: localId)
        #expect(store.groups.map(\.name) == ["Prod-East", "Local", "SSH", "Staging"])

        // Move Prod-East up at index 0 -> no-op
        store.moveGroup(id: g3.id, offset: -1)
        #expect(store.groups.map(\.name) == ["Prod-East", "Local", "SSH", "Staging"])

        // Reload from disk and verify sortOrder persisted
        let reloaded = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: false)
        #expect(reloaded.groups.map(\.name) == ["Prod-East", "Local", "SSH", "Staging"])
    }
}
