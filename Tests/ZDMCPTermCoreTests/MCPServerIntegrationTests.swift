import Foundation
import Testing
@testable import ZDMCPTermCore

@MainActor
struct MCPServerIntegrationTests {
    @Test func fullStreamableHTTPFlowWithAuthAndRealPTY() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-integ-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart
        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)

        let token = "test-secret-token-\(UUID().uuidString)"
        let server = MCPHTTPServer(router: router, authToken: token, requireAuthToken: true)
        try server.start(port: 0)
        defer { server.stop() }

        // Wait for NWListener to bind ephemeral port
        let bindDeadline = Date().addingTimeInterval(3.0)
        while server.boundPort == 0 && Date() < bindDeadline {
            try await Task.sleep(nanoseconds: 25_000_000)
        }
        let port = server.boundPort
        #expect(port > 0)

        let endpoint = URL(string: "http://127.0.0.1:\(port)/mcp")!

        // 1. Unauthorized request rejected with 401
        var unauthReq = URLRequest(url: endpoint)
        unauthReq.httpMethod = "POST"
        unauthReq.setValue("application/json", forHTTPHeaderField: "Content-Type")
        unauthReq.httpBody = Data(#"{"jsonrpc":"2.0","id":1,"method":"ping"}"#.utf8)
        let (_, unauthResp) = try await URLSession.shared.data(for: unauthReq)
        #expect((unauthResp as? HTTPURLResponse)?.statusCode == 401)

        // Helper for authenticated JSON-RPC calls
        func callRPC(_ payload: [String: Any]) async throws -> (HTTPURLResponse, JSONRPCResponse) {
            var req = URLRequest(url: endpoint)
            req.httpMethod = "POST"
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
            req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
            req.httpBody = try JSONSerialization.data(withJSONObject: payload)
            let (data, resp) = try await URLSession.shared.data(for: req)
            let http = try #require(resp as? HTTPURLResponse)
            let decoded = try JSONDecoder().decode(JSONRPCResponse.self, from: data)
            return (http, decoded)
        }

        // 2. initialize
        let (initHTTP, initResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": ["protocolVersion": "2025-03-26", "capabilities": [:], "clientInfo": ["name": "test", "version": "1.0"]],
        ])
        #expect(initHTTP.statusCode == 200)
        #expect(initHTTP.value(forHTTPHeaderField: "Mcp-Session-Id") != nil)
        #expect(initResp.result?["serverInfo"]?["name"]?.stringValue == "zdmcpterm")

        // 3. tools/list -> all 21 tools present (including reconnect_terminal, special keys, pre-approval, and inventory backup/reset tools)
        let (_, listResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 2,
            "method": "tools/list",
        ])
        let tools = listResp.result?["tools"]?.arrayValue ?? []
        #expect(tools.count == 21)
        #expect(tools.contains { $0["name"]?.stringValue == "read_focused_terminal" })
        #expect(tools.contains { $0["name"]?.stringValue == "reconnect_terminal" })
        #expect(tools.contains { $0["name"]?.stringValue == "list_special_keys" })
        #expect(tools.contains { $0["name"]?.stringValue == "send_special_key" })
        #expect(tools.contains { $0["name"]?.stringValue == "request_terminal_approval" })
        #expect(tools.contains { $0["name"]?.stringValue == "request_special_key_approval" })
        #expect(tools.contains { $0["name"]?.stringValue == "list_terminal_snapshots" })
        #expect(tools.contains { $0["name"]?.stringValue == "export_terminals" })
        #expect(tools.contains { $0["name"]?.stringValue == "import_terminals" })
        #expect(tools.contains { $0["name"]?.stringValue == "reset_terminals" })

        // 4. create_terminal -> launches real /bin/sh PTY
        let (_, createResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 3,
            "method": "tools/call",
            "params": [
                "name": "create_terminal",
                "arguments": [
                    "unique_name": "mcp-runner",
                    "group": "Automation",
                    "kind": "local",
                    "shell": "/bin/sh",
                    "open_now": true,
                ],
            ],
        ])
        #expect(createResp.result?["isError"]?.boolValue == false)
        let createdProfile = try #require(store.profile(named: "mcp-runner"))
        let createdTerminalId = createdProfile.id.uuidString
        let createdShortId = createdProfile.shortId

        // Duplicate name via MCP must fail with isError = true
        let (_, dupResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 4,
            "method": "tools/call",
            "params": [
                "name": "create_terminal",
                "arguments": [
                    "unique_name": "MCP-RUNNER",
                    "group": "Automation",
                    "kind": "local",
                ],
            ],
        ])
        #expect(dupResp.result?["isError"]?.boolValue == true)

        // 5. run_command targeted strictly by terminal_id (UUID) without unique_name
        let (_, runResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 5,
            "method": "tools/call",
            "params": [
                "name": "run_command",
                "arguments": [
                    "terminal_id": createdTerminalId,
                    "command": "echo HELLO_FROM_MCP_INTEGRATION",
                    "timeout_seconds": 3,
                ],
            ],
        ])
        let runText = runResp.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
        #expect(runResp.result?["isError"]?.boolValue == false)
        #expect(runText.contains("HELLO_FROM_MCP_INTEGRATION"))
        #expect(runText.contains(createdTerminalId))

        // 6. read_terminal_screen targeted strictly by 8-char short_id
        let (_, screenResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 6,
            "method": "tools/call",
            "params": [
                "name": "read_terminal_screen",
                "arguments": ["terminal_id": "#\(createdShortId)", "lines": 50],
            ],
        ])
        let screenText = screenResp.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
        #expect(screenText.contains("HELLO_FROM_MCP_INTEGRATION"))

        // 7. Dangerous command triggers interactive approval -> reject flow
        approvalManager.onApprovalRequested = { [weak approvalManager] req in
            Task { @MainActor in
                approvalManager?.reject(requestId: req.id, reason: "Blocked in integration test")
            }
        }
        let (_, dangerResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 7,
            "method": "tools/call",
            "params": [
                "name": "run_command",
                "arguments": [
                    "unique_name": "mcp-runner",
                    "command": "sudo rm -rf /tmp/nonexistent",
                ],
            ],
        ])
        #expect(dangerResp.result?["isError"]?.boolValue == true)
        let dangerText = dangerResp.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
        #expect(dangerText.contains("USER_REJECTED"))

        // 8. broadcast_to_group across two active terminals (with auto-approve)
        let (_, createSecondResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 8,
            "method": "tools/call",
            "params": [
                "name": "create_terminal",
                "arguments": [
                    "unique_name": "mcp-runner-2",
                    "group": "Automation",
                    "kind": "local",
                    "shell": "/bin/sh",
                    "open_now": true,
                ],
            ],
        ])
        #expect(createSecondResp.result?["isError"]?.boolValue == false)

        approvalManager.onApprovalRequested = { [weak approvalManager] req in
            Task { @MainActor in
                approvalManager?.approveOnce(requestId: req.id)
            }
        }
        let (_, broadcastResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 9,
            "method": "tools/call",
            "params": [
                "name": "broadcast_to_group",
                "arguments": [
                    "group": "Automation",
                    "command": "echo BROADCAST_OK_99",
                ],
            ],
        ])
        #expect(broadcastResp.result?["isError"]?.boolValue == false)
        try await Task.sleep(nanoseconds: 300_000_000)

        let (_, screen2Resp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 10,
            "method": "tools/call",
            "params": [
                "name": "read_terminal_screen",
                "arguments": ["unique_name": "mcp-runner-2", "lines": 50],
            ],
        ])
        let screen2Text = screen2Resp.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
        #expect(screen2Text.contains("BROADCAST_OK_99"))

        // 9. close_terminal cleans up live PTYs
        let (_, closeResp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 11,
            "method": "tools/call",
            "params": [
                "name": "close_terminal",
                "arguments": ["unique_name": "mcp-runner"],
            ],
        ])
        #expect(closeResp.result?["isError"]?.boolValue == false)

        let (_, close2Resp) = try await callRPC([
            "jsonrpc": "2.0",
            "id": 12,
            "method": "tools/call",
            "params": [
                "name": "close_terminal",
                "arguments": ["unique_name": "mcp-runner-2"],
            ],
        ])
        #expect(close2Resp.result?["isError"]?.boolValue == false)
    }

    @Test func stdioBridgeForwardsJSONRPCOverStdinStdout() async throws {
        let projectRoot = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()

        let candidates = [
            projectRoot.appendingPathComponent(".build/debug/zdmcpterm-mcp"),
            projectRoot.appendingPathComponent(".build/arm64-apple-macosx/debug/zdmcpterm-mcp"),
            projectRoot.appendingPathComponent(".build/out/Products/Debug/zdmcpterm-mcp"),
        ]
        let bridgeURL = try #require(
            candidates.first(where: { FileManager.default.isExecutableFile(atPath: $0.path) }),
            "Expected built zdmcpterm-mcp binary in .build output directory"
        )

        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-stdio-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")
        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)
        let token = "stdio-test-token"
        let server = MCPHTTPServer(router: router, authToken: token, requireAuthToken: true)
        try server.start(port: 0)
        defer { server.stop() }

        let deadline = Date().addingTimeInterval(3.0)
        while server.boundPort == 0 && Date() < deadline {
            try await Task.sleep(nanoseconds: 25_000_000)
        }
        let port = server.boundPort
        #expect(port > 0)

        let proc = Process()
        proc.executableURL = bridgeURL
        proc.arguments = ["--url", "http://127.0.0.1:\(port)/mcp", "--token", token]
        let stdinPipe = Pipe()
        let stdoutPipe = Pipe()
        proc.standardInput = stdinPipe
        proc.standardOutput = stdoutPipe
        let requests = [
            #"{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"stdio-test","version":"1.0"}}}"#,
            #"{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_groups","arguments":{}}}"#,
        ].joined(separator: "\n") + "\n"

        let exitStatus: Int32 = await withCheckedContinuation { continuation in
            proc.terminationHandler = { finished in
                continuation.resume(returning: finished.terminationStatus)
            }
            do {
                try proc.run()
                stdinPipe.fileHandleForWriting.write(Data(requests.utf8))
                try stdinPipe.fileHandleForWriting.close()
            } catch {
                continuation.resume(returning: -1)
            }
        }
        #expect(exitStatus == 0)

        let outData = stdoutPipe.fileHandleForReading.readDataToEndOfFile()
        let outText = String(decoding: outData, as: UTF8.self)
        let lines = outText.split(separator: "\n").map(String.init)
        #expect(lines.count == 2)
        #expect(lines[0].contains("\"zdmcpterm\""))
        #expect(lines[1].contains("Local"))
    }

    @Test func listTerminalsReportsRenamedTabTitles() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-title-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart
        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)

        func callTool(_ name: String, arguments: [String: JSONValue]) async throws -> (isError: Bool, text: String, json: [String: Any]?) {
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

        let create = try await callTool("create_terminal", arguments: [
            "unique_name": .string("titled-host"),
            "group": .string("TitleTest"),
            "kind": .string("local"),
            "shell": .string("/bin/sh"),
            "open_now": .bool(true),
        ])
        #expect(!create.isError)
        let session1Id = try #require(create.json?["session_id"] as? String)

        let open2 = try await callTool("open_terminal", arguments: [
            "unique_name": .string("titled-host"),
            "new_session": .bool(true),
        ])
        #expect(!open2.isError)
        let session2Id = try #require(open2.json?["session_id"] as? String)

        // The user renames the second tab
        sessionManager.setCustomTitle("  log tail  ", forSessionId: try #require(UUID(uuidString: session2Id)))

        let list = try await callTool("list_terminals", arguments: ["group": .string("TitleTest")])
        #expect(!list.isError)
        let items = try #require(list.json?["terminals"] as? [[String: Any]])
        let first = try #require(items.first { $0["session_id"] as? String == session1Id })
        let second = try #require(items.first { $0["session_id"] as? String == session2Id })

        #expect(first["title"] as? String == "titled-host")
        #expect(first["custom_title"] is NSNull)
        #expect(second["title"] as? String == "log tail")
        #expect(second["custom_title"] as? String == "log tail")

        // Ambiguity errors name each pane by its tab title
        let ambiguous = try await callTool("run_command", arguments: [
            "unique_name": .string("titled-host"),
            "command": .string("echo SHOULD_NOT_RUN"),
        ])
        #expect(ambiguous.isError)
        #expect(ambiguous.text.contains("\"log tail\""))
        #expect(ambiguous.text.contains("\"titled-host\""))

        // Clearing the title restores the default name
        sessionManager.setCustomTitle("", forSessionId: try #require(UUID(uuidString: session2Id)))
        let relist = try await callTool("list_terminals", arguments: ["group": .string("TitleTest")])
        let relisted = try #require((relist.json?["terminals"] as? [[String: Any]])?.first { $0["session_id"] as? String == session2Id })
        #expect(relisted["title"] as? String == "titled-host #2")
        #expect(relisted["custom_title"] is NSNull)

        sessionManager.closeSessions(for: try #require(store.profile(named: "titled-host")?.id))
    }

    @Test func multipleSplitSessionsForSameProfileRouteStrictlyBySessionId() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-split-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart
        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)

        func callTool(_ name: String, arguments: [String: JSONValue]) async throws -> (isError: Bool, text: String, json: [String: Any]?) {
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

        // 1. Create single profile ("shared-host") and open session #1
        let create = try await callTool("create_terminal", arguments: [
            "unique_name": .string("shared-host"),
            "group": .string("SplitTest"),
            "kind": .string("local"),
            "shell": .string("/bin/sh"),
            "open_now": .bool(true),
        ])
        #expect(!create.isError)
        let session1Id = try #require(create.json?["session_id"] as? String)
        let session1Short = try #require(create.json?["short_id"] as? String)

        // 2. Open a second independent split session for the exact same profile
        let open2 = try await callTool("open_terminal", arguments: [
            "unique_name": .string("shared-host"),
            "new_session": .bool(true),
        ])
        #expect(!open2.isError)
        let session2Id = try #require(open2.json?["session_id"] as? String)
        let session2Short = try #require(open2.json?["short_id"] as? String)
        #expect(session1Id != session2Id)
        #expect(open2.json?["session_index"] as? Int == 2)

        // 3. list_terminals must list BOTH live split sessions with distinct session_id / short_id
        let list = try await callTool("list_terminals", arguments: ["group": .string("SplitTest")])
        #expect(!list.isError)
        let items = try #require(list.json?["terminals"] as? [[String: Any]])
        #expect(items.count == 2)
        let listedIds = Set(items.compactMap { $0["session_id"] as? String })
        #expect(listedIds == Set([session1Id, session2Id]))
        let listedIndices = Set(items.compactMap { $0["session_index"] as? Int })
        #expect(listedIndices == Set([1, 2]))

        // 4. Targeting by unique_name alone must FAIL with ambiguity listing both session IDs
        let ambiguous = try await callTool("run_command", arguments: [
            "unique_name": .string("shared-host"),
            "command": .string("echo SHOULD_NOT_MIX"),
        ])
        #expect(ambiguous.isError)
        #expect(ambiguous.text.contains(session1Id))
        #expect(ambiguous.text.contains(session2Id))

        // 5. Targeting strictly by session_id (UUID) and terminal_id (#short_id) isolates each pane
        let run1 = try await callTool("run_command", arguments: [
            "session_id": .string(session1Id),
            "command": .string("echo PANE_ONE_ONLY"),
            "timeout_seconds": .int(3),
        ])
        #expect(!run1.isError)
        #expect(run1.text.contains("PANE_ONE_ONLY"))

        let run2 = try await callTool("run_command", arguments: [
            "terminal_id": .string("#\(session2Short)"),
            "command": .string("echo PANE_TWO_ONLY"),
            "timeout_seconds": .int(3),
        ])
        #expect(!run2.isError)
        #expect(run2.text.contains("PANE_TWO_ONLY"))

        let screen1 = try await callTool("read_terminal_screen", arguments: [
            "session_id": .string("#\(session1Short)"),
            "lines": .int(50),
        ])
        let screen2 = try await callTool("read_terminal_screen", arguments: [
            "session_id": .string(session2Id),
            "lines": .int(50),
        ])
        #expect(screen1.text.contains("PANE_ONE_ONLY"))
        #expect(!screen1.text.contains("PANE_TWO_ONLY"))
        #expect(screen2.text.contains("PANE_TWO_ONLY"))
        #expect(!screen2.text.contains("PANE_ONE_ONLY"))

        // 6. Closing ONLY session #1 keeps session #2 alive and running
        let close1 = try await callTool("close_terminal", arguments: [
            "session_id": .string(session1Id),
        ])
        #expect(!close1.isError)

        let listAfter = try await callTool("list_terminals", arguments: ["group": .string("SplitTest")])
        let remaining = try #require(listAfter.json?["terminals"] as? [[String: Any]])
        #expect(remaining.count == 1)
        #expect(remaining[0]["session_id"] as? String == session2Id)
        #expect(remaining[0]["status"] as? String == "running")

        // Cleanup session #2
        _ = try await callTool("close_terminal", arguments: ["session_id": .string(session2Id)])
    }

    @Test func disconnectDetectionAndInPlaceReconnectAcrossSimulatedReboot() async throws {
        let tempURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-reconnect-\(UUID().uuidString)")
            .appendingPathComponent("workspace.json")

        let store = WorkspaceStore(storageURL: tempURL, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .autoApprove
        let sessionManager = HeadlessPTYSessionManager()
        let approvalManager = MCPApprovalManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: approvalManager)

        func callTool(_ name: String, arguments: [String: JSONValue]) async throws -> (isError: Bool, text: String, json: [String: Any]?) {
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

        // 1. Open a shell session
        let create = try await callTool("create_terminal", arguments: [
            "unique_name": .string("reboot-box"),
            "group": .string("InstallTest"),
            "kind": .string("local"),
            "shell": .string("/bin/sh"),
            "open_now": .bool(true),
        ])
        #expect(!create.isError)
        let sessionId = try #require(create.json?["session_id"] as? String)

        // 2. Simulate remote reboot disconnecting the shell with exit code 255
        let rebootRun = try await callTool("run_command", arguments: [
            "session_id": .string(sessionId),
            "command": .string("echo REBOOTING_NOW; exit 255"),
            "timeout_seconds": .int(5),
        ])
        #expect(!rebootRun.isError)
        #expect(rebootRun.json?["status"] as? String == "disconnected")
        #expect(rebootRun.json?["disconnected"] as? Bool == true)
        #expect(rebootRun.json?["connected"] as? Bool == false)
        #expect(rebootRun.json?["exit_code"] as? Int == 255)
        let hint = rebootRun.json?["hint"] as? String ?? ""
        #expect(hint.contains("reconnect_terminal"))

        // 3. read_terminal_screen / read_terminal_output / list_terminals all surface disconnected + exit_code
        let screen = try await callTool("read_terminal_screen", arguments: ["session_id": .string(sessionId)])
        #expect(!screen.isError)
        #expect(screen.json?["disconnected"] as? Bool == true)
        #expect(screen.json?["exit_code"] as? Int == 255)

        let out = try await callTool("read_terminal_output", arguments: ["session_id": .string(sessionId), "since_seq": .int(0)])
        #expect(!out.isError)
        #expect(out.json?["disconnected"] as? Bool == true)
        #expect(out.json?["exit_code"] as? Int == 255)

        let listed = try await callTool("list_terminals", arguments: ["group": .string("InstallTest")])
        let items = try #require(listed.json?["terminals"] as? [[String: Any]])
        #expect(items.count == 1)
        #expect(items[0]["status"] as? String == "disconnected")
        #expect(items[0]["disconnected"] as? Bool == true)
        #expect(items[0]["exit_code"] as? Int == 255)

        // 4. Attempting run_command or send_input while disconnected returns clear SESSION_DISCONNECTED error
        let blockedRun = try await callTool("run_command", arguments: [
            "session_id": .string(sessionId),
            "command": .string("uname -a"),
        ])
        #expect(blockedRun.isError)
        #expect(blockedRun.text.contains("SESSION_DISCONNECTED"))
        #expect(blockedRun.text.contains("reconnect_terminal"))

        let blockedSend = try await callTool("send_input", arguments: [
            "session_id": .string(sessionId),
            "text": .string("ls\n"),
        ])
        #expect(blockedSend.isError)
        #expect(blockedSend.text.contains("SESSION_DISCONNECTED"))

        // 5. reconnect_terminal reconnects IN-PLACE preserving the exact same session_id
        let reconnected = try await callTool("reconnect_terminal", arguments: [
            "session_id": .string(sessionId),
            "wait_until_connected": .bool(true),
            "timeout_seconds": .int(10),
        ])
        #expect(!reconnected.isError)
        #expect(reconnected.json?["reconnected"] as? Bool == true)
        #expect(reconnected.json?["connected"] as? Bool == true)
        #expect(reconnected.json?["status"] as? String == "running")
        #expect(reconnected.json?["session_id"] as? String == sessionId)
        #expect(reconnected.json?["attempts"] as? Int == 1)

        // 6. Calling reconnect_terminal again while running reports already_connected=true without restarting
        let already = try await callTool("reconnect_terminal", arguments: [
            "session_id": .string(sessionId),
        ])
        #expect(!already.isError)
        #expect(already.json?["already_connected"] as? Bool == true)
        #expect(already.json?["connected"] as? Bool == true)

        // 7. Subsequent automation command succeeds on the reconnected session
        let postReboot = try await callTool("run_command", arguments: [
            "session_id": .string(sessionId),
            "command": .string("echo POST_REBOOT_INSTALL_OK"),
            "timeout_seconds": .int(3),
        ])
        #expect(!postReboot.isError)
        #expect(postReboot.json?["disconnected"] as? Bool == false)
        #expect(postReboot.json?["status"] as? String == "running")
        #expect(postReboot.text.contains("POST_REBOOT_INSTALL_OK"))

        // Cleanup
        _ = try await callTool("close_terminal", arguments: ["session_id": .string(sessionId)])
    }
}
