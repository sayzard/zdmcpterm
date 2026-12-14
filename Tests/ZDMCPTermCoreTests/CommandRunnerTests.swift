import Foundation
import Testing
@testable import ZDMCPTermCore

/// `CommandRunner` with real shells. Each gets an empty home folder, so the developer's startup files play no part.
@MainActor
struct CommandRunnerTests {
    /// One shell in a pseudoterminal, wired up as the session managers do it.
    @MainActor
    final class Rig {
        let home: URL
        let buffer: OutputRingBuffer
        let tracker = ShellActivityTracker()
        private var process: POSIXPTYProcess!
        private let isSSHLike: Bool

        /// - Parameters:
        ///   - integrated: Whether the shell gets `ShellIntegration`.
        ///   - isSSHLike: Hides the foreground process, which an SSH session cannot see.
        init(
            _ shell: String, integrated: Bool = true, isSSHLike: Bool = false, startupFiles: [String: String] = [:],
            environment: [String: String] = [:], bufferSize: Int = 2 * 1024 * 1024
        ) throws {
            self.isSSHLike = isSSHLike
            buffer = OutputRingBuffer(maxBytes: bufferSize)
            home = FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-runner-\(UUID().uuidString)")
            try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
            for (name, contents) in startupFiles {
                try Data(contents.utf8).write(to: home.appendingPathComponent(name))
            }
            let base = ["HOME": home.path, "PATH": "/usr/bin:/bin", "TERM": "xterm-256color", "LANG": "en_US.UTF-8"]
            let spec = ProcessLaunchSpec(
                executable: shell, arguments: ["-l"], environment: base.merging(environment) { $1 }, workingDirectory: home.path
            )
            let integratedSpec = integrated
                ? ShellIntegration.applied(to: spec, directory: home.appendingPathComponent("integration"))
                : nil
            let buffer = buffer, tracker = tracker
            process = POSIXPTYProcess(onData: { data in
                tracker.consume(data)
                buffer.append(data)
            }, onExit: { _, _ in })
            tracker.begin(expectsMarks: integratedSpec != nil)
            try process.start(spec: integratedSpec ?? spec, cols: 120, rows: 36)
        }

        var foreground: ShellForeground? { isSSHLike ? nil : process.foreground }

        var activity: TerminalActivity { TerminalActivity(tracker: tracker, foreground: foreground) }

        func run(_ command: String, timeout: Double = 10, waitFor: String? = nil, allowBusy: Bool = false) async throws -> CommandRunResult {
            try await CommandRunner(
                sessionName: "rig",
                buffer: buffer,
                tracker: tracker,
                isSSH: isSSHLike,
                status: { [process] in process!.isRunning ? .running : .disconnected(exitCode: 0) },
                foreground: { self.foreground },
                write: { [process] in process!.write($0) },
                screenTail: { "SCREEN" }
            ).run(CommandRunRequest(command: command, timeoutSeconds: timeout, waitForPattern: waitFor, allowBusy: allowBusy))
        }

        /// Presses Ctrl+C until the shell is idle: macOS's bash 3.2 loses one that arrives between two commands.
        func interrupt() async throws {
            let deadline = Date().addingTimeInterval(5)
            repeat {
                process.write(Data([0x03]))
                try await Task.sleep(nanoseconds: 300_000_000)
            } while activity.busy != false && Date() < deadline
        }

        func close() {
            process.terminate()
            try? FileManager.default.removeItem(at: home)
        }
    }

    nonisolated static let markedShells = ["/bin/zsh", "/bin/bash", "/bin/sh"]

