import Foundation
import Testing
@testable import ZDMCPTermCore

/// Pins what the Windows app (C#, `windows/`) must reproduce on the MCP wire: how `JSONValue` and
/// `JSONRPCRequest` decode a request body, how the router's encoder and the HTTP server's encoder write values,
/// and the tool, resource and template lists.
///
/// The inputs live here. `Fixtures/mcp/wire-macos.json` holds them with what this app computes; run with
/// `ZD_WRITE_FIXTURES=1` to write it again after a deliberate change. Decoded values are written with their
/// `JSONValue` case (`{"int": "1"}`, `{"double": "1.5"}`), integers and doubles as Swift prints them, so the
/// file itself never loses what JSON numbers would.
struct MCPWireFixtureTests {
    static let url = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/mcp/wire-macos.json")

    /// Request bodies, as `JSONDecoder` gets them: numbers at the edges of `Int64` and `Double`, duplicate
    /// keys, escapes, and text that is not JSON.
    static let valueInputs: [String] = [
        "null", "true", "false",
        "0", "-0", "1", "-1", "1.0", "-1.0", "1.5", "1e2", "1E+2", "2.5e-3", "100e-2", "0.1",
        "9223372036854775807", "9223372036854775808", "-9223372036854775808", "-9223372036854775809",
        "18446744073709551616", "123456789012345678901234567890",
        "1.7976931348623157e308", "1e400", "-1e400", "5e-324", "1e-400", "1.00000000000000000001",
        "\"text\"", "\"\\u00e9\\ud83d\\ude00\"", "\"a\\/b\"", "\"\\ud800\"", "\"\\udc00x\"", "\"tab\\tquote\\\"\"",
        "[]", "{}", "[1, \"a\", null, true, 2.5]", "{\"a\": 1, \"a\": 2}", "{\"nested\": {\"list\": [{}, []]}}",
        " 1 ", "\u{FEFF}1",
        "01", "1.", ".5", "+1", "-", "NaN", "Infinity", "[1,]", "{\"a\":1,}", "'x'", "", "tru", "\"\\x41\"",
        "\"raw\ttab\"", "\"raw\u{1}control\"", "[1] x", "{\"a\" 1}", "[\"\u{2028}\"]",
    ]

    static let requestInputs: [String] = [
        #"{"jsonrpc":"2.0","id":1,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":"abc","method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":1.0,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":1.5,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":1e3,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":-7,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":9223372036854775808,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":null,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":true,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":[1],"method":"ping"}"#,
        #"{"jsonrpc":"2.0","method":"notifications/initialized"}"#,
        #"{"jsonrpc":"2.0","id":1}"#,
        #"{"jsonrpc":"2.0","id":1,"method":null}"#,
        #"{"jsonrpc":"2.0","id":1,"method":7}"#,
        #"{"id":1,"method":"ping"}"#,
        #"{"jsonrpc":2,"id":1,"method":"ping"}"#,
        #"{"jsonrpc":"1.0","id":1,"method":"ping"}"#,
        #"{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_groups","arguments":{"n":1,"f":0.5}}}"#,
        #"{"jsonrpc":"2.0","id":1,"method":"tools/call","params":[1,2]}"#,
        #"{"jsonrpc":"2.0","id":1,"method":"ping","params":null}"#,
        #"{"jsonrpc":"2.0","id":1,"method":"ping","extra":{"ignored":true}}"#,
        #"{"jsonrpc":"2.0","id":1,"id":2,"method":"ping"}"#,
        #"[{"jsonrpc":"2.0","id":1,"method":"ping"}]"#,
        "",
    ]

    /// Values the router and the server write: control characters, the separators JavaScript cannot hold,
    /// slashes, and doubles that Swift prints in different notations.
    static let encodeInputs: [JSONValue] = [
        .null, .bool(true), .int(0), .int(-42), .int(Int64.max), .int(Int64.min),
        .double(0), .double(-0.0), .double(1), .double(-1), .double(0.1), .double(1.5), .double(100),
        .double(123456.789), .double(3.0123456789), .double(1e15), .double(1e16), .double(1.5e16), .double(1e17),
        .double(9007199254740993), .double(1e21), .double(1e22), .double(1e-5), .double(1e-7), .double(1.5e-7),
        .double(1e300), .double(5e-324), .double(Double.greatestFiniteMagnitude), .double(0.30000000000000004),
        .string(""), .string("plain"), .string("/usr/bin/ssh"), .string("C:\\Windows\\System32"),
        .string("\u{0}\u{1}\u{8}\u{9}\u{A}\u{C}\u{D}\u{1B}\u{1F}\u{7F}\"\\"),
        .string("\u{2028}\u{2029}\u{85}é한글😀"),
        .array([]), .object([:]),
        .array([.int(1), .string("a"), .null, .array([]), .object([:])]),
        .object(["b": .int(1), "a": .object(["z": .bool(false), "y": .array([.double(2.5)])]), "A": .string("x"), "_": .null]),
        .object(["é": .int(1), "e": .int(2), "Z": .int(3), "10": .int(4), "9": .int(5), "": .int(6)]),
    ]

