import Foundation
import Testing
@testable import ZDMCPTermCore

/// Pins what the Windows app's Focus Context provider (C#, `windows/`) must give for the same input: the character
/// limit read from a request, the focused terminal read from a `read_focused_terminal` response, the protocol
/// response built from a focused terminal, and the newest lines of a screen. The inputs are parsed with
/// `JSONSerialization`, as the provider parses them, so its number and type bridging is part of what is pinned.
///
/// `Fixtures/mcp/focus-context-macos.json` holds them; run with `ZD_WRITE_FIXTURES=1` to write it again after a
/// deliberate change. A response is stored as written and parsed. Windows paths are not here: Windows also splits
/// a working directory at `\` (see docs/WINDOWS_PORT.ko.md).
struct FocusContextFixtureTests {
    static let url = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/mcp/focus-context-macos.json")

    /// Requests as text; `nil` stands for no input (standard input is a terminal).
    static let maxCharacterInputs: [String?] = [
        nil,
        "",
        #"{"maxCharacters":12000}"#,
        #"{"maxCharacters":10}"#,
        #"{"maxCharacters":999999}"#,
        #"{"maxCharacters":-5}"#,
        #"{"maxCharacters":0}"#,
        #"{"maxCharacters":1200.0}"#,
        #"{"maxCharacters":1200.5}"#,
        #"{"maxCharacters":1.2e3}"#,
        #"{"maxCharacters":"1200"}"#,
        #"{"maxCharacters":true}"#,
        #"{"maxCharacters":false}"#,
        #"{"maxCharacters":null}"#,
        #"{"maxCharacters":9223372036854775807}"#,
        #"{"maxCharacters":99999999999999999999}"#,
        #"{"maxCharacters":-99999999999999999999}"#,
        #"{"maxCharacters":[700]}"#,
        #"{"MaxCharacters":700}"#,
        #"{"maxCharacters":800,"maxCharacters":900}"#,
        "\u{FEFF}" + #"{"maxCharacters":700}"#,
        #"  {"maxCharacters":700}"# + "\n",
        #"{"maxCharacters":700} x"#,
        #"[{"maxCharacters":700}]"#,
        "not json",
        #"{"protocol":"focus-context","version":1,"purpose":"dictation","app":{"pid":4242},"maxCharacters":3000}"#,
    ]