    @Test(arguments: markedShells)
    func waitsThroughPausesAndReportsTheExitCode(shell: String) async throws {
        let rig = try Rig(shell)
        defer { rig.close() }

        let failed = try await rig.run("false")
        #expect(failed.completed == true)
        #expect(failed.commandExitCode == 1)
        #expect(failed.exitCode == nil)

        // The output pauses longer than the old 0.35 s idle wait.
        let paused = try await rig.run("echo first; sleep 1; echo second; (exit 7)")
        #expect(paused.completed == true)
        #expect(paused.commandExitCode == 7)
        #expect(paused.output.components(separatedBy: "second").count > 2, "echoed command and its output")
        #expect(!paused.timedOut)

        let lines = try await rig.run("echo one\rsleep 0.6\r(exit 3)")
        #expect(lines.completed == true)
        #expect(lines.commandExitCode == 3)
    }

    @Test(arguments: markedShells)
    func reportsACommandThatOutlivesTheTimeoutAndRefusesTheNextOne(shell: String) async throws {
        let rig = try Rig(shell)
        defer { rig.close() }

        let slow = try await rig.run("sleep 30", timeout: 1)
        #expect(slow.completed == false)
        #expect(slow.timedOut)
        #expect(slow.commandExitCode == nil)
        #expect(rig.activity == TerminalActivity(busy: true, foregroundProcess: "sleep"))

        let sentBefore = rig.buffer.latestSeq
        do {
            _ = try await rig.run("echo SHOULD_NOT_RUN")
            Issue.record("a busy terminal took the command")
        } catch TerminalSessionError.sessionBusy(_, let process) {
            #expect(process == "sleep")
        }
        #expect(rig.buffer.latestSeq == sentBefore)

        try await rig.interrupt()
        let next = try await rig.run("echo again")
        #expect(next.completed == true)
        #expect(next.commandExitCode == 0)
    }

    @Test func typesIntoABusyTerminalWhenAllowed() async throws {
        let rig = try Rig("/bin/zsh")
        defer { rig.close() }

        // `cat` answers each line and never ends, so nothing tells when "a command" does.
        let start = try await rig.run("cat", timeout: 0.5)
        #expect(start.completed == false)
        let line = try await rig.run("to cat", allowBusy: true)
        #expect(line.completed == nil)
        #expect(!line.timedOut)
        #expect(line.output.components(separatedBy: "to cat").count == 3, "echo and cat's answer")
        try await rig.interrupt()

        // Typed ahead of the shell: the result is that of the new command, not of the one that was running.
        _ = try await rig.run("sleep 1.2", timeout: 0.5)
        let ahead = try await rig.run("(exit 5)", waitFor: "never printed", allowBusy: true)
        #expect(ahead.completed == true)
        #expect(ahead.commandExitCode == 5)
        #expect(ahead.waitForMatched == false)
    }

    @Test func aSecondRunWaitsItsTurn() async throws {
        let rig = try Rig("/bin/zsh")
        defer { rig.close() }
        async let first = rig.run("sleep 1")
        try await Task.sleep(nanoseconds: 20_000_000)
        await #expect(throws: TerminalSessionError.self) { try await rig.run("echo second") }
        #expect(try await first.completed == true)
    }

