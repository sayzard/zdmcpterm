import Foundation
import Network

public enum MCPHTTPServerState: Equatable, Sendable {
    case stopped
    case running(port: UInt16)
    case failed(String)
}

/// Loopback-only (`127.0.0.1`) MCP 2025-03-26 Streamable HTTP server powered by Apple's Network.framework.
public final class MCPHTTPServer: @unchecked Sendable {
    private let router: MCPToolRouter
    private let queue = DispatchQueue(label: "dev.zdmcpterm.mcp.http", qos: .userInitiated)
    private let stateLock = NSLock()

    private var listener: NWListener?
    private var authToken: String
    private var requireAuthToken: Bool
    private var activePort: UInt16 = 0
    private var sessionIds: Set<String> = []
    private var sseConnections: [UUID: NWConnection] = [:]

    public var onStateChange: (@Sendable (MCPHTTPServerState) -> Void)?

    public init(
        router: MCPToolRouter,
        authToken: String,
        requireAuthToken: Bool = true
    ) {
        self.router = router
        self.authToken = authToken
        self.requireAuthToken = requireAuthToken
    }

    public var boundPort: UInt16 {
        stateLock.lock()
        defer { stateLock.unlock() }
        return activePort
    }

    public func updateAuth(token: String, requireAuthToken: Bool) {
        stateLock.lock()
        self.authToken = token
        self.requireAuthToken = requireAuthToken
        stateLock.unlock()
    }

