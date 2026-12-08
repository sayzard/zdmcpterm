import Darwin
import Foundation
import Testing
@testable import ZDMCPTermCore

/// Pins what the Windows app's MCP HTTP server (C#, `windows/`) must answer: raw HTTP requests sent in order, each
/// on its own TCP connection, to an `MCPHTTPServer` whose router works on `Fixtures/workspace/workspace-macos.json`
/// with no live sessions, in English, and the raw responses this app gives. The requests cover the Host and Origin
/// checks, the order of the checks, the bearer token, request parsing and its limits, JSON-RPC bodies, the session
/// header and the event stream. A step can also change the server's token.
///
/// `Fixtures/mcp/http-macos.json` holds them; run with `ZD_WRITE_FIXTURES=1` to write it again after a deliberate
/// change. `{PORT}` in a request stands for the server's port. A response is stored as its head (status line and
/// headers, with a new session id written as `<SESSION>`) and its body; a JSON body is also stored parsed, since
/// Swift writes a response's keys in no fixed order. A request that gets no response has an empty head and body.
///
/// In `LocalizationTests` because it switches the language, and that suite runs one test at a time.
extension LocalizationTests {
    static let httpFixtureURL = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/mcp/http-macos.json")

    static let httpToken = "fixture-token"

    /// A request: start line, header lines and body, with a `Content-Length` of the body unless one is given.
    static func httpRequest(
        _ startLine: String,
        _ headers: [String] = ["Host: 127.0.0.1:{PORT}"],
        body: String = "",
        contentLength: String? = nil
    ) -> String {
        var lines = [startLine] + headers
        if let contentLength {
            lines.append("Content-Length: \(contentLength)")
        } else if !body.isEmpty {
            lines.append("Content-Length: \(body.utf8.count)")
        }
        return lines.joined(separator: "\r\n") + "\r\n\r\n" + body
    }

    static let ping = #"{"jsonrpc":"2.0","id":1,"method":"ping"}"#