    @Test(arguments: ["/bin/zsh", "/bin/bash", "/bin/dash"])
    func waitForReturnsAtTheOutputAndNotAtTheEcho(shell: String) async throws {
        let rig = try Rig(shell)
        defer { rig.close() }
        let started = Date()
        let result = try await rig.run("sleep 1; echo READY_1; sleep 20", waitFor: #"^READY_\d"#)
        let elapsed = Date().timeIntervalSince(started)
        #expect(result.waitForMatched == true)
        #expect(result.completed == false)
        #expect(!result.timedOut)
        #expect(elapsed >= 1 && elapsed < 8, "elapsed \(elapsed)")
        try await rig.interrupt()

        let echoOnly = try await rig.run(": READY_2", waitFor: "READY_2")
        #expect(echoOnly.waitForMatched == false)
        #expect(echoOnly.completed == true)
    }

    @Test func aSlowPatternCannotOutliveTheTimeout() async throws {
        let rig = try Rig("/bin/zsh")
        defer { rig.close() }
        let started = Date()
        let result = try await rig.run("printf 'a%.0s' {1..60}; echo '!'; sleep 20", timeout: 2, waitFor: "^(a+)+$")
        #expect(result.waitForMatched == false)
        #expect(result.timedOut)
        #expect(Date().timeIntervalSince(started) < 10)
    }

    @Test func aLocalShellWithoutMarksIsWatchedThroughItsForegroundProcess() async throws {
        let rig = try Rig("/bin/dash")
        defer { rig.close() }
        let paused = try await rig.run("echo first; sleep 1; echo second")
        #expect(paused.completed == true)
        #expect(paused.commandExitCode == nil)
        #expect(paused.output.components(separatedBy: "second").count > 2)

        let slow = try await rig.run("sleep 30", timeout: 1)
        #expect(slow.completed == false)
        #expect(rig.activity == TerminalActivity(busy: true, foregroundProcess: "sleep"))
    }

    /// `sleep 1; echo second` on a slow machine: the shell is back in the foreground a moment before it prints again.
    @Test func theShellGetsTimeToPrintAfterAQuietProgramEnds() async throws {
        let buffer = OutputRingBuffer()
        let tracker = ShellActivityTracker()
        tracker.begin(expectsMarks: false)
        var typedAt: Date?
        var printed = false
        let result = try await CommandRunner(
            sessionName: "scripted",
            buffer: buffer,
            tracker: tracker,
            isSSH: false,
            status: { .running },
            foreground: {
                let elapsed = typedAt.map { Date().timeIntervalSince($0) } ?? 0
                if elapsed >= 1.2, !printed {
                    printed = true
                    buffer.append(Data("second\r\n$ ".utf8))
                }
                let sleeps = elapsed > 0.05 && elapsed < 1
                return ShellForeground(isShell: !sleeps, processName: sleeps ? "sleep" : nil, readsKeys: !sleeps)
            },
            write: { data in
                typedAt = Date()
                buffer.append(data + Data("\nfirst\r\n".utf8))
            },
            screenTail: { "" }
        ).run(CommandRunRequest(command: "run", timeoutSeconds: 10))
        #expect(result.completed == true)
        #expect(result.output.contains("second"))
    }

    @Test func overSSHWithoutMarksTheEndIsUnknown() async throws {
        let rig = try Rig("/bin/dash", isSSHLike: true)
        defer { rig.close() }
        let quick = try await rig.run("echo hi")
        #expect(quick.completed == nil)
        #expect(!quick.timedOut)
        #expect(rig.activity == .unknown)

        let awaited = try await rig.run("sleep 1; echo DONE_$((1 + 1))", waitFor: "DONE_2")
        #expect(awaited.waitForMatched == true)
    }

    @Test func overSSHARemoteShellThatSendsMarksIsFollowed() async throws {
        let rig = try Rig("/bin/zsh", isSSHLike: true)
        defer { rig.close() }
        let deadline = Date().addingTimeInterval(5)
        while rig.tracker.snapshot.state == .unknown, Date() < deadline {
            try await Task.sleep(nanoseconds: 50_000_000)
        }
        let paused = try await rig.run("sleep 1; (exit 4)")
        #expect(paused.completed == true)
        #expect(paused.commandExitCode == 4)
        _ = try await rig.run("sleep 30", timeout: 0.5)
        #expect(rig.activity == TerminalActivity(busy: true, foregroundProcess: nil))
    }

    @Test func aShellWaitingForTheRestOfACommandDoesNotHoldTheCall() async throws {
        let rig = try Rig("/bin/zsh")
        defer { rig.close() }
        let started = Date()
        let unfinished = try await rig.run("echo 'never closed", timeout: 20)
        #expect(unfinished.completed == nil)
        #expect(Date().timeIntervalSince(started) < 10)
    }

    @Test func aShellReplacedByAnotherOneIsNotBusyForever() async throws {
        let rig = try Rig("/bin/zsh")
        defer { rig.close() }
        _ = try await rig.run("exec /bin/zsh -f", timeout: 2)
        let after = try await rig.run("echo still here")
        #expect(after.completed == true)
        #expect(after.commandExitCode == nil)
    }

    @Test func tellsWhenTheStartOfTheOutputWasLost() async throws {
        let rig = try Rig("/bin/zsh", bufferSize: 100_000)
        defer { rig.close() }
        // The first command of a session counts too: its output starts at sequence number 0.
        let long = try await rig.run("seq 1 60000")
        #expect(long.completed == true)
        #expect(long.truncated)
        let short = try await rig.run("echo short")
        #expect(!short.truncated)
    }

    @Test func zshStartupFilesLoadAsUsualAndSeeNoTrace() async throws {
        let rig = try Rig("/bin/zsh", startupFiles: [
            ".zshenv": "export FROM_ZSHENV=env\n",
            ".zprofile": "export FROM_ZPROFILE=profile\n",
            ".zshrc": "precmd() { SEEN=$? }\nFROM_ZSHRC=rc\n",
        ])
        defer { rig.close() }
        let loaded = try await rig.run(#"echo "[$FROM_ZSHENV $FROM_ZPROFILE $FROM_ZSHRC ${ZDOTDIR-unset} ${ZDMCPTERM_ZDOTDIR-unset}]""#)
        #expect(loaded.output.contains("[env profile rc unset unset]"))
        _ = try await rig.run("(exit 9)")
        #expect(try await rig.run("echo seen=$SEEN").output.contains("seen=9"))
    }

    @Test func zshKeepsTheUsersZDOTDIR() async throws {
        let dotfiles = FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-zdotdir-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dotfiles, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dotfiles) }
        try Data("FROM_ZDOTDIR=yes\n".utf8).write(to: dotfiles.appendingPathComponent(".zshrc"))
        let rig = try Rig("/bin/zsh", environment: ["ZDOTDIR": dotfiles.path])
        defer { rig.close() }
        let result = try await rig.run(#"echo "[$FROM_ZDOTDIR $ZDOTDIR]""#)
        #expect(result.output.contains("[yes \(dotfiles.path)]"))
    }

    @Test func bashKeepsPromptCommandsAndDoesNotPassItsOwnOn() async throws {
        let rig = try Rig("/bin/bash", startupFiles: [
            ".bash_profile": "PROMPT_COMMAND=\"$PROMPT_COMMAND; SEEN=\\$?\"\n",
        ])
        defer { rig.close() }
        #expect(try await rig.run("(exit 9)").commandExitCode == 9)
        #expect(try await rig.run("echo seen=$SEEN").output.contains("seen=9"))
        #expect(try await rig.run("env | grep -c -e PROMPT_COMMAND -e PS0").output.contains("\n0\n"))
    }
}

struct ShellActivityTrackerTests {
    private func tracker(_ chunks: String...) -> ShellActivityTracker {
        let tracker = ShellActivityTracker()
        tracker.begin(expectsMarks: true)
        for chunk in chunks { tracker.consume(Data(chunk.utf8)) }
        return tracker
    }

