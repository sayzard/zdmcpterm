import Foundation

/// What `run_command` asks of a session.
public struct CommandRunRequest: Sendable {
    public var command: String
    /// Clamped to 0.5–60 seconds.
    public var timeoutSeconds: Double
    /// How long output must pause to count as settled, where nothing tells when the command ends.
    public var idleWaitMilliseconds: UInt64
    /// Returns as soon as the command's output, without the echoed command, matches this regular expression.
    public var waitForPattern: String?
    /// Types the command even while another program runs in the session.
    public var allowBusy: Bool
    public var includeScreenTail: Bool

    public init(
        command: String,
        timeoutSeconds: Double = 5,
        idleWaitMilliseconds: UInt64 = 350,
        waitForPattern: String? = nil,
        allowBusy: Bool = false,
        includeScreenTail: Bool = false
    ) {
        self.command = command
        self.timeoutSeconds = timeoutSeconds
        self.idleWaitMilliseconds = idleWaitMilliseconds
        self.waitForPattern = waitForPattern
        self.allowBusy = allowBusy
        self.includeScreenTail = includeScreenTail
    }
}

/// Types a command into a session and waits for it to end. Shared by the app's sessions and the headless ones.
///
/// The end of a command is known from the shell's OSC 133 marks, or, in a local session without them, from the shell
/// being back in the foreground. Over SSH without marks it is not known: the call returns when the output pauses,
/// and the result says so with `completed` nil.
@MainActor
public struct CommandRunner {
    private static let pollInterval: UInt64 = 50_000_000
    /// Without any mark for this long after the output paused, the shell is not going to send one, as when it waits
    /// for the rest of an unfinished command.
    private static let missingMarkWait: TimeInterval = 1.5

    let sessionName: String
    let buffer: OutputRingBuffer
    let tracker: ShellActivityTracker
    let isSSH: Bool
    let status: () -> TerminalSessionStatus
    /// Nil for an SSH session, and while a local shell is being started.
    let foreground: () -> ShellForeground?
    let write: (Data) -> Void
    let screenTail: () -> String

    public init(
        sessionName: String,
        buffer: OutputRingBuffer,
        tracker: ShellActivityTracker,
        isSSH: Bool,
        status: @escaping () -> TerminalSessionStatus,
        foreground: @escaping () -> ShellForeground?,
        write: @escaping (Data) -> Void,
        screenTail: @escaping () -> String
    ) {
        self.sessionName = sessionName
        self.buffer = buffer
        self.tracker = tracker
        self.isSSH = isSSH
        self.status = status
        self.foreground = foreground
        self.write = write
        self.screenTail = screenTail
    }

    public func run(_ request: CommandRunRequest) async throws -> CommandRunResult {
        let pattern = try request.waitForPattern.map { try NSRegularExpression(pattern: $0, options: .anchorsMatchLines) }
        if tracker.isRunInFlight, !request.allowBusy {
            throw TerminalSessionError.sessionBusy(name: sessionName, process: foreground()?.processName)
        }
        tracker.beginRun()
        defer { tracker.endRun() }

        try await waitForFirstPrompt()
        guard status().isActive else {
            throw TerminalSessionError.sessionNotRunning(sessionName)
        }
        if TerminalActivity.marksAreStale(tracker.snapshot, foreground: foreground()) {
            tracker.forgetMarks()
        }
        let activity = TerminalActivity(tracker: tracker, foreground: foreground(), countsRunInFlight: false)
        let wasBusy = activity.busy == true
        if wasBusy, !request.allowBusy {
            throw TerminalSessionError.sessionBusy(name: sessionName, process: activity.foregroundProcess)
        }

        let before = tracker.snapshot
        let startSeq = buffer.latestSeq
        write(Data((request.command + "\r").utf8))

        let deadline = Date().addingTimeInterval(min(max(request.timeoutSeconds, 0.5), 60))
        let idleWait = Double(max(request.idleWaitMilliseconds, 150)) / 1000
        // The shell runs the lines of a command one by one, each with its own marks.
        let settleWait = request.command.contains(where: \.isNewline) ? 0.35 : 0.1
        var searchedSeq = startSeq
        var matched = false
        var timedOut = false
        var progress = Progress.running
        var programSeenAt = Date.distantPast

        while true {
            try await Task.sleep(nanoseconds: Self.pollInterval)
            guard status().isActive else {
                progress = .unknown
                break
            }
            if foreground()?.isShell == false {
                programSeenAt = Date()
            }
            let latestSeq = buffer.latestSeq
            if let pattern, latestSeq != searchedSeq {
                searchedSeq = latestSeq
                matched = await Self.outputMatches(
                    pattern, in: buffer, after: startSeq, command: request.command,
                    shellMarksCommandStart: before.startedCount > 0, deadline: deadline
                )
            }
            progress = self.progress(
                since: before, wasBusy: wasBusy, sawOutput: latestSeq > startSeq, programSeenAt: programSeenAt,
                idleWait: idleWait, settleWait: settleWait
            )
            if matched || progress == .finished {
                break
            }
            if Date() >= deadline {
                timedOut = true
                break
            }
            if progress == .unknown, pattern == nil {
                break
            }
        }

        let delta = buffer.read(sinceSeq: startSeq, stripANSI: true)
        let marks = tracker.snapshot
        let completed: Bool? = switch progress {
        case .finished: true
        case .running: false
        case .settling, .unknown: timedOut ? false : nil
        }
        let status = status()
        return CommandRunResult(
            output: delta.text,
            screenTail: request.includeScreenTail ? screenTail() : nil,
            nextSeq: delta.nextSeq,
            timedOut: timedOut,
            status: status,
            disconnected: status.isDisconnected,
            exitCode: status.exitCode,
            completed: completed,
            commandExitCode: completed == true && marks.finishedCount > before.finishedCount ? marks.lastExitCode : nil,
            waitForMatched: pattern == nil ? nil : matched,
            truncated: buffer.hasDroppedOutput(after: startSeq)
        )
    }

