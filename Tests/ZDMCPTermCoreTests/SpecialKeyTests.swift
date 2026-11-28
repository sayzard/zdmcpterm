import Foundation
import Testing
@testable import ZDMCPTermCore

@MainActor
struct SpecialKeyTests {
    @Test func specialKeyStoreInMemoryLifecycleAndGrantRevocation() {
        let store = SpecialKeyStore()
        #expect(store.slots.map(\.slot) == [1, 2, 3])
        #expect(store.slots.allSatisfy { !$0.isConfigured })

        let secret1 = "SudoRoot!Pass#998877"
        let secret2 = "sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"
        store.update(slot: 1, label: "root 비번", value: secret1, appendEnter: true)
        store.update(slot: 2, label: "배포 해시", value: secret2, appendEnter: false)

        let slot1 = store.slot(1)!
        #expect(slot1.isConfigured)
        #expect(slot1.displayName == "root 비번")
        #expect(!slot1.maskedSummary().contains(secret1))
        #expect(slot1.maskedSummary().contains("#1"))
        #expect(slot1.maskedSummary().contains(L10n.tr("toolbar.special_key.enter_tag")))

        #expect(store.payloadData(forSlot: 1) == Data((secret1 + "\r").utf8))
        #expect(store.payloadData(forSlot: 1, pressEnterOverride: false) == Data(secret1.utf8))
        #expect(store.payloadData(forSlot: 2) == Data(secret2.utf8))
        #expect(store.payloadData(forSlot: 2, pressEnterOverride: true) == Data((secret2 + "\r").utf8))
        #expect(store.payloadData(forSlot: 3) == nil)

        // Timed grant (e.g. 1 hour) active now, expired after 60m
        let t0 = Date()
        store.grantMCPAccess(forSlot: 1, minutes: 60, from: t0)
        store.grantMCPAccessUntilExit(forSlot: 2)

        #expect(store.hasActiveMCPGrant(forSlot: 1, at: t0.addingTimeInterval(3599)))
        #expect(!store.hasActiveMCPGrant(forSlot: 1, at: t0.addingTimeInterval(3601)))
        #expect(store.hasActiveMCPGrant(forSlot: 2, at: t0.addingTimeInterval(86_400)))
        #expect(!store.hasActiveMCPGrant(forSlot: 3, at: t0))

        // Changing slot 1's label alone preserves grant; changing value revokes ONLY slot 1's grant
        store.update(slot: 1, label: "prod root", value: secret1, appendEnter: true)
        #expect(store.hasActiveMCPGrant(forSlot: 1, at: t0.addingTimeInterval(60)))

        store.update(slot: 1, label: "prod root", value: "NewRootPass!123", appendEnter: true)
        #expect(!store.hasActiveMCPGrant(forSlot: 1, at: t0.addingTimeInterval(60)))
        #expect(store.hasActiveMCPGrant(forSlot: 2, at: t0.addingTimeInterval(60)))

        // Clearing slot 2 removes both secret and grant
        store.clear(slot: 2)
        #expect(store.slot(2)?.isConfigured == false)
        #expect(!store.hasActiveMCPGrant(forSlot: 2))
    }

    @Test func specialKeyApprovalsAreStrictlySeparatedFromMCPApprovals() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-specialkeys-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        // MCP global policy = Auto-Approve ("항상 허용")
        store.securityPolicy.mode = .autoApprove

        let sessionManager = HeadlessPTYSessionManager()
        let mcpApprovalManager = MCPApprovalManager()
        let specialKeyStore = SpecialKeyStore()
        let specialKeyApprovalManager = SpecialKeyApprovalManager()
        let router = MCPToolRouter(
            store: store,
            sessionManager: sessionManager,
            approvalManager: mcpApprovalManager,
            specialKeyStore: specialKeyStore,
            specialKeyApprovalManager: specialKeyApprovalManager
        )

        var mcpApprovalCount = 0
        mcpApprovalManager.onApprovalRequested = { _ in
            mcpApprovalCount += 1
        }

