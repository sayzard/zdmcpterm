import Foundation
import Testing
@testable import ZDMCPTermCore

@MainActor
struct FocusContextTests {
    private func temporaryFolder(_ name: String) throws -> URL {
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-\(name)-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        // The kernel reports `/private/var/...`; `resolvingSymlinksInPath()` would drop `/private`.
        let real = try #require(realpath(url.path, nil))
        defer { free(real) }
        return URL(fileURLWithPath: String(cString: real), isDirectory: true)
    }

    private func decode(_ data: Data) throws -> [String: Any] {
        try #require(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    // MARK: - read_focused_terminal

    @Test func readFocusedTerminalReturnsTheFocusedSessionAndItsDirectory() async throws {
        let workspace = try temporaryFolder("focus-ws").appendingPathComponent("workspace.json")
        let project = try temporaryFolder("focus-project")
        let store = WorkspaceStore(storageURL: workspace, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart
        let sessionManager = HeadlessPTYSessionManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: MCPApprovalManager())

        func callTool(_ name: String, _ arguments: [String: JSONValue] = [:]) async throws -> [String: Any] {
            let request = JSONRPCRequest(
                jsonrpc: "2.0", id: .int(1), method: "tools/call",
                params: .object(["name": .string(name), "arguments": .object(arguments)])
            )
            let response = try #require(await router.handle(request))
            #expect(response.result?["isError"]?.boolValue != true)
            let text = response.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
            return try #require(try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        }

        // No pane has focus yet.
        let unfocused = try await callTool("read_focused_terminal")
        #expect(unfocused["focused"] as? Bool == false)

        let created = try await callTool("create_terminal", [
            "unique_name": .string("focus-host"),
            "group": .string("FocusTest"),
            "kind": .string("local"),
            "shell": .string("/bin/sh"),
            "working_dir": .string(project.path),
            "open_now": .bool(true),
        ])
        let sessionText = try #require(created["session_id"] as? String)
        let sessionId = try #require(UUID(uuidString: sessionText))
        let profileId = try #require(store.profile(named: "focus-host")?.id)
        defer { sessionManager.closeSessions(for: profileId) }
        sessionManager.focusedSessionId = sessionId
        sessionManager.setCustomTitle("build log", forSessionId: sessionId)

        _ = try await callTool("run_command", [
            "session_id": .string(sessionId.uuidString),
            "command": .string("echo FOCUS_MARKER_42"),
        ])
        let focused = try await callTool("read_focused_terminal", ["lines": .int(50)])
        #expect(focused["focused"] as? Bool == true)
        #expect(focused["session_id"] as? String == sessionId.uuidString)
        #expect(focused["title"] as? String == "build log")
        #expect(focused["group"] as? String == "FocusTest")
        #expect(focused["working_directory"] as? String == project.path)
        #expect((focused["screen"] as? String)?.contains("FOCUS_MARKER_42") == true)

        // The directory follows the shell's `cd`.
        let nested = project.appendingPathComponent("nested")
        try FileManager.default.createDirectory(at: nested, withIntermediateDirectories: true)
        _ = try await callTool("run_command", [
            "session_id": .string(sessionId.uuidString),
            "command": .string("cd nested && echo MOVED"),
        ])
        let moved = try await callTool("read_focused_terminal")
        #expect(moved["working_directory"] as? String == nested.path)
    }

    // MARK: - zdmcpterm-mcp focus-context over HTTP

    @Test func providerReadsTheFocusedTerminalThroughTheMCPServer() async throws {
        let workspace = try temporaryFolder("focus-http-ws").appendingPathComponent("workspace.json")
        let repository = try temporaryFolder("focus-http-repo")
        let git = repository.appendingPathComponent(".git")
        try FileManager.default.createDirectory(at: git, withIntermediateDirectories: true)
        try "ref: refs/heads/fix/login\n".write(to: git.appendingPathComponent("HEAD"), atomically: true, encoding: .utf8)

        let store = WorkspaceStore(storageURL: workspace, seedDefaultsIfEmpty: true)
        store.securityPolicy.mode = .smart
        let sessionManager = HeadlessPTYSessionManager()
        let router = MCPToolRouter(store: store, sessionManager: sessionManager, approvalManager: MCPApprovalManager())
        let token = "focus-token-\(UUID().uuidString)"
        let server = MCPHTTPServer(router: router, authToken: token, requireAuthToken: true)
        try server.start(port: 0)
        defer { server.stop() }
        let bindDeadline = Date().addingTimeInterval(3.0)
        while server.boundPort == 0 && Date() < bindDeadline {
            try await Task.sleep(nanoseconds: 25_000_000)
        }
        let endpoint = try #require(URL(string: "http://127.0.0.1:\(server.boundPort)/mcp"))
        let request = Data(#"{"protocol":"focus-context","version":1,"purpose":"dictation","maxCharacters":3000}"#.utf8)

        let idle = try decode(await FocusContextProvider.run(input: request, endpoint: endpoint, token: token))
        #expect((idle["error"] as? [String: Any])?["code"] as? String == "no_focus")

        func callTool(_ name: String, _ arguments: [String: JSONValue]) async throws -> [String: Any] {
            let call = JSONRPCRequest(
                jsonrpc: "2.0", id: .int(1), method: "tools/call",
                params: .object(["name": .string(name), "arguments": .object(arguments)])
            )
            let response = try #require(await router.handle(call))
            let text = response.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
            return try #require(try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        }
        let created = try await callTool("create_terminal", [
            "unique_name": .string("focus-http"), "group": .string("FocusHTTP"), "kind": .string("local"),
            "shell": .string("/bin/sh"), "working_dir": .string(repository.path), "open_now": .bool(true),
        ])
        let sessionText = try #require(created["session_id"] as? String)
        let sessionId = try #require(UUID(uuidString: sessionText))
        let profileId = try #require(store.profile(named: "focus-http")?.id)
        defer { sessionManager.closeSessions(for: profileId) }
        sessionManager.focusedSessionId = sessionId
        _ = try await callTool("run_command", [
            "session_id": .string(sessionText), "command": .string("echo HTTP_FOCUS_MARKER"),
        ])

        let context = try decode(await FocusContextProvider.run(input: request, endpoint: endpoint, token: token))
        #expect(context["ok"] as? Bool == true)
        let result = try #require(context["result"] as? [String: Any])
        let sections = try #require(result["sections"] as? [[String: Any]])
        let project = try #require(sections.first?["text"] as? String)
        #expect(project.contains("Working directory: \(repository.path)"))
        #expect(project.contains("Git branch: fix/login"))
        #expect((sections.last?["text"] as? String)?.contains("HTTP_FOCUS_MARKER") == true)

        let refused = try decode(await FocusContextProvider.run(input: request, endpoint: endpoint, token: "wrong"))
        #expect((refused["error"] as? [String: Any])?["code"] as? String == "not_running")
    }

    // MARK: - Provider response

    @Test func buildsTheProtocolResponseFromTheFocusedTerminal() throws {
        let screen = (1...300).map { "line \($0)" }.joined(separator: "\n") + "\n\n"
        let terminal: [String: Any] = [
            "focused": true, "title": "zdmcpterm", "custom_title": "dev server", "group": "Work",
            "kind": "local", "working_directory": "/Users/me/src/api", "screen": screen,
        ]
        let data = FocusContextProvider.response(fromFocusedTerminal: terminal, maxCharacters: 800) { _ in "fix/login" }
        let object = try decode(data)
        #expect(object["ok"] as? Bool == true)
        let result = try #require(object["result"] as? [String: Any])
        #expect(result["title"] as? String == "dev server — api")
        let sections = try #require(result["sections"] as? [[String: Any]])
        let project = try #require(sections.first?["text"] as? String)
        #expect(project.contains("Terminal: dev server (group Work)"))
        #expect(project.contains("Working directory: /Users/me/src/api"))
        #expect(project.contains("Git branch: fix/login"))
        let recent = try #require(sections.last?["text"] as? String)
        #expect(sections.last?["kind"] as? String == "terminal")
        #expect(recent.hasSuffix("line 300"), "The newest lines stay")
        #expect(recent.hasPrefix("line "), "The text starts at a line boundary")
        #expect(project.count + recent.count <= 800)
    }

    @Test func describesSSHSessionsWithoutADirectory() throws {
        let terminal: [String: Any] = [
            "focused": true, "title": "prod", "group": "Servers", "kind": "ssh",
            "ssh_host": "db.example.com", "ssh_user": "deploy", "working_directory": NSNull(), "screen": "$ uptime",
        ]
        let object = try decode(FocusContextProvider.response(fromFocusedTerminal: terminal, maxCharacters: 6000))
        let sections = try #require((object["result"] as? [String: Any])?["sections"] as? [[String: Any]])
        let project = try #require(sections.first?["text"] as? String)
        #expect(project == "Terminal: prod (group Servers, SSH deploy@db.example.com)")
    }

    @Test func reportsNoFocusAndUnreadableResponses() throws {
        let none = try decode(FocusContextProvider.response(fromFocusedTerminal: ["focused": false], maxCharacters: 6000))
        #expect(none["ok"] as? Bool == false)
        #expect((none["error"] as? [String: Any])?["code"] as? String == "no_focus")

        let toolError = #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"Unknown tool"}],"isError":true}}"#
        #expect(FocusContextProvider.focusedTerminal(fromToolResponse: Data(toolError.utf8)) == nil)
        let success = #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":false}"}],"isError":false}}"#
        #expect(FocusContextProvider.focusedTerminal(fromToolResponse: Data(success.utf8))?["focused"] as? Bool == false)
    }

    @Test func readsTheCharacterLimitFromTheRequest() {
        #expect(FocusContextProvider.requestedMaxCharacters(in: nil) == FocusContextProvider.defaultMaxCharacters)
        #expect(FocusContextProvider.requestedMaxCharacters(in: Data(#"{"maxCharacters":12000}"#.utf8)) == 12000)
        #expect(FocusContextProvider.requestedMaxCharacters(in: Data(#"{"maxCharacters":10}"#.utf8)) == 500)
        #expect(FocusContextProvider.requestedMaxCharacters(in: Data("not json".utf8)) == FocusContextProvider.defaultMaxCharacters)
    }

    // MARK: - Git branch

    @Test func readsTheBranchFromAnyFolderInTheRepository() throws {
        let repository = try temporaryFolder("git")
        let git = repository.appendingPathComponent(".git")
        try FileManager.default.createDirectory(at: git, withIntermediateDirectories: true)
        try "ref: refs/heads/feature/focus-context\n".write(to: git.appendingPathComponent("HEAD"), atomically: true, encoding: .utf8)
        let deep = repository.appendingPathComponent("Sources/App")
        try FileManager.default.createDirectory(at: deep, withIntermediateDirectories: true)

        #expect(FocusContextProvider.gitBranch(at: repository.path) == "feature/focus-context")
        #expect(FocusContextProvider.gitBranch(at: deep.path) == "feature/focus-context")

        try "3f2a9c1d0e\n".write(to: git.appendingPathComponent("HEAD"), atomically: true, encoding: .utf8)
        #expect(FocusContextProvider.gitBranch(at: repository.path) == "detached at 3f2a9c1")
    }

    @Test func followsTheGitdirFileOfALinkedWorktree() throws {
        let main = try temporaryFolder("git-main")
        let worktreeGit = main.appendingPathComponent(".git/worktrees/review")
        try FileManager.default.createDirectory(at: worktreeGit, withIntermediateDirectories: true)
        try "ref: refs/heads/review\n".write(to: worktreeGit.appendingPathComponent("HEAD"), atomically: true, encoding: .utf8)
        let worktree = try temporaryFolder("git-worktree")
        try "gitdir: \(worktreeGit.path)\n".write(to: worktree.appendingPathComponent(".git"), atomically: true, encoding: .utf8)

        #expect(FocusContextProvider.gitBranch(at: worktree.path) == "review")
    }

    @Test func hasNoBranchOutsideARepository() throws {
        #expect(FocusContextProvider.gitBranch(at: try temporaryFolder("plain").path) == nil)
        // The walk ends at the root (on macOS 15, `URL.deletingLastPathComponent()` of `/` is `/..`).
        #expect(FocusContextProvider.gitBranch(at: "/") == nil)
    }
}