    private enum Progress {
        case finished
        case running
        /// Nothing tells whether the command ended, and its output has not paused yet.
        case settling
        /// Nothing tells whether the command ended, and its output paused.
        case unknown
    }

    private func progress(
        since before: ShellActivityTracker.Snapshot,
        wasBusy: Bool,
        sawOutput: Bool,
        programSeenAt: Date,
        idleWait: TimeInterval,
        settleWait: TimeInterval
    ) -> Progress {
        let marks = tracker.snapshot
        let foreground = foreground()
        let idle = sawOutput ? Date().timeIntervalSince(buffer.lastActivityDate) : 0

        if marks.state != .unknown {
            let finished = marks.finishedCount - before.finishedCount
            // A command typed while another one ran ends after that one.
            let isOurs = !wasBusy || marks.startedCount > before.startedCount || (marks.startedCount == 0 && finished > 1)
            // Without start marks, the next line of a command shows only as the program it runs.
            let runsNextLine = marks.startedCount == 0 && foreground?.isShell == false
            if finished > 0, isOurs, !runsNextLine, marks.state == .atPrompt, Date().timeIntervalSince(marks.lastMarkAt) >= settleWait {
                return .finished
            }
        }
        if wasBusy {
            return idle >= idleWait ? .unknown : .settling
        }
        if marks.state != .unknown {
            let sawMark = marks.startedCount > before.startedCount || marks.finishedCount > before.finishedCount
            // Without start marks, a program that runs sends none until it ends.
            let mayBeRunning = marks.startedCount == 0 && foreground?.isShell != true
            return !sawMark && !mayBeRunning && idle >= Self.missingMarkWait ? .unknown : .running
        }
        if let foreground {
            // After a program that printed nothing for a while, the shell still has to print or start what comes next.
            let quiet = min(idle, Date().timeIntervalSince(programSeenAt))
            return foreground.isShell && quiet >= idleWait ? .finished : .running
        }
        return idle >= idleWait ? .unknown : .settling
    }

    /// A command typed before a shell's first prompt is shown twice and can be read by a program its startup files
    /// run, so a new local session gets a moment to start.
    private func waitForFirstPrompt() async throws {
        while !isSSH, status().isActive, tracker.isStartingUp,
              tracker.isFirstPromptMissing || foreground()?.isShell != true
        {
            try await Task.sleep(nanoseconds: Self.pollInterval)
        }
    }

    /// Searches off the main actor, and gives up at `deadline`, since a pattern can take very long to fail.
    private nonisolated static func outputMatches(
        _ pattern: NSRegularExpression,
        in buffer: OutputRingBuffer,
        after startSeq: UInt64,
        command: String,
        shellMarksCommandStart: Bool,
        deadline: Date
    ) async -> Bool {
        await Task.detached {
            let raw = buffer.read(sinceSeq: startSeq, stripANSI: false).text
            let text: String
            if let start = raw.range(of: "\u{1B}]133;C") {
                text = ANSIStripper.strip("\u{1B}]133;C" + raw[start.upperBound...])
            } else if buffer.hasDroppedOutput(after: startSeq) {
                text = ANSIStripper.strip(raw)
            } else if shellMarksCommandStart {
                return false
            } else {
                text = withoutEcho(of: command, in: ANSIStripper.strip(raw))
            }
            var found = false
            pattern.enumerateMatches(
                in: text, options: .reportProgress, range: NSRange(text.startIndex..., in: text)
            ) { match, _, stop in
                found = match != nil
                if found || Date() >= deadline {
                    stop.pointee = true
                }
            }
            return found
        }.value
    }

    /// The output after the lines on which the terminal shows the typed command.
    nonisolated static func withoutEcho(of command: String, in text: String) -> String {
        let echoedLines = command.split(omittingEmptySubsequences: false, whereSeparator: \.isNewline).count
        return text.split(separator: "\n", omittingEmptySubsequences: false).dropFirst(echoedLines).joined(separator: "\n")
    }
}
