import Foundation
import Testing
@testable import ZDMCPTermCore

/// Pins the text functions the Windows app (C#, `windows/`) ports from this module: ANSI stripping, decoding of
/// terminal output bytes, `~/.ssh/config` parsing, the SSH connection detector and session titles.
///
/// The inputs live here. `Fixtures/terminal/text-macos.json` holds them with the outputs this app computes; run
/// with `ZD_WRITE_FIXTURES=1` to write it again after a deliberate change. The Windows tests read the inputs from
/// the file and must compute the same outputs. The rows aim at what plain ASCII tests miss: graphemes, broken
/// escape sequences and UTF-8, the line breaks Foundation splits on, and Swift's number parsing.
struct TerminalTextFixtureTests {
    static let url = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/terminal/text-macos.json")

    static let stripInputs: [String] = [
        "\u{1B}[32mHello\u{1B}[0m \u{1B}]0;WindowTitle\u{07}World\r\nLine2\u{1B}[1;31m!\u{1B}[0m\r\n",
        // Backspace removes one Character (grapheme cluster), never at a line start.
        "cafe\u{301}\u{08}!",
        "e\u{301}\u{301}\u{08}",
        "a😀\u{08}b",
        "a👨‍👩‍👧\u{08}b",
        "👍🏽\u{08}",
        "x🇰🇷🇺🇸\u{08}",
        "\u{1100}\u{1161}\u{11A8}\u{08}z",
        "한글\u{08}\u{08}",
        "\u{600}1\u{08}",
        "line\n\u{08}x",
        "\u{08}\u{08}start",
        // Escape sequences cut off, terminated, or of other kinds.
        "abc\u{1B}",
        "abc\u{1B}[12",
        "x\u{1B}]0;title",
        "\u{1B}]0;t\u{1B}\\x",
        "\u{1B}P1$r\u{1B}\\after",
        "\u{1B}_apc\u{07}still\u{1B}\\end",
        "\u{1B}(Bx\u{1B})0y",
        "\u{1B}(",
        "\u{1B}7saved\u{1B}8",
        "\u{1B}\u{1B}[31mx",
        "ab\u{1B}[\u{08}c",
        "\u{1B}[?2004h\u{1B}[38;2;1;2;3mrgb",
        "\u{9B}31mC1",
        // Carriage returns and other controls.
        "50%\r100%\r\n",
        "end\r",
        "a\r\r\nb",
        "a\u{00}b\u{07}c",
        "tab\there\u{7F}",
        "",
    ]

    /// Output arriving in chunks, as `OutputRingBuffer` gets it from the PTY.
    static let byteInputs: [[[UInt8]]] = [
        [[0x68, 0x69, 0xFF, 0x21]],
        [[0xE2, 0x82]],
        [[0xE2, 0x82, 0x41]],
        [[0xC0, 0xAF]],
        [[0xED, 0xA0, 0x80]],
        [[0xF4, 0x90, 0x80, 0x80]],
        [[0xF0, 0x9F], [0x98, 0x80]],
        [[0x1B, 0x5B, 0xFF, 0x6D, 0x78]],
        [[0xEF, 0xBB, 0xBF, 0x78]],
        [Array("Welcome to Ubuntu\r\n".utf8)],
        [Array("deploy@db's password: ".utf8)],
    ]

    static let sshConfigInputs: [String] = [
        """
        # Global defaults
        Host *
            ServerAliveInterval 60
            User defaultuser

        Host prod-web prod-api
            HostName 10.10.0.20
            User deploy
            Port 2222
            IdentityFile ~/.ssh/id_ed25519_prod
            ProxyJump bastion

        Host *.internal !secret-box
            User internal

        Host db-main # inline comment
            HostName=db.example.com
            User="pgadmin"
        """,
        "Host breaks\u{0B}HostName vt.example\u{0C}User ff\u{85}Port 2200\u{2028}IdentityFile ls\u{2029}ProxyJump ps",
        "Host crlf\r\n  HostName crlf.example\r\n  Port 2222\r\n",
        "\u{A0}Host nbsp\n\u{A0}\u{A0}HostName nb.example\n\tUser\u{A0}nbspuser",
        "Host p1\n Port +22\nHost p2\n Port 22x\nHost p3\n Port -1\nHost p4\n Port \"2022\"\nHost p5\n Port 0x16\nHost p6\n Port ２２\nHost p7\n Port 22",
        "Host q\n User \"a#b\" # trailing\n HostName \"h\"\n IdentityFile \"C:\\Users\\me\\.ssh\\id x\"",
        "HOST Upper\n HOSTNAME up.example\n user lower\nHost=eq\nHostName = eq.example\nUser=  equser",
        "Host d\n User first\nHost d\n User second\n HostName dh",
        "Host m\n User mu\nMatch host m\n User matched\n HostName mh",
        "Host \"quoted alias\" plain\n User qa",
        "Host \"open\n User x",
        "Host\nHost  \nUser x\nHost\ttab1\ttab2\n\tHostName\ttab.example",
        "Host ü-ñ\n HostName ü.example\n User \"\"",
        "Host a b a\n User z\n#Host hidden\nInclude other.conf\nHost after",
    ]