    static func tagged(_ value: JSONValue) -> Any {
        switch value {
        case .null: return ["null": true]
        case .bool(let b): return ["bool": b]
        case .int(let i): return ["int": String(i)]
        case .double(let d): return ["double": "\(d)"]
        case .string(let s): return ["string": s]
        case .array(let a): return ["array": a.map(tagged)]
        case .object(let o): return ["object": o.mapValues(tagged)]
        }
    }

    static func tagged(_ id: JSONRPCId?) -> Any {
        switch id {
        case nil: return NSNull()
        case .int(let i)?: return ["int": String(i)]
        case .string(let s)?: return ["string": s]
        }
    }

    /// A list of `JSONValue`s as plain JSON, for the file.
    static func plain(_ values: [JSONValue]) throws -> Any {
        try JSONSerialization.jsonObject(with: JSONEncoder().encode(values), options: [.fragmentsAllowed])
    }

    static func fixture() throws -> [String: Any] {
        let decoder = JSONDecoder()

        let values = valueInputs.map { input -> [String: Any] in
            guard let value = try? decoder.decode(JSONValue.self, from: Data(input.utf8)) else {
                return ["input": input, "error": true]
            }
            return ["input": input, "value": tagged(value)]
        }

        let requests = requestInputs.map { input -> [String: Any] in
            guard let request = try? decoder.decode(JSONRPCRequest.self, from: Data(input.utf8)) else {
                return ["input": input, "error": true]
            }
            return [
                "input": input,
                "jsonrpc": request.jsonrpc,
                "id": tagged(request.id),
                "method": request.method,
                "params": request.params.map(tagged) ?? NSNull(),
            ]
        }

        // The router writes tool results with these options; the HTTP server writes responses with none.
        let pretty = JSONEncoder()
        pretty.outputFormatting = [.prettyPrinted, .sortedKeys]
        let encoded = try encodeInputs.map { value -> [String: Any] in
            var row: [String: Any] = [
                "value": tagged(value),
                "pretty": String(decoding: try pretty.encode(value), as: UTF8.self),
            ]
            // Dictionaries have no fixed order, so the compact form is pinned only where order cannot vary.
            if value.objectValue.map({ $0.count <= 1 }) ?? true {
                row["compact"] = String(decoding: try JSONEncoder().encode(value), as: UTF8.self)
            }
            return row
        }

        let responses: [JSONRPCResponse] = [
            JSONRPCResponse(id: .int(1), result: .object([:])),
            JSONRPCResponse(id: .string("a/b"), result: .array([.string("x")])),
            JSONRPCResponse(id: nil, error: JSONRPCErrorObject(code: -32700, message: "Parse error")),
            JSONRPCResponse(id: .int(2), error: JSONRPCErrorObject(code: -32601, message: "Method not found: x", data: .string("d"))),
        ]
        // Swift writes the keys of a response in a different order on each run, so the file holds them parsed.
        let envelopes = try responses.map { try JSONSerialization.jsonObject(with: try JSONEncoder().encode($0)) }

        return [
            "values": values,
            "requests": requests,
            "encoded": encoded,
            "responses": envelopes,
            "constants": [
                "protocolVersion": MCPConstants.protocolVersion,
                "serverName": MCPConstants.serverName,
                "serverVersion": MCPConstants.serverVersion,
            ],
            "tools": try plain(MCPToolRegistry.allTools()),
            "resources": try plain(MCPToolRegistry.allResources()),
            "resourceTemplates": try plain(MCPToolRegistry.allResourceTemplates()),
        ]
    }

    @Test func wireFormatMatchesTheFixture() throws {
        let data = try JSONSerialization.data(
            withJSONObject: Self.fixture(), options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        )
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try FileManager.default.createDirectory(at: Self.url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: Self.url)
            return
        }
        #expect(try Data(contentsOf: Self.url) == data, "wire-macos.json no longer matches; if the change is deliberate, rewrite it")
    }
}
