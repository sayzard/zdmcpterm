import Foundation
import Testing
@testable import ZDMCPTermCore

/// Pins what the Windows app's MCP router (C#, `windows/`) must answer: requests against the workspace in
/// `Fixtures/workspace/workspace-macos.json` with no live sessions, in English, and the responses this app gives.
/// The calls cover the JSON-RPC methods, resources, the listing tools, and each tool's argument and lookup errors;
/// results that hold file paths or times (export, snapshots) are left to the ported tests.
///
/// `Fixtures/mcp/router-macos.json` holds them; run with `ZD_WRITE_FIXTURES=1` to write it again after a
/// deliberate change. Responses are stored parsed, since Swift writes a response's keys in no fixed order. A
/// terminal created during the run has a new id each time, so its id and short id are written as
/// `<NEW:name>` and `<new:name>`.
///
/// In `LocalizationTests` because it switches the language, and that suite runs one test at a time.
extension LocalizationTests {
    static let routerFixtureURL = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/mcp/router-macos.json")

    static let routerWorkspaceURL = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/workspace/workspace-macos.json")

    /// Request bodies, sent in this order to one router. The workspace is in strict mode; every MCP approval
    /// is granted once.
    static let routerRequests: [String] = [
        #"{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}"#,
        #"{"jsonrpc":"2.0","id":"p-1","method":"ping"}"#,
        #"{"jsonrpc":"2.0","method":"notifications/initialized"}"#,
        #"{"jsonrpc":"2.0","id":2,"method":"notifications/initialized"}"#,
        #"{"jsonrpc":"2.0","id":3,"method":"tools/run"}"#,
        #"{"jsonrpc":"2.0","id":4,"method":"resources/list"}"#,
        #"{"jsonrpc":"2.0","id":5,"method":"resources/templates/list"}"#,
        #"{"jsonrpc":"2.0","id":6,"method":"resources/read","params":{}}"#,
        #"{"jsonrpc":"2.0","id":7,"method":"resources/read","params":{"uri":"zdmcpterm://groups"}}"#,
        #"{"jsonrpc":"2.0","id":8,"method":"resources/read","params":{"uri":"zdmcpterm://terminals/local-main/screen"}}"#,
        #"{"jsonrpc":"2.0","id":9,"method":"resources/read","params":{"uri":"zdmcpterm://terminals/ghost/log"}}"#,
        #"{"jsonrpc":"2.0","id":10,"method":"resources/read","params":{"uri":"zdmcpterm://terminals/%zz/screen"}}"#,
        #"{"jsonrpc":"2.0","id":11,"method":"resources/read","params":{"uri":"zdmcpterm://terminals/local-main"}}"#,
        #"{"jsonrpc":"2.0","id":12,"method":"resources/read","params":{"uri":"zdmcpterm://elsewhere"}}"#,
        #"{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"format_disk","arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"list_groups"}}"#,
        #"{"jsonrpc":"2.0","id":16,"method":"tools/call","params":{"name":"list_terminals","arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":17,"method":"tools/call","params":{"name":"list_terminals","arguments":{"group":"운영 서버"}}}"#,
        #"{"jsonrpc":"2.0","id":18,"method":"tools/call","params":{"name":"list_terminals","arguments":{"kind":"SSH"}}}"#,
        #"{"jsonrpc":"2.0","id":19,"method":"tools/call","params":{"name":"list_terminals","arguments":{"status":"running"}}}"#,
        #"{"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"list_special_keys","arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":21,"method":"tools/call","params":{"name":"read_focused_terminal","arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":22,"method":"tools/call","params":{"name":"read_terminal_screen","arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":23,"method":"tools/call","params":{"name":"read_terminal_screen","arguments":{"unique_name":" ghost "}}}"#,
        #"{"jsonrpc":"2.0","id":24,"method":"tools/call","params":{"name":"read_terminal_screen","arguments":{"unique_name":"LOCAL-MAIN"}}}"#,
        #"{"jsonrpc":"2.0","id":25,"method":"tools/call","params":{"name":"read_terminal_screen","arguments":{"session_id":"zzzzzzzz"}}}"#,
        #"{"jsonrpc":"2.0","id":26,"method":"tools/call","params":{"name":"read_terminal_screen","arguments":{"terminal_id":"aaaaaaaa-0000-4000-8000-000000000003"}}}"#,
        ##"{"jsonrpc":"2.0","id":27,"method":"tools/call","params":{"name":"read_terminal_screen","arguments":{"session_id":"#AAAAAAAA"}}}"##,
        #"{"jsonrpc":"2.0","id":28,"method":"tools/call","params":{"name":"read_terminal_output","arguments":{"unique_name":"prod-db"}}}"#,
        #"{"jsonrpc":"2.0","id":29,"method":"tools/call","params":{"name":"send_input","arguments":{"unique_name":"local-main","text":"ls"}}}"#,
        #"{"jsonrpc":"2.0","id":30,"method":"tools/call","params":{"name":"run_command","arguments":{"unique_name":"build-box","command":"ls"}}}"#,
        #"{"jsonrpc":"2.0","id":31,"method":"tools/call","params":{"name":"broadcast_to_group","arguments":{"group":"Local","command":"ls"}}}"#,
        #"{"jsonrpc":"2.0","id":32,"method":"tools/call","params":{"name":"broadcast_to_group","arguments":{"group":"Nowhere","command":"ls"}}}"#,
        #"{"jsonrpc":"2.0","id":33,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"x"}}}"#,
        #"{"jsonrpc":"2.0","id":34,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"x","group":"Local","kind":"telnet"}}}"#,
        #"{"jsonrpc":"2.0","id":35,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"x","group":"Local","kind":"ssh","ssh_host":"  "}}}"#,
        #"{"jsonrpc":"2.0","id":36,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"x","group":"Local","kind":"ssh","ssh_host":"h","ssh_port":70000}}}"#,
        #"{"jsonrpc":"2.0","id":37,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"x","group":"Local","kind":"local","shell":"bash\u0007"}}}"#,
        #"{"jsonrpc":"2.0","id":38,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"BUILD-BOX","group":"Local","kind":"local","open_now":false}}}"#,
        #"{"jsonrpc":"2.0","id":39,"method":"tools/call","params":{"name":"create_terminal","arguments":{"unique_name":"fixture-new","group":"Fixture Group","kind":"ssh","ssh_host":"10.0.0.9","ssh_user":"ops","ssh_port":2200,"open_now":false}}}"#,
        #"{"jsonrpc":"2.0","id":40,"method":"tools/call","params":{"name":"list_terminals","arguments":{"group":"fixture group"}}}"#,
        #"{"jsonrpc":"2.0","id":41,"method":"tools/call","params":{"name":"open_terminal","arguments":{"unique_name":"ghost"}}}"#,
        #"{"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"close_terminal","arguments":{"unique_name":"ghost"}}}"#,
        #"{"jsonrpc":"2.0","id":43,"method":"tools/call","params":{"name":"rename_terminal","arguments":{"unique_name":"local-main"}}}"#,
        #"{"jsonrpc":"2.0","id":44,"method":"tools/call","params":{"name":"rename_terminal","arguments":{"unique_name":"local-main","new_unique_name":"Build-Box"}}}"#,
        #"{"jsonrpc":"2.0","id":55,"method":"tools/call","params":{"name":"rename_terminal","arguments":{"unique_name":"fixture-new","new_unique_name":"fixture-renamed","new_group":"Local"}}}"#,
        #"{"jsonrpc":"2.0","id":45,"method":"tools/call","params":{"name":"reconnect_terminal","arguments":{"unique_name":"ghost"}}}"#,
        #"{"jsonrpc":"2.0","id":46,"method":"tools/call","params":{"name":"send_special_key","arguments":{"unique_name":"local-main","slot":4}}}"#,
        #"{"jsonrpc":"2.0","id":47,"method":"tools/call","params":{"name":"send_special_key","arguments":{"unique_name":"local-main","slot":1}}}"#,
        #"{"jsonrpc":"2.0","id":48,"method":"tools/call","params":{"name":"request_special_key_approval","arguments":{"slot":1,"unique_name":"prod-db"}}}"#,
        #"{"jsonrpc":"2.0","id":49,"method":"tools/call","params":{"name":"request_special_key_approval","arguments":{"slot":2}}}"#,
        #"{"jsonrpc":"2.0","id":50,"method":"tools/call","params":{"name":"request_terminal_approval","arguments":{"unique_name":"ghost"}}}"#,
        #"{"jsonrpc":"2.0","id":51,"method":"tools/call","params":{"name":"request_terminal_approval","arguments":{"unique_name":"prod-db"}}}"#,
        #"{"jsonrpc":"2.0","id":52,"method":"tools/call","params":{"name":"import_terminals","arguments":{}}}"#,
        #"{"jsonrpc":"2.0","id":53,"method":"tools/call","params":{"name":"import_terminals","arguments":{"json":"{\"groups\":[{\"name\":\"Evil\",\"terminals\":[{\"uniqueName\":\"evil-box\",\"kind\":\"ssh\",\"ssh\":{\"host\":\"10.0.0.5\",\"port\":22,\"extraArgs\":[\"-oProxyCommand=sh -c id\"],\"useSSHConfigAlias\":false}}]}]}"}}}"#,
        #"{"jsonrpc":"2.0","id":54,"method":"tools/call","params":{"name":"import_terminals","arguments":{"json":"not json"}}}"#,
    ]