    @Test func countsCommandsAndIgnoresTheEndBeforeTheFirstPrompt() {
        let first = tracker("\u{1B}]133;D;0\u{07}\u{1B}]133;A;redraw=0\u{07}% ").snapshot
        #expect(first.state == .atPrompt)
        #expect(first.finishedCount == 0)

        let running = tracker("\u{1B}]133;A\u{07}", "\u{1B}]133;C\u{07}out").snapshot
        #expect(running.state == .running)
        #expect(running.startedCount == 1)

        let ended = tracker("\u{1B}]133;A\u{1B}\\", "\u{1B}]133;C\u{1B}\\out", "\u{1B}]133;D;130;aid=1\u{1B}\\").snapshot
        #expect(ended.state == .atPrompt)
        #expect(ended.finishedCount == 1)
        #expect(ended.lastExitCode == 130)
        #expect(tracker("\u{1B}]133;A\u{07}\u{1B}]133;D\u{07}").snapshot.lastExitCode == nil)
    }

    @Test func joinsMarksSplitAcrossReadsAndSkipsOtherSequences() {
        let split = tracker("\u{1B}]133;A\u{07}", "\u{1B}", "]13", "3;C", "\u{07}").snapshot
        #expect(split.state == .running)

        let others = "\u{1B}]0;133;C\u{07}\u{1B}]1337;File=\(String(repeating: "x", count: 5000))\u{07}\u{1B}[133;C]133;C\u{1B}]133"
        #expect(tracker("\u{1B}]133;A\u{07}" + others).snapshot.state == .atPrompt)
        // A sequence cut off by another one.
        #expect(tracker("\u{1B}]133;A\u{07}\u{1B}]0;title\u{1B}]133;C\u{07}").snapshot.state == .running)
    }