    public func start(port: UInt16) throws {
        stop()

        let params = NWParameters.tcp
        params.allowLocalEndpointReuse = true
        params.requiredLocalEndpoint = NWEndpoint.hostPort(
            host: .ipv4(.loopback),
            port: NWEndpoint.Port(rawValue: port) ?? .any
        )

        let newListener = try NWListener(using: params)
        newListener.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                let actualPort = newListener.port?.rawValue ?? port
                self.stateLock.lock()
                self.activePort = actualPort
                self.stateLock.unlock()
                self.onStateChange?(.running(port: actualPort))
            case .failed(let error):
                self.stateLock.lock()
                self.activePort = 0
                self.stateLock.unlock()
                self.onStateChange?(.failed(error.localizedDescription))
            case .cancelled:
                self.stateLock.lock()
                self.activePort = 0
                self.stateLock.unlock()
                self.onStateChange?(.stopped)
            default:
                break
            }
        }

        newListener.newConnectionHandler = { [weak self] connection in
            self?.accept(connection)
        }

        stateLock.lock()
        self.listener = newListener
        stateLock.unlock()

        newListener.start(queue: queue)
    }

    public func stop() {
        stateLock.lock()
        let oldListener = listener
        let oldSSE = sseConnections
        listener = nil
        sseConnections.removeAll()
        activePort = 0
        stateLock.unlock()

        oldListener?.cancel()
        for (_, conn) in oldSSE {
            conn.cancel()
        }
        onStateChange?(.stopped)
    }

    // MARK: - Connection Handling

    private static let maxRequestBodyBytes = 4 * 1024 * 1024
    private static let maxHeaderBytes = 16 * 1024
    private static let maxSSEConnections = 32
    private static let requestReadTimeoutSeconds: TimeInterval = 15.0

    private final class ReadDeadlineToken: @unchecked Sendable {
        private let workItem: DispatchWorkItem
        init(_ workItem: DispatchWorkItem) { self.workItem = workItem }
        func cancel() { workItem.cancel() }
    }

    private func accept(_ connection: NWConnection) {
        connection.start(queue: queue)
        let item = DispatchWorkItem { [weak connection] in
            connection?.cancel()
        }
        queue.asyncAfter(deadline: .now() + Self.requestReadTimeoutSeconds, execute: item)
        receiveHTTPRequest(on: connection, buffer: Data(), readDeadline: ReadDeadlineToken(item))
    }

    private func receiveHTTPRequest(on connection: NWConnection, buffer: Data, readDeadline: ReadDeadlineToken) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] data, _, isComplete, error in
            guard let self else {
                readDeadline.cancel()
                return
            }
            if error != nil {
                readDeadline.cancel()
                connection.cancel()
                return
            }

            var accumulated = buffer
            if let data, !data.isEmpty {
                accumulated.append(data)
            }

            if accumulated.count > Self.maxRequestBodyBytes + Self.maxHeaderBytes {
                readDeadline.cancel()
                self.sendHTTPResponse(
                    on: connection,
                    status: 413,
                    reason: "Payload Too Large",
                    headers: [:],
                    body: Data("Request too large".utf8)
                )
                return
            }

            switch Self.parseHTTPRequest(from: accumulated) {
            case .complete(let parsed):
                readDeadline.cancel()
                self.handleHTTPRequest(parsed, on: connection)
            case .incomplete:
                if isComplete {
                    readDeadline.cancel()
                    connection.cancel()
                } else {
                    self.receiveHTTPRequest(on: connection, buffer: accumulated, readDeadline: readDeadline)
                }
            case .malformed:
                readDeadline.cancel()
                self.sendHTTPResponse(
                    on: connection,
                    status: 400,
                    reason: "Bad Request",
                    headers: [:],
                    body: Data("Malformed HTTP request".utf8)
                )
            }
        }
    }

    private func handleHTTPRequest(_ req: ParsedHTTPRequest, on connection: NWConnection) {
        let pathOnly = req.path.split(separator: "?", maxSplits: 1).first.map(String.init) ?? req.path

        // Defend against DNS rebinding and malicious cross-origin browser requests (MCP 2025-03-26 security requirement)
        if !Self.isValidLoopbackHost(req.headers["host"]) || !Self.isAllowedOrigin(req.headers["origin"]) {
            sendHTTPResponse(
                on: connection,
                status: 403,
                reason: "Forbidden",
                headers: ["Content-Type": "application/json"],
                body: Data(#"{"error":"Forbidden: non-loopback Host or Origin header rejected."}"#.utf8)
            )
            return
        }

        if req.method == "OPTIONS" {
            sendHTTPResponse(
                on: connection,
                status: 204,
                reason: "No Content",
                headers: [
                    "Access-Control-Allow-Origin": "http://127.0.0.1",
                    "Access-Control-Allow-Methods": "GET, POST, DELETE, OPTIONS",
                    "Access-Control-Allow-Headers": "Content-Type, Authorization, Mcp-Session-Id, MCP-Protocol-Version",
                ],
                body: Data()
            )
            return
        }

        if req.method == "GET" && pathOnly == "/health" {
            let body = Data(#"{"status":"ok","server":"zdmcpterm"}"#.utf8)
            sendHTTPResponse(
                on: connection,
                status: 200,
                reason: "OK",
                headers: ["Content-Type": "application/json"],
                body: body
            )
            return
        }

        guard pathOnly == "/mcp" else {
            sendHTTPResponse(
                on: connection,
                status: 404,
                reason: "Not Found",
                headers: ["Content-Type": "application/json"],
                body: Data(#"{"error":"Not Found"}"#.utf8)
            )
            return
        }

        // Authenticate Bearer token
        if !isAuthorized(headers: req.headers) {
            sendHTTPResponse(
                on: connection,
                status: 401,
                reason: "Unauthorized",
                headers: [
                    "Content-Type": "application/json",
                    "WWW-Authenticate": "Bearer realm=\"zdmcpterm\"",
                ],
                body: Data(#"{"error":"Unauthorized. Provide valid Authorization: Bearer <token> header."}"#.utf8)
            )
            return
        }

        switch req.method {
        case "POST":
            handleMCPPost(req, on: connection)
        case "GET":
            handleMCPSSE(req, on: connection)
        case "DELETE":
            if let sid = req.headers["mcp-session-id"] {
                stateLock.lock()
                sessionIds.remove(sid)
                stateLock.unlock()
            }
            sendHTTPResponse(on: connection, status: 204, reason: "No Content", headers: [:], body: Data())
        default:
            sendHTTPResponse(
                on: connection,
                status: 405,
                reason: "Method Not Allowed",
                headers: ["Allow": "GET, POST, DELETE, OPTIONS"],
                body: Data()
            )
        }
    }

    private func handleMCPPost(_ req: ParsedHTTPRequest, on connection: NWConnection) {
        let decoder = JSONDecoder()
        guard let rpcRequest = try? decoder.decode(JSONRPCRequest.self, from: req.body) else {
            let errResp = JSONRPCResponse(
                id: nil,
                error: JSONRPCErrorObject(code: -32700, message: "Parse error: invalid JSON-RPC 2.0 request")
            )
            let data = (try? JSONEncoder().encode(errResp)) ?? Data()
            sendHTTPResponse(
                on: connection,
                status: 400,
                reason: "Bad Request",
                headers: ["Content-Type": "application/json"],
                body: data
            )
            return
        }

        var responseHeaders: [String: String] = ["Content-Type": "application/json"]
        if rpcRequest.method == "initialize" {
            let sid = UUID().uuidString
            stateLock.lock()
            sessionIds.insert(sid)
            stateLock.unlock()
            responseHeaders["Mcp-Session-Id"] = sid
        } else if let sid = req.headers["mcp-session-id"] {
            responseHeaders["Mcp-Session-Id"] = sid
        }

        let capturedHeaders = responseHeaders
        Task { [router] in
            let rpcResponse = await router.handle(rpcRequest)
            if let rpcResponse {
                let encoder = JSONEncoder()
                let data = (try? encoder.encode(rpcResponse)) ?? Data()
                self.sendHTTPResponse(
                    on: connection,
                    status: 200,
                    reason: "OK",
                    headers: capturedHeaders,
                    body: data
                )
            } else {
                // Notification -> 202 Accepted
                self.sendHTTPResponse(
                    on: connection,
                    status: 202,
                    reason: "Accepted",
                    headers: capturedHeaders,
                    body: Data()
                )
            }
        }
    }

    private func handleMCPSSE(_ req: ParsedHTTPRequest, on connection: NWConnection) {
        stateLock.lock()
        if sseConnections.count >= Self.maxSSEConnections {
            stateLock.unlock()
            sendHTTPResponse(
                on: connection,
                status: 429,
                reason: "Too Many Requests",
                headers: ["Content-Type": "application/json"],
                body: Data(#"{"error":"Too many concurrent SSE streams."}"#.utf8)
            )
            return
        }
        let sseId = UUID()
        sseConnections[sseId] = connection
        stateLock.unlock()

        let headerString = [
            "HTTP/1.1 200 OK",
            "Content-Type: text/event-stream",
            "Cache-Control: no-cache",
            "Connection: keep-alive",
            "",
            ": zdmcpterm stream connected\n\n",
        ].joined(separator: "\r\n")

        connection.stateUpdateHandler = { [weak self] state in
            if case .cancelled = state {
                self?.removeSSEConnection(sseId)
            } else if case .failed = state {
                self?.removeSSEConnection(sseId)
            }
        }

        connection.send(content: Data(headerString.utf8), completion: .contentProcessed { _ in })
    }

    private func removeSSEConnection(_ id: UUID) {
        stateLock.lock()
        sseConnections.removeValue(forKey: id)
        stateLock.unlock()
    }

    private func isAuthorized(headers: [String: String]) -> Bool {
        stateLock.lock()
        let required = requireAuthToken
        let expected = authToken
        stateLock.unlock()

        guard required else { return true }
        guard !expected.isEmpty else { return false }
        guard let authHeader = headers["authorization"] else { return false }
        let prefix = "Bearer "
        guard authHeader.hasPrefix(prefix) else { return false }
        let supplied = String(authHeader.dropFirst(prefix.count)).trimmingCharacters(in: .whitespaces)
        return constantTimeEquals(supplied, expected)
    }

    private static func isValidLoopbackHost(_ rawHost: String?) -> Bool {
        guard let rawHost = rawHost?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
              !rawHost.isEmpty
        else {
            return true
        }
        let hostOnly: String
        if rawHost.hasPrefix("[") {
            if let closeBracket = rawHost.firstIndex(of: "]") {
                hostOnly = String(rawHost[rawHost.startIndex...closeBracket])
            } else {
                return false
            }
        } else {
            hostOnly = rawHost.split(separator: ":", maxSplits: 1).first.map(String.init) ?? rawHost
        }
        return hostOnly == "127.0.0.1" || hostOnly == "localhost" || hostOnly == "[::1]"
    }

    private static func isAllowedOrigin(_ rawOrigin: String?) -> Bool {
        guard let rawOrigin = rawOrigin?.trimmingCharacters(in: .whitespacesAndNewlines),
              !rawOrigin.isEmpty
        else {
            // Native CLI / desktop MCP clients do not send a browser Origin header
            return true
        }
        guard let components = URLComponents(string: rawOrigin),
              let scheme = components.scheme?.lowercased(),
              (scheme == "http" || scheme == "https"),
              let host = components.host?.lowercased()
        else {
            return false
        }
        return host == "127.0.0.1" || host == "localhost" || host == "::1"
    }

    private func constantTimeEquals(_ a: String, _ b: String) -> Bool {
        let aBytes = Array(a.utf8)
        let bBytes = Array(b.utf8)
        guard aBytes.count == bBytes.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<aBytes.count {
            diff |= aBytes[i] ^ bBytes[i]
        }
        return diff == 0
    }

    private func sendHTTPResponse(
        on connection: NWConnection,
        status: Int,
        reason: String,
        headers: [String: String],
        body: Data
    ) {
        var merged = headers
        merged["Content-Length"] = "\(body.count)"
        merged["Connection"] = "close"

        var head = "HTTP/1.1 \(status) \(reason)\r\n"
        for (k, v) in merged.sorted(by: { $0.key < $1.key }) {
            head += "\(k): \(v)\r\n"
        }
        head += "\r\n"

        var responseData = Data(head.utf8)
        responseData.append(body)

        connection.send(content: responseData, completion: .contentProcessed { _ in
            connection.cancel()
        })
    }

    // MARK: - HTTP/1.1 Request Parser

    private struct ParsedHTTPRequest {
        let method: String
        let path: String
        let headers: [String: String]
        let body: Data
    }

    private enum ParseResult {
        case incomplete
        case malformed
        case complete(ParsedHTTPRequest)
    }

    private static func parseHTTPRequest(from data: Data) -> ParseResult {
        let separator = Data([0x0D, 0x0A, 0x0D, 0x0A]) // \r\n\r\n
        guard let headerEndRange = data.range(of: separator) else {
            if data.count > maxHeaderBytes {
                return .malformed
            }
            return .incomplete
        }

        let headerLength = data.distance(from: data.startIndex, to: headerEndRange.lowerBound)
        if headerLength > maxHeaderBytes {
            return .malformed
        }

        let headerData = data[data.startIndex..<headerEndRange.lowerBound]
        guard String(data: headerData, encoding: .utf8) != nil else {
            return .malformed
        }
        // One leading BOM is skipped. `String(data:encoding:)` drops it on newer macOS but keeps it on macOS 15, so
        // the text comes from the standard library's decoding, which always keeps it (the bytes are valid UTF-8).
        var headerText = String(decoding: headerData, as: UTF8.self)
        if headerText.hasPrefix("\u{FEFF}") { headerText.removeFirst() }

        let lines = headerText.components(separatedBy: "\r\n")
        guard let requestLine = lines.first else { return .malformed }
        let parts = requestLine.split(separator: " ", omittingEmptySubsequences: true)
        guard parts.count >= 2 else { return .malformed }
        let method = String(parts[0]).uppercased()
        let path = String(parts[1])

        var headers: [String: String] = [:]
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":") else { continue }
            let key = line[..<colon].trimmingCharacters(in: .whitespaces).lowercased()
            let val = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            headers[key] = val
        }

        let contentLength: Int
        if let rawCL = headers["content-length"] {
            guard let parsedCL = Int(rawCL), parsedCL >= 0, parsedCL <= maxRequestBodyBytes else {
                return .malformed
            }
            contentLength = parsedCL
        } else {
            contentLength = 0
        }

        let bodyStart = headerEndRange.upperBound
        let availableBody = data.count - bodyStart
        guard availableBody >= contentLength else {
            return .incomplete
        }

        let body = Data(data[bodyStart..<(bodyStart + contentLength)])
        return .complete(ParsedHTTPRequest(method: method, path: path, headers: headers, body: body))
    }
}