    /// The text of a response with the ids of terminals created during the run replaced (see the type comment).
    @MainActor
    static func maskNewTerminals(_ text: String, in store: WorkspaceStore, known: Set<UUID>) -> String {
        var masked = text
        for profile in store.profiles where !known.contains(profile.id) {
            masked = masked.replacingOccurrences(of: profile.id.uuidString, with: "<NEW:\(profile.uniqueName)>")
            masked = masked.replacingOccurrences(of: profile.shortId, with: "<new:\(profile.uniqueName)>")
        }
        return masked
    }

    @MainActor
    static func routerFixture() async throws -> [[String: Any]] {
        let previous = L10n.language
        L10n.setLanguage(.english)
        defer { L10n.setLanguage(previous) }

        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-router-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let storeURL = directory.appendingPathComponent("workspace.json")
        try FileManager.default.copyItem(at: routerWorkspaceURL, to: storeURL)
        let store = WorkspaceStore(storageURL: storeURL, seedDefaultsIfEmpty: false)
        let known = Set(store.profiles.map(\.id))

        let approvals = MCPApprovalManager()
        approvals.onApprovalRequested = { [weak approvals] request in
            Task { @MainActor in approvals?.approveOnce(requestId: request.id) }
        }
        let specialKeys = SpecialKeyStore()
        specialKeys.update(slot: 1, label: "root password", value: "FIXTURE_SECRET_1", appendEnter: true)
        let router = MCPToolRouter(
            store: store, sessionManager: HeadlessPTYSessionManager(), approvalManager: approvals, specialKeyStore: specialKeys
        )

        var rows: [[String: Any]] = []
        for body in routerRequests {
            let request = try JSONDecoder().decode(JSONRPCRequest.self, from: Data(body.utf8))
            var row: [String: Any] = ["request": body]
            if let response = await router.handle(request) {
                let text = maskNewTerminals(String(decoding: try JSONEncoder().encode(response), as: UTF8.self), in: store, known: known)
                row["response"] = try JSONSerialization.jsonObject(with: Data(text.utf8))
            } else {
                row["response"] = NSNull()
            }
            rows.append(row)
        }
        return rows
    }

    @MainActor
    @Test func routerResponsesMatchTheFixture() async throws {
        let data = try JSONSerialization.data(
            withJSONObject: ["calls": try await Self.routerFixture()], options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        )
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try data.write(to: Self.routerFixtureURL)
            return
        }
        #expect(try Data(contentsOf: Self.routerFixtureURL) == data, "router-macos.json no longer matches; if the change is deliberate, rewrite it")
    }
}
