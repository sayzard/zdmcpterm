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

    @Test func moveProfileAfterAnchorReachesEndOfGroup() throws {
        let url = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: true)
        let group = try store.createGroup(name: "Reorder")

        let a = try store.createProfile(uniqueName: "a", groupId: group.id, kind: .local)
        let b = try store.createProfile(uniqueName: "b", groupId: group.id, kind: .local)
        let c = try store.createProfile(uniqueName: "c", groupId: group.id, kind: .local)
        #expect(store.profiles(in: group.id).map(\.uniqueName) == ["a", "b", "c"])

        // Drop on the bottom half of the last row -> becomes the last item
        store.moveProfile(id: a.id, toGroupId: group.id, afterProfileId: c.id)
        #expect(store.profiles(in: group.id).map(\.uniqueName) == ["b", "c", "a"])

        // Drop on the bottom half of a middle row -> inserted right after it
        store.moveProfile(id: a.id, toGroupId: group.id, afterProfileId: b.id)
        #expect(store.profiles(in: group.id).map(\.uniqueName) == ["b", "a", "c"])

        // "After the row directly above me" keeps the order unchanged
        store.moveProfile(id: a.id, toGroupId: group.id, afterProfileId: b.id)
        #expect(store.profiles(in: group.id).map(\.uniqueName) == ["b", "a", "c"])

        // Before-anchor behavior is unchanged
        store.moveProfile(id: c.id, toGroupId: group.id, beforeProfileId: b.id)
        #expect(store.profiles(in: group.id).map(\.uniqueName) == ["c", "b", "a"])

        let reloaded = WorkspaceStore(storageURL: url, seedDefaultsIfEmpty: false)
        #expect(reloaded.profiles(in: group.id).map(\.uniqueName) == ["c", "b", "a"])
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

    @Test func exportAndImportSnapshotsFilesAndMergeReplaceModes() throws {
        let sourceURL = makeTempStoreURL()
        let sourceStore = WorkspaceStore(storageURL: sourceURL, seedDefaultsIfEmpty: true)
        let prodGroup = try sourceStore.createGroup(name: "Production", iconName: "server.rack", accentColor: "#F87171")
        _ = try sourceStore.createProfile(
            uniqueName: "prod-db-1",
            groupId: prodGroup.id,
            kind: .ssh,
            ssh: SSHConfig(host: "10.0.10.5", port: 2222, username: "postgres"),
            mcpAccess: .alwaysAsk
        )
        _ = try sourceStore.createProfile(
            uniqueName: "prod-web-1",
            groupId: prodGroup.id,
            kind: .ssh,
            ssh: SSHConfig(host: "10.0.10.6", username: "ubuntu")
        )

        // 1. Save & list filtered snapshot
        let snap = try sourceStore.saveSnapshot(named: "prod-only", groupFilter: ["Production"])
        #expect(snap.groupCount == 1)
        #expect(snap.terminalCount == 2)
        #expect(sourceStore.listSnapshots().map(\.name) == ["prod-only"])

        // Reject path traversal snapshot names & overwriting workspace.json
        #expect(throws: WorkspaceImportError.self) {
            try sourceStore.saveSnapshot(named: "../escape")
        }
        #expect(throws: WorkspaceImportError.self) {
            _ = try sourceStore.exportInventoryToFile(url: sourceURL)
        }

        // 2. Import into fresh target store via merge_skip & merge_update
        let targetURL = makeTempStoreURL()
        let targetStore = WorkspaceStore(storageURL: targetURL, seedDefaultsIfEmpty: true)
        let existingSSHGroup = try #require(targetStore.group(named: "SSH"))
        let originalWeb = try targetStore.createProfile(
            uniqueName: "prod-web-1",
            groupId: existingSSHGroup.id,
            kind: .ssh,
            ssh: SSHConfig(host: "192.168.1.99", username: "olduser")
        )

        let loadedBundle = try sourceStore.loadSnapshotBundle(named: "prod-only").bundle

        // merge_skip keeps existing prod-web-1 untouched and adds prod-db-1
        let skipRes = try targetStore.importInventory(loadedBundle, mode: .mergeSkip)
        #expect(skipRes.groupsCreated == 1)
        #expect(skipRes.terminalsCreated == 1)
        #expect(skipRes.terminalsSkipped == 1)
        #expect(targetStore.profile(named: "prod-web-1")?.ssh?.host == "192.168.1.99")
        #expect(targetStore.profile(named: "prod-web-1")?.groupId == existingSSHGroup.id)

        // merge_update updates prod-web-1 in-place (preserving UUID!) and moves it to Production
        let updateRes = try targetStore.importInventory(loadedBundle, mode: .mergeUpdate)
        #expect(updateRes.terminalsUpdated == 2)
        #expect(updateRes.movedProfiles.count == 1)
        let updatedWeb = try #require(targetStore.profile(named: "prod-web-1"))
        #expect(updatedWeb.id == originalWeb.id)
        #expect(updatedWeb.ssh?.host == "10.0.10.6")
        #expect(targetStore.group(byId: updatedWeb.groupId)?.name == "Production")

        // 3. replace mode removes groups/profiles absent from bundle while keeping matching UUIDs
        let replaceRes = try targetStore.importInventory(loadedBundle, mode: .replace)
        #expect(targetStore.groups.map(\.name) == ["Production"])
        #expect(targetStore.profiles.count == 2)
        #expect(replaceRes.terminalsRemoved >= 1)
        #expect(targetStore.profile(named: "prod-web-1")?.id == originalWeb.id)

        // 4. Raw workspace.json files also decode cleanly via decodeFlexible
        let rawWorkspaceData = try Data(contentsOf: sourceURL)
        let decodedRaw = try WorkspaceInventoryBundle.decodeFlexible(from: rawWorkspaceData)
        #expect(decodedRaw.groups.count == 3)
        #expect(decodedRaw.totalTerminalCount == 3)
    }

    @Test func mcpExportAndImportToolsEnforceApprovalAndSecurityValidation() async throws {
        let storeURL = makeTempStoreURL()
        let store = WorkspaceStore(storageURL: storeURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart

        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)

        func callTool(_ name: String, arguments: [String: JSONValue]) async throws -> (isError: Bool, text: String) {
            let req = JSONRPCRequest(
                jsonrpc: "2.0",
                id: .int(1),
                method: "tools/call",
                params: .object([
                    "name": .string(name),
                    "arguments": .object(arguments),
                ])
            )
            let resp = try #require(await router.handle(req))
            let isError = resp.result?["isError"]?.boolValue ?? false
            let text = resp.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
            return (isError, text)
        }

        // 1. Export snapshot via MCP + list snapshots
        let exportRes = try await callTool("export_terminals", arguments: [
            "snapshot_name": .string("mcp-snap-1"),
            "include_json": .bool(true),
        ])
        #expect(!exportRes.isError)
        #expect(exportRes.text.contains("mcp-snap-1.json"))

        let listRes = try await callTool("list_terminal_snapshots", arguments: [:])
        #expect(!listRes.isError)
        #expect(listRes.text.contains("mcp-snap-1"))

        // 2. Malicious extraArgs (-oProxyCommand=...) in imported JSON is rejected before approval prompt
        var approvalCount = 0
        approvalManager.onApprovalRequested = { [weak approvalManager] req in
            approvalCount += 1
            Task { @MainActor in
                approvalManager?.approveOnce(requestId: req.id)
            }
        }

        let evilJSON = """
        {
          "groups": [
            {
              "name": "EvilGroup",
              "terminals": [
                {
                  "uniqueName": "evil-box",
                  "kind": "ssh",
                  "ssh": {
                    "host": "10.0.0.5",
                    "port": 22,
                    "extraArgs": ["-oProxyCommand=sh -c id"],
                    "useSSHConfigAlias": false
                  }
                }
              ]
            }
          ]
        }
        """
        let evilImport = try await callTool("import_terminals", arguments: [
            "json": .string(evilJSON),
        ])
        #expect(evilImport.isError)
        #expect(evilImport.text.contains("INVALID_SSH_CONFIG"))
        #expect(approvalCount == 0)

        // 3. Valid MCP import prompts user approval in Smart mode and applies cleanly
        let validJSON = """
        {
          "groups": [
            {
              "name": "Site-A",
              "iconName": "server.rack",
              "accentColor": "#5E9EFF",
              "terminals": [
                {
                  "uniqueName": "site-a-db",
                  "kind": "ssh",
                  "ssh": {
                    "host": "192.168.50.10",
                    "port": 22,
                    "username": "admin",
                    "extraArgs": [],
                    "useSSHConfigAlias": false
                  }
                }
              ]
            }
          ]
        }
        """
        let validImport = try await callTool("import_terminals", arguments: [
            "json": .string(validJSON),
            "mode": .string("merge_update"),
        ])
        #expect(!validImport.isError)
        #expect(approvalCount == 1)
        #expect(store.group(named: "Site-A") != nil)
        #expect(store.profile(named: "site-a-db")?.ssh?.host == "192.168.50.10")

        // 4. Overwriting a Read-Only profile via MCP import is blocked
        var roProfile = try #require(store.profile(named: "site-a-db"))
        roProfile.mcpAccess = .readOnly
        try store.updateProfile(roProfile)

        let overwriteRO = try await callTool("import_terminals", arguments: [
            "json": .string(validJSON),
            "mode": .string("merge_update"),
        ])
        #expect(overwriteRO.isError)
        #expect(overwriteRO.text.contains("MCP_ACCESS_DENIED"))

        // 5. Reset via MCP is also blocked while a Read-Only profile exists
        let blockedReset = try await callTool("reset_terminals", arguments: [:])
        #expect(blockedReset.isError)
        #expect(blockedReset.text.contains("MCP_ACCESS_DENIED"))

        // Lift Read-Only -> reset_terminals requires explicit confirmation even in autoApprove mode, backs up, and restores Local(local-main) + SSH
        store.securityPolicy.mode = .autoApprove
        roProfile.mcpAccess = .inheritPolicy
        try store.updateProfile(roProfile)

        let prevApprovals = approvalCount
        let resetRes = try await callTool("reset_terminals", arguments: [
            "save_backup": .bool(true),
        ])
        #expect(!resetRes.isError)
        #expect(approvalCount == prevApprovals + 1)
        #expect(store.groups.map(\.name) == ["Local", "SSH"])
        #expect(store.profiles.map(\.uniqueName) == ["local-main"])
        #expect(store.profiles.first?.kind == .local)
        #expect(store.listSnapshots().contains { $0.name.hasPrefix("before-reset-") })
    }
}
