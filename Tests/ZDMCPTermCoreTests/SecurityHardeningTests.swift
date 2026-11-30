import Foundation
import Network
import Testing
@testable import ZDMCPTermCore

@MainActor
struct SecurityHardeningTests {
    @Test func httpServerBlocksNegativeContentLengthDNSRebindingCrossOriginAndEmptyToken() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-httpsec-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)

        // Start initially with requireAuthToken = false to verify Origin/Host protections still block web attacks
        let server = MCPHTTPServer(router: router, authToken: "", requireAuthToken: false)
        try server.start(port: 0)
        defer { server.stop() }

        let bindDeadline = Date().addingTimeInterval(3.0)
        while server.boundPort == 0 && Date() < bindDeadline {
            try await Task.sleep(nanoseconds: 20_000_000)
        }
        let port = server.boundPort
        #expect(port > 0)

        func sendRawHTTP(_ rawRequest: String) async throws -> String {
            let conn = NWConnection(host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: port)!, using: .tcp)
            conn.start(queue: .global())
            defer { conn.cancel() }

            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
                conn.send(content: Data(rawRequest.utf8), completion: .contentProcessed { err in
                    if let err { cont.resume(throwing: err) } else { cont.resume() }
                })
            }

            return try await withCheckedThrowingContinuation { (cont: CheckedContinuation<String, Error>) in
                conn.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, _, err in
                    if let err {
                        cont.resume(throwing: err)
                    } else {
                        cont.resume(returning: String(decoding: data ?? Data(), as: UTF8.self))
                    }
                }
            }
        }

        // 1. Negative Content-Length must return 400 Bad Request without crashing the process
        let negCLResp = try await sendRawHTTP(
            "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:\(port)\r\nContent-Length: -5\r\n\r\n"
        )
        #expect(negCLResp.hasPrefix("HTTP/1.1 400"))

        // 2. DNS Rebinding (`Host: attacker.evil.com`) must be blocked with 403 Forbidden
        let dnsRebindResp = try await sendRawHTTP(
            "POST /mcp HTTP/1.1\r\nHost: attacker.evil.com:\(port)\r\nContent-Length: 2\r\n\r\n{}"
        )
        #expect(dnsRebindResp.hasPrefix("HTTP/1.1 403"))

        // 3. Browser Cross-Origin Simple POST (`Origin: https://evil.example`) must be blocked with 403 Forbidden
        let crossOriginResp = try await sendRawHTTP(
            "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:\(port)\r\nOrigin: https://evil.example\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\n{}"
        )
        #expect(crossOriginResp.hasPrefix("HTTP/1.1 403"))

        // 4. Require auth with empty token must reject empty Bearer header (401 Unauthorized)
        server.updateAuth(token: "", requireAuthToken: true)
        let emptyTokenResp = try await sendRawHTTP(
            "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:\(port)\r\nAuthorization: Bearer \r\nContent-Length: 38\r\n\r\n{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}"
        )
        #expect(emptyTokenResp.hasPrefix("HTTP/1.1 401"))
    }

    @Test func secureFilePermissionsEnforce0700DirAnd0600Files() throws {
        let baseDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-perms-\(UUID().uuidString)")
        let workspaceURL = baseDir.appendingPathComponent("workspace.json")
        let authURL = baseDir.appendingPathComponent("mcp-auth.json")

        let store = WorkspaceStore(storageURL: workspaceURL, seedDefaultsIfEmpty: true)
        try store.save()
        _ = MCPAuthStore.loadOrCreate(port: 24580, url: authURL)

        let dirPerms = try FileManager.default.attributesOfItem(atPath: baseDir.path)[.posixPermissions] as? Int
        let wsPerms = try FileManager.default.attributesOfItem(atPath: workspaceURL.path)[.posixPermissions] as? Int
        let authPerms = try FileManager.default.attributesOfItem(atPath: authURL.path)[.posixPermissions] as? Int

        #expect(dirPerms == 0o700)
        #expect(wsPerms == 0o600)
        #expect(authPerms == 0o600)
    }

    @Test func sshOptionInjectionAndRouterPrivilegeEscalationAreBlocked() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-routersec-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart

        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let specialKeyStore = SpecialKeyStore()
        let specialKeyApprovalManager = SpecialKeyApprovalManager()
        let router = MCPToolRouter(
            store: store,
            sessionManager: sessionManager,
            approvalManager: approvalManager,
            specialKeyStore: specialKeyStore,
            specialKeyApprovalManager: specialKeyApprovalManager
        )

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

        // 1. OpenSSH `-oProxyCommand=...` option injection via ssh_host / ssh_proxy_jump / ssh_user rejected upfront
        let proxyCmdHost = try await callTool("create_terminal", arguments: [
            "unique_name": .string("evil-ssh"),
            "group": .string("SSH"),
            "kind": .string("ssh"),
            "ssh_host": .string("-oProxyCommand=sh -c 'id'"),
            "open_now": .bool(false),
        ])
        #expect(proxyCmdHost.isError)
        #expect(proxyCmdHost.text.contains("INVALID_SSH_CONFIG"))

        let proxyCmdJump = try await callTool("create_terminal", arguments: [
            "unique_name": .string("evil-jump"),
            "group": .string("SSH"),
            "kind": .string("ssh"),
            "ssh_host": .string("192.0.2.10"),
            "ssh_proxy_jump": .string("-oLocalCommand=id"),
            "open_now": .bool(false),
        ])
        #expect(proxyCmdJump.isError)
        #expect(proxyCmdJump.text.contains("INVALID_SSH_CONFIG"))

        // Also verify SSHCommandBuilder always includes "--" before destination
        let safeProfile = TerminalProfile(
            uniqueName: "safe-ssh",
            groupId: UUID(),
            kind: .ssh,
            ssh: SSHConfig(host: "192.0.2.10", username: "deploy")
        )
        let spec = SSHCommandBuilder.buildLaunchSpec(for: safeProfile)
        let dashDashIndex = try #require(spec.arguments.firstIndex(of: "--"))
        #expect(dashDashIndex == spec.arguments.count - 2)
        #expect(spec.arguments.last == "deploy@192.0.2.10")

        // 2. Custom non-standard shell executable triggers approval gate in Smart mode
        var approvalPrompts = 0
        approvalManager.onApprovalRequested = { [weak approvalManager] req in
            approvalPrompts += 1
            Task { @MainActor in
                approvalManager?.reject(requestId: req.id, reason: "Untrusted shell denied")
            }
        }
        let customShellRes = try await callTool("create_terminal", arguments: [
            "unique_name": .string("untrusted-bin"),
            "group": .string("Local"),
            "kind": .string("local"),
            "shell": .string("/usr/bin/python3"),
            "open_now": .bool(false),
        ])
        #expect(customShellRes.isError)
        #expect(customShellRes.text.contains("USER_REJECTED"))
        #expect(approvalPrompts == 1)

        // 3. Creating a terminal in a Read-Only group is blocked immediately
        var roGroup = try store.createGroup(name: "ProdReadOnly")
        roGroup.defaultMCPAccess = .readOnly
        try store.updateGroup(roGroup)

        let createInRO = try await callTool("create_terminal", arguments: [
            "unique_name": .string("ro-attempt"),
            "group": .string("ProdReadOnly"),
            "kind": .string("local"),
            "open_now": .bool(false),
        ])
        #expect(createInRO.isError)
        #expect(createInRO.text.contains("MCP_ACCESS_DENIED"))

        // 4. Moving a Read-Only profile out to an Auto-Approve group via rename_terminal is blocked
        let lockedProfile = try store.createProfile(uniqueName: "prod-audit", groupId: roGroup.id, kind: .local)
        var trustedGroup = try store.createGroup(name: "TrustedAuto")
        trustedGroup.defaultMCPAccess = .autoApprove
        try store.updateGroup(trustedGroup)

        let escapeRO = try await callTool("rename_terminal", arguments: [
            "terminal_id": .string(lockedProfile.id.uuidString),
            "new_group": .string("TrustedAuto"),
        ])
        #expect(escapeRO.isError)
        #expect(escapeRO.text.contains("MCP_ACCESS_DENIED"))

        // Moving a normal profile into an Auto-Approve group requires user approval
        let normalGroup = try #require(store.group(named: "Local"))
        let normalProfile = try store.createProfile(uniqueName: "dev-shell", groupId: normalGroup.id, kind: .local, localShell: "/bin/sh")
        let elevateMove = try await callTool("rename_terminal", arguments: [
            "terminal_id": .string(normalProfile.id.uuidString),
            "new_group": .string("TrustedAuto"),
        ])
        #expect(elevateMove.isError)
        #expect(elevateMove.text.contains("USER_REJECTED"))
        #expect(approvalPrompts == 2)

        // 5. Split-chunk send_input ("rm " + "-rf /tmp/x" + enter) is caught before execution!
        let sessionId = try sessionManager.openSession(for: normalProfile, focusTab: false, forceNew: true)
        let chunk1 = try await callTool("send_input", arguments: [
            "session_id": .string(sessionId.uuidString),
            "text": .string("rm "),
        ])
        #expect(!chunk1.isError)

        let chunk2 = try await callTool("send_input", arguments: [
            "session_id": .string(sessionId.uuidString),
            "text": .string("-rf /tmp/nonexistent_sec_test"),
            "key": .string("enter"),
        ])
        #expect(chunk2.isError)
        #expect(chunk2.text.contains("USER_REJECTED"))
        #expect(approvalPrompts == 3)

        // Discard the partial "rm " left in the shell input line before testing output scrubbing
        // (use ctrl+u line-kill rather than ctrl+c so SIGINT cannot race /bin/sh startup before interactive trap setup)
        _ = try await callTool("send_input", arguments: [
            "session_id": .string(sessionId.uuidString),
            "key": .string("ctrl+u"),
        ])

        // 6. Special Key values are scrubbed across read_terminal_output, run_command, and resources/read
        let secretToken = "ULTRA_SECRET_TOKEN_889900"
        specialKeyStore.update(slot: 2, label: "deploy-token", value: secretToken, appendEnter: false)
        let runEcho = try await callTool("run_command", arguments: [
            "session_id": .string(sessionId.uuidString),
            "command": .string("echo LEAK_\(secretToken)_END"),
            "timeout_seconds": .int(3),
        ])
        #expect(!runEcho.isError)
        #expect(!runEcho.text.contains(secretToken))
        #expect(runEcho.text.contains("LEAK_[REDACTED_SPECIAL_KEY_#2]_END"))

        let outCheck = try await callTool("read_terminal_output", arguments: [
            "session_id": .string(sessionId.uuidString),
            "since_seq": .int(0),
        ])
        #expect(!outCheck.text.contains(secretToken))
        #expect(outCheck.text.contains("[REDACTED_SPECIAL_KEY_#2]"))

        sessionManager.closeSession(bySessionId: sessionId)
    }
}