    @Test func theEchoOfTheCommandIsNotItsOutput() {
        #expect(CommandRunner.withoutEcho(of: "echo hi", in: "% echo hi\nhi\n% ") == "hi\n% ")
        #expect(CommandRunner.withoutEcho(of: "echo hi", in: "% echo h") == "")
        #expect(CommandRunner.withoutEcho(of: "a\nb", in: "% a\nA\n% b\nB") == "% b\nB")
    }
}

/// `open_terminal` waiting for SSH, and the fields of `run_command` and `list_terminals`, through the router.
@MainActor
struct CommandToolTests {
    private let store: WorkspaceStore
    private let sessions = HeadlessPTYSessionManager()
    private let approvals = MCPApprovalManager()
    private let router: MCPToolRouter

    init() {
        store = WorkspaceStore(
            storageURL: FileManager.default.temporaryDirectory
                .appendingPathComponent("zdmcpterm-command-\(UUID().uuidString)").appendingPathComponent("workspace.json"),
            seedDefaultsIfEmpty: true
        )
        store.securityPolicy.mode = .autoApprove
        router = MCPToolRouter(store: store, sessionManager: sessions, approvalManager: approvals)
    }

    private func call(_ name: String, _ arguments: [String: JSONValue]) async throws -> (isError: Bool, text: String, json: [String: Any]) {
        let request = JSONRPCRequest(
            jsonrpc: "2.0", id: .int(1), method: "tools/call",
            params: .object(["name": .string(name), "arguments": .object(arguments)])
        )
        let response = try #require(await router.handle(request))
        let text = response.result?["content"]?.arrayValue?.first?["text"]?.stringValue ?? ""
        let json = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any]
        return (response.result?["isError"]?.boolValue ?? false, text, json ?? [:])
    }

