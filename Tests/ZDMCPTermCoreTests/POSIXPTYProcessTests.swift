import Foundation
import Testing
@testable import ZDMCPTermCore

struct POSIXPTYProcessTests {
    @Test func spawnsShellRunsCommandResizesAndExitsCleanly() async throws {
        let buffer = OutputRingBuffer()
        let exitBox = ExitBox()

        let pty = POSIXPTYProcess(
            label: "test-pty",
            onData: { data in
                buffer.append(data)
            },
            onExit: { code, _ in
                exitBox.set(code)
            }
        )

        let spec = ProcessLaunchSpec(
            executable: "/bin/sh",
            arguments: [],
            environment: [
                "TERM": "xterm-256color",
                "PATH": "/usr/bin:/bin:/usr/sbin:/sbin",
            ],
            workingDirectory: "/tmp"
        )

        try pty.start(spec: spec, cols: 100, rows: 30)
        #expect(pty.isRunning)

        pty.resize(cols: 120, rows: 40)
        pty.write(Data("echo ZDMCPTERM_PTY_OK_12345; exit 0\r".utf8))

        let deadline = Date().addingTimeInterval(5.0)
        while Date() < deadline && exitBox.value == nil {
            try await Task.sleep(nanoseconds: 50_000_000)
        }

        let output = buffer.read(sinceSeq: 0, stripANSI: true).text
        #expect(output.contains("ZDMCPTERM_PTY_OK_12345"))
        #expect(exitBox.value == 0)
    }
}

private final class ExitBox: @unchecked Sendable {
    private let lock = NSLock()
    private var code: Int32?

    var value: Int32? {
        lock.lock()
        defer { lock.unlock() }
        return code
    }

    func set(_ value: Int32) {
        lock.lock()
        defer { lock.unlock() }
        code = value
    }
}