    static let detectorInputs: [String] = [
        "",
        "   \n\t\n",
        "deploy@192.0.2.30's password: ",
        "PASSWORD:",
        "Enter PASSPHRASE for key '/x':",
        "Verification code:",
        "Welcome\u{0B}deploy@x:~$ ",
        "Permission denied, please try again.\u{2028}deploy@x's password: ",
        "\u{A0}\u{A0}yes\u{A0}",
        "Last login: Thu\u{85}deploy@x:~$",
        "@@@@\u{0C}WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!",
        "ssh: connect to host 192.0.2.31 port 22: Connection refused",
        "Received disconnect from 192.0.2.1 port 22:2: Too many authentication failures",
        "password:\n1\n2\n3\n4\n5\n6",
        "Are you sure you want to continue connecting (yes/no/[fingerprint])? yes\n"
            + "Warning: Permanently added 'x' (ED25519) to the list of known hosts.\nroot@x's password: ",
        "Mot de passe :",
        "ssh: Could not resolve hostname bad.invalid: No such host is known.",
        "Permission denied (publickey,keyboard-interactive).",
    ]

    static let titleInputs: [(raw: String?, defaultTitle: String)] = [
        ("  build box  ", "prod-api #2"),
        ("line1\nline2\tend", "prod-api #2"),
        ("", "prod-api #2"),
        ("   \n ", "prod-api #2"),
        (nil, "prod-api #2"),
        (" prod-api #2 ", "prod-api #2"),
        ("Prod-API #2", "prod-api #2"),
        ("e\u{301}", "\u{E9}"),
        ("a\u{200B}b", "d"),
        ("soft\u{AD}hyphen", "d"),
        ("\u{A0}nbsp\u{A0}", "d"),
        ("👨‍👩‍👧 family", "d"),
        ("\u{1F}x\u{7F}", "d"),
        ("\u{2028}sep", "d"),
        (String(repeating: "가", count: 70), "d"),
        (String(repeating: "e\u{301}", count: 70), "d"),
        (String(repeating: "🇰🇷", count: 70), "d"),
        (String(repeating: "a", count: 63) + " bcd", "d"),
    ]

    static let defaultTitleInputs: [(profileName: String, sessionIndex: Int)] = [
        ("prod-api", 1), ("prod-api", 2), ("x", 0), ("x", -1), ("운영", 12),
    ]

    static func fixture() -> [String: Any] {
        func orNull(_ value: Any?) -> Any { value ?? NSNull() }

        let strip = stripInputs.map { ["input": $0, "output": ANSIStripper.strip($0)] }

        let bytes = byteInputs.map { chunks -> [String: Any] in
            let buffer = OutputRingBuffer()
            for chunk in chunks { buffer.append(Data(chunk)) }
            let combined = Data(chunks.joined())
            return [
                "chunks": chunks.map { Data($0).base64EncodedString() },
                "text": buffer.read(stripANSI: true).text,
                "raw": buffer.read(stripANSI: false).text,
                "established": SSHConnectionStateDetector.hasEstablishedSession(in: combined),
            ]
        }

        let sshConfig = sshConfigInputs.map { content -> [String: Any] in
            [
                "content": content,
                "entries": SSHConfigParser.parse(content: content).map { entry -> [String: Any] in
                    [
                        "alias": entry.alias,
                        "hostName": orNull(entry.hostName),
                        "user": orNull(entry.user),
                        "port": orNull(entry.port),
                        "identityFile": orNull(entry.identityFile),
                        "proxyJump": orNull(entry.proxyJump),
                        "summary": entry.summary,
                    ]
                },
            ]
        }

        let detector = detectorInputs.map { text -> [String: Any] in
            [
                "text": text,
                "established": SSHConnectionStateDetector.hasEstablishedSession(inStrippedText: text),
                "prompt": orNull(SSHConnectionStateDetector.detectInteractivePrompt(inStrippedText: text)?.rawValue),
                "fatal": orNull(SSHConnectionStateDetector.detectFatalError(inStrippedText: text)?.rawValue),
            ]
        }

        let titles = titleInputs.map { input -> [String: Any] in
            [
                "raw": orNull(input.raw),
                "defaultTitle": input.defaultTitle,
                "normalized": orNull(LiveSessionSummary.normalizedCustomTitle(input.raw, defaultTitle: input.defaultTitle)),
            ]
        }

        let defaultTitles = defaultTitleInputs.map { input -> [String: Any] in
            [
                "profileName": input.profileName,
                "sessionIndex": input.sessionIndex,
                "title": LiveSessionSummary.defaultTitle(profileName: input.profileName, sessionIndex: input.sessionIndex),
            ]
        }

        return [
            "strip": strip, "bytes": bytes, "sshConfig": sshConfig, "detector": detector,
            "titles": titles, "defaultTitles": defaultTitles,
        ]
    }

    @Test func terminalTextFunctionsMatchTheFixture() throws {
        let data = try JSONSerialization.data(
            withJSONObject: Self.fixture(), options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        )
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try FileManager.default.createDirectory(at: Self.url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: Self.url)
            return
        }
        #expect(try Data(contentsOf: Self.url) == data, "text-macos.json no longer matches; if the change is deliberate, rewrite it")
    }
}