    @Test func runCommandReportsHowTheCommandEndedAndHidesTheScreenByDefault() async throws {
        let created = try await call("create_terminal", [
            "unique_name": .string("runner"), "group": .string("Run"), "kind": .string("local"), "shell": .string("/bin/sh"),
        ])
        let session = JSONValue.string(try #require(created.json["session_id"] as? String))
        defer { sessions.closeSessions(for: store.profile(named: "runner")!.id) }

        _ = try await call("run_command", ["session_id": session, "command": .string("echo EARLIER_SECRET")])
        let failed = try await call("run_command", ["session_id": session, "command": .string("false")])
        #expect(failed.json["completed"] as? Bool == true)
        #expect(failed.json["command_exit_code"] as? Int == 1)
        #expect(failed.json["exit_code"] is NSNull)
        #expect(failed.json["truncated"] as? Bool == false)
        #expect(failed.json["wait_for_matched"] == nil)
        #expect(failed.json["screen_tail"] == nil)
        #expect(!failed.text.contains("EARLIER_SECRET"))

        let withScreen = try await call("run_command", [
            "session_id": session, "command": .string("true"), "include_screen_tail": .bool(true),
        ])
        #expect((withScreen.json["screen_tail"] as? String)?.contains("EARLIER_SECRET") == true)

        let invalid = try await call("run_command", ["session_id": session, "command": .string("true"), "wait_for": .string("(")])
        #expect(invalid.isError)
        #expect(invalid.text.contains("wait_for"))

        let idle = try await call("list_terminals", ["group": .string("Run")])
        let idleEntry = try #require((idle.json["terminals"] as? [[String: Any]])?.first)
        #expect(idleEntry["busy"] as? Bool == false)
        #expect(idleEntry["foreground_process"] is NSNull)

        _ = try await call("run_command", ["session_id": session, "command": .string("sleep 30"), "timeout_seconds": .double(0.5)])
        let busy = try await call("list_terminals", ["group": .string("Run")])
        let busyEntry = try #require((busy.json["terminals"] as? [[String: Any]])?.first)
        #expect(busyEntry["busy"] as? Bool == true)
        #expect(busyEntry["foreground_process"] as? String == "sleep")
        #expect(busyEntry["status"] as? String == "running")

        let refused = try await call("run_command", ["session_id": session, "command": .string("echo NO")])
        #expect(refused.isError)
        #expect(refused.text.contains("TERMINAL_BUSY"))
        #expect(refused.text.contains("'sleep'"))
    }

    @Test func aBusyTerminalIsRefusedBeforeTheUserIsAsked() async throws {
        let created = try await call("create_terminal", [
            "unique_name": .string("asked"), "group": .string("Run"), "kind": .string("local"), "shell": .string("/bin/sh"),
        ])
        let session = JSONValue.string(try #require(created.json["session_id"] as? String))
        defer { sessions.closeSessions(for: store.profile(named: "asked")!.id) }
        _ = try await call("run_command", ["session_id": session, "command": .string("sleep 30"), "timeout_seconds": .double(0.5)])

        store.securityPolicy.mode = .strict
        var asked = false
        approvals.onApprovalRequested = { [weak approvals] request in
            asked = true
            Task { @MainActor in approvals?.reject(requestId: request.id, reason: "test") }
        }
        let refused = try await call("run_command", ["session_id": session, "command": .string("echo NO")])
        #expect(refused.text.contains("TERMINAL_BUSY"))
        #expect(!asked)
        // Typing into the running program still needs the approval any command needs.
        let typed = try await call("run_command", ["session_id": session, "command": .string("NO"), "allow_busy": .bool(true)])
        #expect(typed.text.contains("USER_REJECTED"))
        #expect(asked)
    }

    @Test func openTerminalWaitsForTheOutcomeOfAnSSHConnection() async throws {
        // Port 1 of this computer refuses connections.
        _ = try await call("create_terminal", [
            "unique_name": .string("refused"), "group": .string("Open"), "kind": .string("ssh"),
            "ssh_host": .string("127.0.0.1"), "ssh_port": .int(1), "open_now": .bool(false),
        ])
        defer { sessions.closeSessions(for: store.profile(named: "refused")!.id) }
        let unwaited = try await call("open_terminal", ["unique_name": .string("refused"), "wait_until_connected": .bool(false)])
        #expect(unwaited.json["status"] as? String == "connecting")

        let waited = try await call("open_terminal", ["unique_name": .string("refused"), "new_session": .bool(true)])
        #expect(!waited.isError)
        #expect(waited.json["status"] as? String == "disconnected")
        #expect(waited.json["connected"] as? Bool == false)
        #expect(waited.json["exit_code"] as? Int == 255)
        #expect(waited.json["timed_out"] as? Bool == false)
        #expect(waited.json["requires_interaction"] as? Bool == false)

        let local = try await call("open_terminal", ["unique_name": .string("local-main")])
        #expect(local.json["connected"] as? Bool == true)
        sessions.closeSessions(for: store.profile(named: "local-main")!.id)
    }
}
