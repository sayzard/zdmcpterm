import Foundation
import ZDMCPTermCore

/// Lightweight stdio <-> local Streamable HTTP MCP bridge for clients like Claude Desktop.
///
/// Usage:
///   zdmcpterm-mcp [--url http://127.0.0.1:24580/mcp] [--token <bearer-token>]
///   zdmcpterm-mcp focus-context   Print the focused terminal for voice and AI tools (Focus Context protocol).
@main
struct ZDMCPTermStdioBridge {
    static func main() async {
        let args = CommandLine.arguments
        let authConfig = MCPAuthStore.load()

        var endpointURLString = ProcessInfo.processInfo.environment["ZDMCPTERM_URL"]
            ?? ProcessInfo.processInfo.environment["MCPTERM_URL"]
            ?? "http://127.0.0.1:\(authConfig?.port ?? 24580)/mcp"
        var bearerToken = ProcessInfo.processInfo.environment["ZDMCPTERM_TOKEN"]
            ?? ProcessInfo.processInfo.environment["MCPTERM_TOKEN"]
            ?? authConfig?.token

        var idx = 1
        while idx < args.count {
            if args[idx] == "--url", idx + 1 < args.count {
                endpointURLString = args[idx + 1]
                idx += 2
            } else if args[idx] == "--token", idx + 1 < args.count {
                bearerToken = args[idx + 1]
                idx += 2
            } else {
                idx += 1
            }
        }

        guard let endpointURL = URL(string: endpointURLString) else {
            fputs("zdmcpterm-mcp: invalid URL \(endpointURLString)\n", stderr)
            exit(1)
        }

        // `zdmcpterm-mcp focus-context`: a Focus Context protocol provider for voice and AI tools.
        if args.dropFirst().contains("focus-context") {
            let input = isatty(STDIN_FILENO) == 0 ? FileHandle.standardInput.readDataToEndOfFile() : nil
            let output = await FocusContextProvider.run(
                input: input, endpoint: endpointURL, token: bearerToken ?? MCPAuthStore.load()?.token
            )
            FileHandle.standardOutput.write(output)
            exit(0)
        }

        let session = URLSession(configuration: .ephemeral)
        var mcpSessionId: String?

        while let line = readLine(strippingNewline: true) {
            let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else { continue }
            guard let bodyData = trimmed.data(using: .utf8) else { continue }

            // Refresh auth config if token wasn't explicitly pinned via CLI/env
            let activeToken = bearerToken ?? MCPAuthStore.load()?.token

            var urlReq = URLRequest(url: endpointURL)
            urlReq.httpMethod = "POST"
            urlReq.timeoutInterval = 120
            urlReq.httpBody = bodyData
            urlReq.setValue("application/json", forHTTPHeaderField: "Content-Type")
            urlReq.setValue("application/json", forHTTPHeaderField: "Accept")
            if let activeToken, !activeToken.isEmpty {
                urlReq.setValue("Bearer \(activeToken)", forHTTPHeaderField: "Authorization")
            }
            if let sid = mcpSessionId {
                urlReq.setValue(sid, forHTTPHeaderField: "Mcp-Session-Id")
            }

            do {
                let (data, response) = try await session.data(for: urlReq)
                if let http = response as? HTTPURLResponse {
                    if let sid = http.value(forHTTPHeaderField: "Mcp-Session-Id") {
                        mcpSessionId = sid
                    }
                    if http.statusCode == 202 || data.isEmpty {
                        continue
                    }
                    if http.statusCode == 401 {
                        emitError(for: bodyData, code: -32001, message: "zdmcpterm authentication failed (401). Check MCP token.")
                        continue
                    }
                }
                if var text = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines),
                   !text.isEmpty {
                    // Ensure single-line NDJSON framing for stdio MCP clients
                    text = text.replacingOccurrences(of: "\n", with: " ")
                    writeStdoutLine(text)
                }
            } catch {
                emitError(
                    for: bodyData,
                    code: -32000,
                    message: "Cannot reach running zdmcpterm.app at \(endpointURLString): \(error.localizedDescription)"
                )
            }
        }
    }

    private static func emitError(for rawRequest: Data, code: Int, message: String) {
        let req = try? JSONDecoder().decode(JSONRPCRequest.self, from: rawRequest)
        guard let id = req?.id else { return }
        let resp = JSONRPCResponse(id: id, error: JSONRPCErrorObject(code: code, message: message))
        if let data = try? JSONEncoder().encode(resp),
           let line = String(data: data, encoding: .utf8) {
            writeStdoutLine(line)
        }
    }

    private static func writeStdoutLine(_ line: String) {
        if let data = (line + "\n").data(using: .utf8) {
            FileHandle.standardOutput.write(data)
        }
    }
}