    static func authorizedPOST(_ body: String, _ extraHeaders: [String] = []) -> String {
        httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "Authorization: Bearer \(httpToken)"] + extraHeaders, body: body)
    }

    static func healthWithHost(_ host: String) -> String {
        httpRequest("GET /health HTTP/1.1", ["Host: \(host)"])
    }

    static func healthWithOrigin(_ origin: String) -> String {
        httpRequest("GET /health HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "Origin: \(origin)"])
    }

    /// `params` nested `depth` arrays deep inside a ping request (the request object adds one level).
    static func nestedPing(depth: Int) -> String {
        #"{"jsonrpc":"2.0","id":1,"method":"ping","params":"# + String(repeating: "[", count: depth)
            + String(repeating: "]", count: depth) + "}"
    }

    /// The steps, in order. The server starts with `fixture-token` required.
    static func httpSteps() -> [[String: Any]] {
        var steps: [[String: Any]] = []
        func send(_ request: String, shutdownWrite: Bool = false, stream: Bool = false) {
            var step: [String: Any] = ["request": request]
            if shutdownWrite { step["shutdownWrite"] = true }
            if stream { step["stream"] = true }
            steps.append(step)
        }
        func sendBytes(_ bytes: [UInt8]) {
            steps.append(["requestBase64": Data(bytes).base64EncodedString()])
        }
        func auth(_ token: String, require: Bool) {
            steps.append(["auth": ["token": token, "require": require]])
        }
        let bearer = "Authorization: Bearer \(httpToken)"

        // Paths and the order of the checks.
        send(httpRequest("GET /health HTTP/1.1"))
        send(httpRequest("GET /health?probe=1 HTTP/1.1"))
        send(httpRequest("HEAD /health HTTP/1.1"))
        send(httpRequest("POST /health HTTP/1.1", body: ping))
        send(httpRequest("GET /nope HTTP/1.1"))
        send(httpRequest("GET / HTTP/1.1"))
        send(httpRequest("GET ? HTTP/1.1"))
        send(httpRequest("GET /mcp?x=1 HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer]), stream: true)
        send(httpRequest("OPTIONS /anything HTTP/1.1"))
        send(httpRequest("OPTIONS /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "Origin: http://localhost:3000"]))
        send(httpRequest("OPTIONS /mcp HTTP/1.1", ["Host: evil.example"]))
        send(httpRequest("PUT /mcp HTTP/1.1"))
        send(httpRequest("PUT /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer]))
        send(httpRequest("PATCH /health HTTP/1.1"))

        // The bearer token.
        send(httpRequest("POST /mcp HTTP/1.1", body: ping))
        for header in [
            "Authorization: Bearer wrong", "Authorization: bearer \(httpToken)", "Authorization: Bearer  \(httpToken) \t",
            "Authorization: Basic Zm9vOmJhcg==", "Authorization: Bearer \(httpToken)x", "Authorization: Bearer",
            "Authorization: Bearer\(httpToken)", "authorization: Bearer \(httpToken)", "Authorization:Bearer \(httpToken)",
            "Authorization: Bearer \u{301}\(httpToken)",
        ] {
            send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", header], body: ping))
        }

        // JSON-RPC bodies and the session header.
        send(authorizedPOST(ping))
        send(authorizedPOST(#"{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}"#))
        send(authorizedPOST(#"{"jsonrpc":"2.0","method":"notifications/initialized"}"#, ["Mcp-Session-Id: abc"]))
        send(authorizedPOST(ping, ["Mcp-Session-Id: unknown-session"]))
        send(authorizedPOST(#"{"jsonrpc":"2.0","id":"x","method":"tools/run"}"#))
        send(authorizedPOST(#"{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_groups","arguments":{}}}"#))
        send(authorizedPOST("{"))
        send(authorizedPOST("[]"))
        send(authorizedPOST(#"{"jsonrpc":2,"id":1,"method":"ping"}"#))
        send(authorizedPOST(#"[{"jsonrpc":"2.0","id":1,"method":"ping"}]"#))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer]))
        send(authorizedPOST(ping, ["Content-Type: text/plain"]))
        // Deeper bodies crash the macOS server: it decodes on a dispatch queue thread, whose stack a debug build
        // runs out of from about 250 levels (see docs/WINDOWS_PORT.ko.md).
        send(authorizedPOST(nestedPing(depth: 100)))
        send(httpRequest("DELETE /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer]))
        send(httpRequest("DELETE /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer, "Mcp-Session-Id: abc"]))

        // Request parsing.
        send(httpRequest("post /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: ping))
        send(httpRequest("POST  /mcp  HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: ping))
        send(httpRequest("POST /mcp", ["Host: 127.0.0.1:{PORT}", bearer], body: ping))
        send("GARBAGE\r\n\r\n")
        send("POST\r\n\r\n")
        send("\r\n\r\n")
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], contentLength: "-5"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], contentLength: "abc"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], contentLength: "4194305"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], contentLength: "3 8"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], contentLength: "٣٨"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: ping, contentLength: "+\(ping.utf8.count)"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: ping, contentLength: "-0"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: ping + "trailing bytes", contentLength: "\(ping.utf8.count)"))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer, "content-LENGTH: \(ping.utf8.count)"]) + ping)
        send(httpRequest("GET /health HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "X-No-Colon"]))
        send(httpRequest("GET /health HTTP/1.1", ["Host: evil.example", "Host: 127.0.0.1"]))
        send(httpRequest("GET /health HTTP/1.1", ["Host: 127.0.0.1", "Host: evil.example"]))
        send(httpRequest("GET /health HTTP/1.1", ["HOST: evil.example"]))
        send(httpRequest("GET /health HTTP/1.1", ["Host :evil.example"]))
        send(httpRequest("GET /health HTTP/1.1", ["Host:\u{301}evil.example"]))
        send("\u{FEFF}" + httpRequest("GET /health HTTP/1.1"))
        sendBytes(Array("GET /health HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Bad: ".utf8) + [0xFF, 0xFE] + Array("\r\n\r\n".utf8))
        send(httpRequest("GET /health HTTP/1.1", ["Host: 127.0.0.1", "X-Utf8: 한글 ✓"]))
        let line = "GET /health HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pad: "
        send(line + String(repeating: "a", count: 16384 - line.utf8.count) + "\r\n\r\n")
        send(line + String(repeating: "a", count: 16385 - line.utf8.count) + "\r\n\r\n")
        send(line + String(repeating: "a", count: 16385 - line.utf8.count))
        send("GET /health HTTP/1.1\r\nHost: 127.0.0.1\r\n", shutdownWrite: true)
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: "{}", contentLength: "10"), shutdownWrite: true)

        // The Host check.
        send(httpRequest("GET /health HTTP/1.1", []))
        for host in [
            "localhost", "LOCALHOST:1", "[::1]:{PORT}", "[::1]", "[::1", "[::1]x", "[0:0:0:0:0:0:0:1]", ":127.0.0.1",
            "::127.0.0.1", ":127.0.0.1:80", "127.0.0.1:", "127.0.0.1.", "attacker.evil.com:{PORT}", "127.0.0.1.evil.com",
            "localhost.", "127.1", "local host", " ", "localhost\u{00A0}", "localhost\u{3000}", "\u{212A}localhost",
        ] {
            send(healthWithHost(host))
        }

        // The Origin check.
        for origin in [
            "https://evil.example", "http://localhost:3000", "http://127.0.0.1", "http://[::1]:5173", "null", "file://",
            "HTTP://LOCALHOST", "chrome-extension://abc", "http://localhost.evil.com", "http://user@localhost",
            "http://user:pw@127.0.0.1:8080", "http://127.0.0.1@evil.com", "http://localhost/path?q#f", "http://LocalHost.",
            "http://127.1", "http://0x7f.0.0.1", "http://localhost:abc", "http://local host", "http:localhost",
            "http:/localhost", "ws://localhost", "https://localhost:99999", "http://xn--localhost", "http://localhost:",
            "http://:80", "//localhost", "http://[::1]x", "localhost", "http://localhost:3000/", "http://a@b@localhost",
            "http://localhost/a b", "http://localhost/%zz", "http://localhost/%41", "http://localhost\\evil.example",
            "http://%6Cocalhost", "http://loc%41lhost", "http://\u{FF4C}ocalhost",
        ] {
            send(healthWithOrigin(origin))
        }
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer, "Origin: https://evil.example"], body: ping))

        // The token can change while the server runs.
        auth("", require: true)
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "Authorization: Bearer "], body: ping))
        send(httpRequest("POST /mcp HTTP/1.1", body: ping))
        auth("", require: false)
        send(httpRequest("POST /mcp HTTP/1.1", body: ping))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "Authorization: Bearer wrong"], body: ping))
        send(httpRequest("GET /mcp HTTP/1.1"), stream: true)
        auth("new-token", require: true)
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", bearer], body: ping))
        send(httpRequest("POST /mcp HTTP/1.1", ["Host: 127.0.0.1:{PORT}", "Authorization: Bearer new-token"], body: ping))
        return steps
    }

    /// Sends `bytes` on a new connection to the server and returns what comes back until the server closes the
    /// connection, or, for an event stream, until its first event.
    nonisolated static func exchange(port: UInt16, bytes: [UInt8], shutdownWrite: Bool, stream: Bool) throws -> [UInt8] {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw POSIXError(.EIO) }
        defer { close(fd) }
        var timeout = timeval(tv_sec: 10, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = port.bigEndian
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let connected = withUnsafePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard connected == 0 else { throw POSIXError(.ECONNREFUSED) }
        var offset = 0
        while offset < bytes.count {
            let written = bytes[offset...].withUnsafeBytes { write(fd, $0.baseAddress, $0.count) }
            guard written > 0 else { throw POSIXError(.EPIPE) }
            offset += written
        }
        if shutdownWrite { shutdown(fd, SHUT_WR) }

        var received: [UInt8] = []
        var chunk = [UInt8](repeating: 0, count: 65536)
        while true {
            let count = chunk.withUnsafeMutableBytes { read(fd, $0.baseAddress, $0.count) }
            if count <= 0 { break }
            received += chunk[0..<count]
            if stream, let text = String(bytes: received, encoding: .utf8), let end = text.range(of: "\r\n\r\n"),
               text[end.upperBound...].hasSuffix("\n\n") {
                break
            }
        }
        return received
    }

    @MainActor
    static func httpFixture() async throws -> [[String: Any]] {
        let previous = L10n.language
        L10n.setLanguage(.english)
        defer { L10n.setLanguage(previous) }

        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-http-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let storeURL = directory.appendingPathComponent("workspace.json")
        try FileManager.default.copyItem(at: routerWorkspaceURL, to: storeURL)
        let store = WorkspaceStore(storageURL: storeURL, seedDefaultsIfEmpty: false)
        let router = MCPToolRouter(store: store, sessionManager: HeadlessPTYSessionManager(), approvalManager: MCPApprovalManager())

        let server = MCPHTTPServer(router: router, authToken: httpToken, requireAuthToken: true)
        try server.start(port: 0)
        defer { server.stop() }
        let deadline = Date().addingTimeInterval(3)
        while server.boundPort == 0 && Date() < deadline {
            try await Task.sleep(nanoseconds: 20_000_000)
        }
        let port = server.boundPort
        #expect(port > 0)

        let sessionHeader = try NSRegularExpression(pattern: "Mcp-Session-Id: [0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}")
        var rows: [[String: Any]] = []
        for step in httpSteps() {
            if let auth = step["auth"] as? [String: Any] {
                server.updateAuth(token: auth["token"] as! String, requireAuthToken: auth["require"] as! Bool)
                rows.append(step)
                continue
            }
            let bytes: [UInt8]
            if let request = step["request"] as? String {
                bytes = Array(request.replacingOccurrences(of: "{PORT}", with: "\(port)").utf8)
            } else {
                bytes = Array(Data(base64Encoded: step["requestBase64"] as! String)!)
            }
            let shutdownWrite = step["shutdownWrite"] as? Bool ?? false
            let stream = step["stream"] as? Bool ?? false
            let received = try await Task.detached {
                try exchange(port: port, bytes: bytes, shutdownWrite: shutdownWrite, stream: stream)
            }.value

            let text = String(decoding: received, as: UTF8.self)
            let parts = text.components(separatedBy: "\r\n\r\n")
            var head = parts.first ?? ""
            head = sessionHeader.stringByReplacingMatches(
                in: head, range: NSRange(head.startIndex..., in: head), withTemplate: "Mcp-Session-Id: <SESSION>"
            )
            let body = parts.dropFirst().joined(separator: "\r\n\r\n")
            var response: [String: Any] = ["head": head]
            if head.contains("Content-Type: application/json"), !body.isEmpty {
                // JSONEncoder writes object keys in an order that changes from run to run, so only the parsed body is kept.
                response["json"] = try JSONSerialization.jsonObject(with: Data(body.utf8), options: [.fragmentsAllowed])
            } else {
                response["body"] = body
            }
            var row = step
            row["response"] = response
            rows.append(row)
        }
        return rows
    }

    static let authFixtureURL = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/mcp/auth-macos.json")

    /// `mcp-auth.json` files as written by hand or by other versions, and what `MCPAuthStore.load` makes of them.
    static let authFileVariants: [String] = [
        #"{"port":24580,"token":"abc","updatedAt":786543210.125}"#,
        #"{"port":24580,"token":"abc","updatedAt":786543210}"#,
        #"{"port":24580.0,"token":"abc","updatedAt":1}"#,
        #"{"port":70000,"token":"abc","updatedAt":1}"#,
        #"{"port":-1,"token":"abc","updatedAt":1}"#,
        #"{"port":"24580","token":"abc","updatedAt":1}"#,
        #"{"port":24580,"token":null,"updatedAt":1}"#,
        #"{"port":24580,"updatedAt":1}"#,
        #"{"port":24580,"token":"abc"}"#,
        #"{"port":24580,"token":"abc","updatedAt":1,"extra":true}"#,
        "\u{FEFF}" + #"{"port":24580,"token":"abc","updatedAt":1}"#,
        #"{"port":24580,"token":"","updatedAt":-1.5e3}"#,
        "",
        "[]",
        "{",
    ]

    @Test func authFileAndClientConfigsMatchTheFixture() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-auth-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("mcp-auth.json")

        let token = String(repeating: "0123456789abcdef", count: 4)
        try MCPAuthStore.save(MCPAuthConfig(token: token, port: 24580, updatedAt: Date(timeIntervalSinceReferenceDate: 786_543_210.125)), url: url)
        let saved = try String(contentsOf: url, encoding: .utf8)

        var reads: [[String: Any]] = []
        for text in Self.authFileVariants {
            try Data(text.utf8).write(to: url)
            var row: [String: Any] = ["file": text]
            if let config = MCPAuthStore.load(url: url) {
                row["read"] = ["token": config.token, "port": Int(config.port), "updatedAt": config.updatedAt.timeIntervalSinceReferenceDate]
            } else {
                row["read"] = NSNull()
            }
            reads.append(row)
        }

        let fixture: [String: Any] = [
            "authFile": saved,
            "httpConfig": MCPAuthStore.streamableHTTPClientConfigJSON(port: 24580, token: token, requireAuth: true),
            "httpConfigWithoutAuth": MCPAuthStore.streamableHTTPClientConfigJSON(port: 24580, token: token, requireAuth: false),
            "stdioConfig": MCPAuthStore.stdioBridgeClientConfigJSON(helperPath: "/Applications/ZDMCPTerm.app/Contents/MacOS/zdmcpterm-mcp"),
            "reads": reads,
        ]
        let data = try JSONSerialization.data(withJSONObject: fixture, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try data.write(to: Self.authFixtureURL)
            return
        }
        #expect(try Data(contentsOf: Self.authFixtureURL) == data, "auth-macos.json no longer matches; if the change is deliberate, rewrite it")
    }

    @MainActor
    @Test func httpResponsesMatchTheFixture() async throws {
        let data = try JSONSerialization.data(
            withJSONObject: ["steps": try await Self.httpFixture()], options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        )
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try data.write(to: Self.httpFixtureURL)
            return
        }
        #expect(try Data(contentsOf: Self.httpFixtureURL) == data, "http-macos.json no longer matches; if the change is deliberate, rewrite it")
    }
}