    static let toolResponses: [String] = [
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"Unknown tool"}],"isError":true}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":false}"}],"isError":false}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true,\"title\":\"a\"}"}]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true}"}],"isError":1}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true}"}],"isError":0}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true}"}],"isError":"true"}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true}"}],"isError":null}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true}"},5]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"focused\":true}"},{"type":"image"}]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text"}]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":5}]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"[1,2]"}]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"not json"}]}}"#,
        #"{"jsonrpc":"2.0","id":1,"result":{"content":{"type":"text","text":"{}"}}}"#,
        #"{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"Method not found"}}"#,
        #"[]"#,
        "",
    ]

    static let screen300 = (1...300).map { "line \($0)" }.joined(separator: "\n") + "\n\n"

    /// A focused terminal as the tool's text, and the limit; the branch of a directory ending in `api` is `fix/login`.
    static let terminalInputs: [(terminal: String, maxCharacters: Int)] = [
        (json(["focused": true, "title": "zdmcpterm", "custom_title": "dev server", "group": "Work", "kind": "local",
               "working_directory": "/Users/me/src/api", "screen": screen300]), 800),
        (json(["focused": true, "title": "prod", "group": "Servers", "kind": "ssh", "ssh_host": "db.example.com",
               "ssh_user": "deploy", "working_directory": NSNull(), "screen": "$ uptime"]), 6000),
        (#"{"focused":false}"#, 6000),
        (#"{}"#, 6000),
        (#"{"focused":1,"title":"one"}"#, 6000),
        (#"{"focused":1.0,"title":"one point zero"}"#, 6000),
        (#"{"focused":2,"title":"two"}"#, 6000),
        (#"{"focused":"true","title":"text"}"#, 6000),
        (#"{"focused":true}"#, 6000),
        (#"{"focused":true,"custom_title":null,"title":"main","unique_name":"local-main"}"#, 6000),
        (#"{"focused":true,"custom_title":5,"unique_name":"local-main"}"#, 6000),
        (#"{"focused":true,"title":"t","kind":"ssh","ssh_user":"root"}"#, 6000),
        (#"{"focused":true,"title":"t","kind":"ssh","ssh_host":"h.example"}"#, 6000),
        (#"{"focused":true,"title":"t","kind":"local","ssh_host":"h.example","group":"G"}"#, 6000),
        (#"{"focused":true,"title":"api server","working_directory":"/srv/api","screen":"ok"}"#, 6000),
        (#"{"focused":true,"title":"root","working_directory":"/","screen":"ok"}"#, 6000),
        (#"{"focused":true,"title":"empty","working_directory":"","screen":"ok"}"#, 6000),
        (#"{"focused":true,"title":"slashes","working_directory":"/a//b/","screen":"ok"}"#, 6000),
        (#"{"focused":true,"title":"x","working_directory":"/Users/me/src/api","screen":"one\ntwo"}"#, 10),
        (#"{"focused":true,"title":"x","screen":"   \n\t\n"}"#, 6000),
        (#"{"focused":true,"title":"x","screen":5}"#, 6000),
        (json(["focused": true, "title": "운영 서버", "group": "운영", "kind": "local", "working_directory": "/srv/배포",
               "screen": "가나다\n🇰🇷🇰🇷 e\u{301}\r\n마지막 줄\u{2028}\u{85} \n"]), 40),
        (json(["focused": true, "title": "crlf", "screen": "first\r\nsecond\r\nthird\r\n"]), 25),
        (json(["focused": true, "title": "esc", "screen": "a\u{1B}[0m \"quoted\" back\\slash\ttab /path"]), 6000),
        // Whether the title already names the folder is decided by whole characters, canonically.
        (json(["focused": true, "title": "cafe\u{301} log", "working_directory": "/srv/cafe"]), 6000),
        (json(["focused": true, "title": "caf\u{E9} log", "working_directory": "/srv/cafe\u{301}"]), 6000),
    ]

    static let newestLineInputs: [(text: String, limit: Int)] = [
        ("a\nb\nc", 3),
        ("abc", 2),
        ("abc", 3),
        ("x\r\ny\r\nz", 4),
        ("line  \t\n\n", 100),
        ("a\u{0B}", 10),
        ("a\u{0C}", 10),
        ("a\u{85}", 10),
        ("a\u{2028}", 10),
        ("a\u{2029}", 10),
        ("a\u{A0}", 10),
        ("a\u{3000}", 10),
        ("a\u{FEFF}", 10),
        ("a\u{200B}", 10),
        ("", 5),
        ("\n\n", 5),
        ("🇰🇷🇰🇷\n가나다", 4),
        ("e\u{301}e\u{301}\ne\u{301}", 2),
        ("abc\n", 1),
        ("one\ntwo\nthree", 0),
    ]

    static func json(_ object: [String: Any]) -> String {
        String(decoding: try! JSONSerialization.data(withJSONObject: object, options: [.sortedKeys]), as: UTF8.self)
    }

    static func parsed(_ data: Data) -> Any {
        (try? JSONSerialization.jsonObject(with: data)) ?? NSNull()
    }

    static func fixture() -> [String: Any] {
        func orNull(_ value: Any?) -> Any { value ?? NSNull() }

        let maxCharacters = maxCharacterInputs.map { input -> [String: Any] in
            ["input": orNull(input), "maxCharacters": FocusContextProvider.requestedMaxCharacters(in: input.map { Data($0.utf8) })]
        }
        let utf16 = Data([0xFF, 0xFE]) + #"{"maxCharacters":700}"#.data(using: .utf16LittleEndian)!
        let maxCharactersUTF16: [String: Any] = [
            "base64": utf16.base64EncodedString(),
            "maxCharacters": FocusContextProvider.requestedMaxCharacters(in: utf16),
        ]

        let focused = toolResponses.map { response -> [String: Any] in
            ["response": response, "terminal": orNull(FocusContextProvider.focusedTerminal(fromToolResponse: Data(response.utf8)))]
        }

        let responses = terminalInputs.map { input -> [String: Any] in
            let terminal = (try? JSONSerialization.jsonObject(with: Data(input.terminal.utf8))) as? [String: Any] ?? [:]
            let output = FocusContextProvider.response(fromFocusedTerminal: terminal, maxCharacters: input.maxCharacters) {
                $0.hasSuffix("api") ? "fix/login" : nil
            }
            return [
                "terminal": input.terminal, "maxCharacters": input.maxCharacters,
                "text": String(decoding: output, as: UTF8.self), "json": parsed(output),
            ]
        }

        let newest = newestLineInputs.map { input -> [String: Any] in
            ["text": input.text, "limit": input.limit, "newest": FocusContextProvider.newestLines(of: input.text, limit: input.limit)]
        }

        return [
            "maxCharacters": maxCharacters, "maxCharactersUTF16": maxCharactersUTF16, "focusedTerminal": focused,
            "responses": responses, "newestLines": newest,
            "failure": String(decoding: FocusContextProvider.failure("not_running", "zdmcpterm is not running."), as: UTF8.self),
        ]
    }

    @Test func focusContextFunctionsMatchTheFixture() throws {
        let data = try JSONSerialization.data(
            withJSONObject: Self.fixture(), options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        )
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try FileManager.default.createDirectory(at: Self.url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: Self.url)
            return
        }
        #expect(try Data(contentsOf: Self.url) == data, "focus-context-macos.json no longer matches; if the change is deliberate, rewrite it")
    }
}