        func callTool(_ name: String, arguments: [String: JSONValue] = [:]) async throws -> (isError: Bool, text: String, json: [String: Any]?) {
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
            let parsed = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any]
            return (isError, text, parsed)
        }

        // Register slot 1 & slot 2 in memory
        let secret1 = "SUPER_SECRET_ROOT_9911"
        let secret2 = "HASH_SECRET_ABCDEF_4422"
        specialKeyStore.update(slot: 1, label: "root 비번", value: secret1, appendEnter: true)
        specialKeyStore.update(slot: 2, label: "해시 토큰", value: secret2, appendEnter: false)

        // 1. list_special_keys exposes metadata ONLY — never raw secrets
        let listRes = try await callTool("list_special_keys")
        #expect(!listRes.isError)
        #expect(!listRes.text.contains(secret1))
        #expect(!listRes.text.contains(secret2))
        let listedKeys = try #require(listRes.json?["special_keys"] as? [[String: Any]])
        #expect(listedKeys.count == 3)
        #expect(listedKeys[0]["configured"] as? Bool == true)
        #expect(listedKeys[0]["label"] as? String == "root 비번")
        #expect(listedKeys[0]["mcp_grant"] as? String == "none")
        #expect(listedKeys[2]["configured"] as? Bool == false)

        // Open a real local /bin/sh session and set per-terminal MCP access to ALWAYS ALLOW (.autoApprove)
        let createRes = try await callTool("create_terminal", arguments: [
            "unique_name": .string("secret-box"),
            "group": .string("SecTest"),
            "kind": .string("local"),
            "shell": .string("/bin/sh"),
            "open_now": .bool(true),
        ])
        #expect(!createRes.isError)
        let sessionId = try #require(createRes.json?["session_id"] as? String)
        if var profile = store.profile(named: "secret-box") {
            profile.mcpAccess = .autoApprove
            try store.updateProfile(profile)
        }

        // 2. Invalid slot & unconfigured slot fail cleanly without any approval popup
        var keyApprovalCount = 0
        specialKeyApprovalManager.onApprovalRequested = { _ in
            keyApprovalCount += 1
        }

        let invalidSlot = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(4),
        ])
        #expect(invalidSlot.isError)
        #expect(invalidSlot.text.contains("INVALID_SPECIAL_KEY_SLOT"))
        #expect(keyApprovalCount == 0)
        #expect(mcpApprovalCount == 0)

        let unconfiguredSlot = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(3),
        ])
        #expect(unconfiguredSlot.isError)
        #expect(unconfiguredSlot.text.contains("SPECIAL_KEY_NOT_CONFIGURED"))
        #expect(keyApprovalCount == 0)
        #expect(mcpApprovalCount == 0)

        // 3. Even with MCP global Auto-Approve + terminal Always Allow,
        //    first request for slot 1 triggers SpecialKeyApprovalManager (NOT MCPApprovalManager)!
        var capturedSlot1Request: SpecialKeyApprovalRequest?
        specialKeyApprovalManager.onApprovalRequested = { [weak specialKeyApprovalManager] req in
            keyApprovalCount += 1
            capturedSlot1Request = req
            Task { @MainActor in
                // Allow Key #1 for 1 hour (60 minutes) only
                specialKeyApprovalManager?.approveForDuration(requestId: req.id, minutes: 60)
            }
        }

        _ = try await callTool("send_input", arguments: [
            "session_id": .string(sessionId),
            "text": .string("echo FIRST_"),
        ])

        let send1 = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(1),
        ])
        #expect(!send1.isError)
        #expect(keyApprovalCount == 1)
        #expect(mcpApprovalCount == 0) // General MCP approval manager was NEVER touched
        #expect(capturedSlot1Request?.slot == 1)
        #expect(capturedSlot1Request?.maskedPreview.contains(secret1) == false)
        #expect(!send1.text.contains(secret1))
        #expect(send1.json?["sent"] as? Bool == true)
        #expect(send1.json?["slot"] as? Int == 1)
        #expect(send1.json?["mcp_grant"] as? String == "temporary")
        #expect(send1.json?["enter_sent"] as? Bool == true)

        // Activity log must NEVER contain the raw secret
        #expect(mcpApprovalManager.activityLog.allSatisfy { entry in
            !(entry.commandPreview?.contains(secret1) ?? false) && !entry.detail.contains(secret1)
        })

        try await Task.sleep(nanoseconds: 250_000_000)
        let screen1 = try await callTool("read_terminal_screen", arguments: [
            "session_id": .string(sessionId),
            "lines": .int(50),
        ])
        // Raw secret was injected into the PTY ("FIRST_<secret1>"), while outgoing MCP screen output scrubs the secret!
        #expect(screen1.text.contains("FIRST_[REDACTED_SPECIAL_KEY_#1]"))
        #expect(!screen1.text.contains(secret1))

        // 4. Revoking general MCP temporary grants MUST NOT revoke Special Key grants!
        mcpApprovalManager.revokeTemporaryGrants()
        #expect(specialKeyStore.hasActiveMCPGrant(forSlot: 1))

        // Second request for slot 1 within 1-hour grant succeeds without prompting again
        let send1Again = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(1),
        ])
        #expect(!send1Again.isError)
        #expect(keyApprovalCount == 1)

        // 5. Slot 2 is independent and triggers its own special key approval; approve until app exit
        var capturedSlot2Request: SpecialKeyApprovalRequest?
        specialKeyApprovalManager.onApprovalRequested = { [weak specialKeyApprovalManager] req in
            keyApprovalCount += 1
            capturedSlot2Request = req
            Task { @MainActor in
                specialKeyApprovalManager?.approveUntilAppExit(requestId: req.id)
            }
        }

        let send2 = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(2),
            "press_enter": .bool(true),
        ])
        #expect(!send2.isError)
        #expect(keyApprovalCount == 2)
        #expect(mcpApprovalCount == 0)
        #expect(capturedSlot2Request?.slot == 2)
        #expect(capturedSlot2Request?.maskedPreview.contains(secret2) == false)
        #expect(!send2.text.contains(secret2))
        #expect(send2.json?["mcp_grant"] as? String == "until_exit")
        #expect(send2.json?["enter_sent"] as? Bool == true)

        // Subsequent slot 2 call needs no prompt
        let send2Again = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(2),
        ])
        #expect(!send2Again.isError)
        #expect(keyApprovalCount == 2)

        // 6. Updating slot 1's value revokes its grant -> next call prompts again (test rejection)
        specialKeyStore.update(slot: 1, label: "root 비번", value: "ROTATED_SECRET_777", appendEnter: true)
        specialKeyApprovalManager.onApprovalRequested = { [weak specialKeyApprovalManager] req in
            keyApprovalCount += 1
            Task { @MainActor in
                specialKeyApprovalManager?.reject(requestId: req.id, reason: "Rotated secret denied")
            }
        }
        let send1AfterRotate = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(1),
        ])
        #expect(send1AfterRotate.isError)
        #expect(send1AfterRotate.text.contains("USER_REJECTED"))
        #expect(keyApprovalCount == 3)
        #expect(mcpApprovalCount == 0)

        // 7. Read-only terminal blocks special key before prompting
        if var profile = store.profile(named: "secret-box") {
            profile.mcpAccess = .readOnly
            try store.updateProfile(profile)
        }
        let sendReadOnly = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId),
            "slot": .int(2),
        ])
        #expect(sendReadOnly.isError)
        #expect(sendReadOnly.text.contains("MCP_ACCESS_DENIED"))

        // 8. Verify workspace.json on disk NEVER persisted any special key values
        if let savedText = try? String(contentsOf: tempURL, encoding: .utf8) {
            #expect(!savedText.contains(secret1))
            #expect(!savedText.contains(secret2))
            #expect(!savedText.contains("ROTATED_SECRET_777"))
        }

        // Cleanup
        sessionManager.closeSession(bySessionId: UUID(uuidString: sessionId)!)
    }

    @Test func specialKeyApprovalManagerTimeoutResolvesCleanly() async {
        let manager = SpecialKeyApprovalManager()
        var resolved: [(UUID, SpecialKeyApprovalDecision)] = []
        manager.onApprovalResolved = { req, decision in
            resolved.append((req.id, decision))
        }

        let req = SpecialKeyApprovalRequest(
            slot: 1,
            keyLabel: "root",
            maskedPreview: "특수키 #1 [••••]",
            targetName: "prod-1",
            reasons: ["특수키 승인 필요"],
            timeoutSeconds: 1
        )
        let decision = await manager.requestApproval(req)
        #expect(decision == .timedOut)
        #expect(manager.pendingRequests.isEmpty)
        #expect(resolved.count == 1)
        #expect(resolved[0].1 == .timedOut)
    }

    @Test func preApprovalToolsAuthorizeTerminalAndSpecialKeysIndependently() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-preapprove-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .strict // Every write requires approval unless pre-approved

        let sessionManager = HeadlessPTYSessionManager()
        let mcpApprovalManager = MCPApprovalManager()
        let specialKeyStore = SpecialKeyStore()
        let specialKeyApprovalManager = SpecialKeyApprovalManager()
        let router = MCPToolRouter(
            store: store,
            sessionManager: sessionManager,
            approvalManager: mcpApprovalManager,
            specialKeyStore: specialKeyStore,
            specialKeyApprovalManager: specialKeyApprovalManager
        )

        func callTool(_ name: String, arguments: [String: JSONValue] = [:]) async throws -> (isError: Bool, text: String, json: [String: Any]?) {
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
            let parsed = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any]
            return (isError, text, parsed)
        }

        // Create a local profile and open a live session directly
        let group = try store.findOrCreateGroup(named: "PreApprove")
        let profile = try store.createProfile(
            uniqueName: "install-host",
            groupId: group.id,
            kind: .local,
            localShell: "/bin/sh"
        )
        let sessionId = try sessionManager.openSession(for: profile, focusTab: false, forceNew: true)

        // Register two special keys
        let secret1 = "PREAPPROVE_ROOT_PASS_123"
        let secret2 = "SINGLE_USE_TOKEN_456"
        specialKeyStore.update(slot: 1, label: "root 비번", value: secret1, appendEnter: true)
        specialKeyStore.update(slot: 2, label: "1회용 토큰", value: secret2, appendEnter: false)

        // 1. Pre-approve terminal via request_terminal_approval -> triggers MCPApprovalManager ONLY (not SpecialKey)
        var mcpPromptCount = 0
        var keyPromptCount = 0
        var capturedTerminalReq: MCPApprovalRequest?
        mcpApprovalManager.onApprovalRequested = { [weak mcpApprovalManager] req in
            mcpPromptCount += 1
            capturedTerminalReq = req
            Task { @MainActor in
                mcpApprovalManager?.approveTemporarily(requestId: req.id, minutes: req.requestedDurationMinutes ?? 30)
            }
        }
        specialKeyApprovalManager.onApprovalRequested = { _ in
            keyPromptCount += 1
        }

        let termPre = try await callTool("request_terminal_approval", arguments: [
            "unique_name": .string("install-host"),
            "reason": .string("패키지 설치 및 리부팅 자동화"),
            "duration_minutes": .int(30),
        ])
        #expect(!termPre.isError)
        #expect(termPre.json?["approved"] as? Bool == true)
        #expect(termPre.json?["already_approved"] as? Bool == false)
        #expect(termPre.json?["grant_type"] as? String == "temporary")
        #expect(termPre.json?["granted_minutes"] as? Int == 30)
        #expect(mcpPromptCount == 1)
        #expect(keyPromptCount == 0)
        #expect(capturedTerminalReq?.isPreApproval == true)
        #expect(capturedTerminalReq?.requestedDurationMinutes == 30)

        // Subsequent request_terminal_approval returns already_approved=true without prompting
        let termPreAgain = try await callTool("request_terminal_approval", arguments: [
            "session_id": .string(sessionId.uuidString),
        ])
        #expect(!termPreAgain.isError)
        #expect(termPreAgain.json?["already_approved"] as? Bool == true)
        #expect(mcpPromptCount == 1)

        // Subsequent run_command in strict mode succeeds with 0 additional prompts!
        let runRes = try await callTool("run_command", arguments: [
            "session_id": .string(sessionId.uuidString),
            "command": .string("echo PREAPPROVED_CMD_OK"),
            "timeout_seconds": .int(3),
        ])
        #expect(!runRes.isError)
        #expect(runRes.text.contains("PREAPPROVED_CMD_OK"))
        #expect(mcpPromptCount == 1)

        // 2. Pre-approve special key #1 for 1 hour (60m) -> triggers SpecialKeyApprovalManager ONLY
        var capturedKey1Req: SpecialKeyApprovalRequest?
        specialKeyApprovalManager.onApprovalRequested = { [weak specialKeyApprovalManager] req in
            keyPromptCount += 1
            capturedKey1Req = req
            Task { @MainActor in
                specialKeyApprovalManager?.approveForDuration(requestId: req.id, minutes: req.requestedDurationMinutes ?? 60)
            }
        }

        let key1Pre = try await callTool("request_special_key_approval", arguments: [
            "slot": .int(1),
            "reason": .string("sudo 설치 작업용 1시간 허가"),
            "duration_minutes": .int(60),
            "unique_name": .string("install-host"),
        ])
        #expect(!key1Pre.isError)
        #expect(key1Pre.json?["approved"] as? Bool == true)
        #expect(key1Pre.json?["already_approved"] as? Bool == false)
        #expect(key1Pre.json?["mcp_grant"] as? String == "temporary")
        #expect(key1Pre.json?["granted_minutes"] as? Int == 60)
        #expect(!key1Pre.text.contains(secret1))
        #expect(keyPromptCount == 1)
        #expect(mcpPromptCount == 1) // MCP approval manager untouched!
        #expect(capturedKey1Req?.isPreApproval == true)
        #expect(capturedKey1Req?.requestedDurationMinutes == 60)
        #expect(capturedKey1Req?.maskedPreview.contains(secret1) == false)

        // Calling request_special_key_approval again returns already_approved=true without prompting
        let key1PreAgain = try await callTool("request_special_key_approval", arguments: [
            "slot": .int(1),
        ])
        #expect(!key1PreAgain.isError)
        #expect(key1PreAgain.json?["already_approved"] as? Bool == true)
        #expect(keyPromptCount == 1)

        // Subsequent send_special_key(slot: 1) works immediately with 0 prompts!
        let send1 = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId.uuidString),
            "slot": .int(1),
        ])
        #expect(!send1.isError)
        #expect(send1.json?["sent"] as? Bool == true)
        #expect(keyPromptCount == 1)

        // 3. Pre-approve special key #2 with 1회만 (.approvedOnce) -> consumed after one send_special_key!
        specialKeyApprovalManager.onApprovalRequested = { [weak specialKeyApprovalManager] req in
            keyPromptCount += 1
            Task { @MainActor in
                specialKeyApprovalManager?.approveOnce(requestId: req.id)
            }
        }
        let key2Pre = try await callTool("request_special_key_approval", arguments: [
            "slot": .int(2),
            "reason": .string("1회성 배포 토큰"),
        ])
        #expect(!key2Pre.isError)
        #expect(key2Pre.json?["mcp_grant"] as? String == "once")
        #expect(keyPromptCount == 2)

        // First send consumes the single-use grant without prompting
        let send2First = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId.uuidString),
            "slot": .int(2),
        ])
        #expect(!send2First.isError)
        #expect(keyPromptCount == 2)

        // Second send must prompt again because single-use grant was consumed!
        let send2Second = try await callTool("send_special_key", arguments: [
            "session_id": .string(sessionId.uuidString),
            "slot": .int(2),
        ])
        #expect(!send2Second.isError)
        #expect(keyPromptCount == 3)

        // Cleanup
        sessionManager.closeSession(bySessionId: sessionId)
    }
}
