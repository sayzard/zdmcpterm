import Foundation

/// What a session's shell last reported about itself with OSC 133 marks.
public enum ShellPromptState: Sendable, Equatable {
    /// The shell has sent no marks: it has no shell integration, or has not shown its first prompt yet.
    case unknown
    case atPrompt
    case running
}

/// Follows the OSC 133 marks (`ESC ] 133 ; A|C|D BEL`) in a session's output: `A` starts a prompt, `C` starts a
/// command's output, and `D;code` ends a command. `ShellIntegration` makes local shells send them, and a remote
/// shell that sends them itself (such as fish 4) works over SSH the same way.
///
/// The session's read thread feeds it and the main actor reads it, so it is locked.
public final class ShellActivityTracker: @unchecked Sendable {
    public struct Snapshot: Sendable, Equatable {
        public var state: ShellPromptState = .unknown
        /// Commands whose start was marked. Some shells (bash before 4.4) mark only the end.
        public var startedCount = 0
        public var finishedCount = 0
        public var lastExitCode: Int32?
        public var lastMarkAt: Date = .distantPast
    }

    /// How long a shell with integration may take to show its first prompt before it counts as not having any.
    static let startupGrace: TimeInterval = 5

    private let lock = NSLock()
    private var scanner = OSC133Scanner()
    private var current = Snapshot()
    private var marksExpected = false
    private var beganAt: Date = .distantPast
    private var printedSomething = false
    private var runsInFlight = 0

    public init() {}

    /// Forgets everything for a newly started program. `expectsMarks` says `ShellIntegration` set the shell up.
    public func begin(expectsMarks: Bool) {
        lock.lock()
        defer { lock.unlock() }
        scanner = OSC133Scanner()
        current = Snapshot()
        marksExpected = expectsMarks
        beganAt = Date()
        printedSomething = false
    }

    public func consume(_ data: Data) {
        lock.lock()
        defer { lock.unlock() }
        printedSomething = true
        scanner.scan(data) { mark in
            switch mark {
            case .promptStart:
                current.state = .atPrompt
            case .commandStart:
                current.state = .running
                current.startedCount += 1
            case .commandEnd(let exitCode):
                // A shell's first prompt also reports an end, before any command.
                guard current.state != .unknown else { return }
                current.state = .atPrompt
                current.finishedCount += 1
                current.lastExitCode = exitCode
            }
            current.lastMarkAt = Date()
        }
    }

    public var snapshot: Snapshot {
        lock.lock()
        defer { lock.unlock() }
        return current
    }

    /// Whether the shell has just started and may not have shown its first prompt yet.
    var isStartingUp: Bool {
        lock.lock()
        defer { lock.unlock() }
        let grace = marksExpected ? Self.startupGrace : 1
        return current.state == .unknown && Date().timeIntervalSince(beganAt) < grace
    }

    /// The shell's marks stopped meaning anything, as after `exec zsh` replaced it with one without integration.
    func forgetMarks() {
        lock.lock()
        defer { lock.unlock() }
        current = Snapshot()
        marksExpected = false
    }

    /// Whether a shell that is starting up has certainly not shown its first prompt.
    var isFirstPromptMissing: Bool {
        lock.lock()
        defer { lock.unlock() }
        return marksExpected ? current.state == .unknown : !printedSomething
    }

    var isRunInFlight: Bool {
        lock.lock()
        defer { lock.unlock() }
        return runsInFlight > 0
    }

    func beginRun() {
        lock.lock()
        runsInFlight += 1
        lock.unlock()
    }

    func endRun() {
        lock.lock()
        runsInFlight -= 1
        lock.unlock()
    }
}

/// Picks OSC 133 marks out of a byte stream; a mark can be split across reads.
struct OSC133Scanner {
    enum Mark: Equatable {
        case promptStart
        case commandStart
        case commandEnd(exitCode: Int32?)
    }

    private enum State {
        case ground
        case escape
        case osc
        case oscEscape
    }

    /// Longest mark kept; other OSC sequences (titles, clipboard, images) are skipped without storing them.
    private static let maximumPayloadLength = 256
    private static let prefix = Array("133;".utf8)

    private var state: State = .ground
    private var payload: [UInt8] = []
    private var isCandidate = false

    mutating func scan(_ data: Data, onMark: (Mark) -> Void) {
        data.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            var index = 0
            while index < raw.count {
                if case .ground = state {
                    guard let base = raw.baseAddress,
                          let found = memchr(base + index, 0x1B, raw.count - index)
                    else { return }
                    index = UnsafeRawPointer(found) - base + 1
                    state = .escape
                    continue
                }
                let byte = raw[index]
                index += 1
                switch state {
                case .ground:
                    break
                case .escape:
                    beginSequence(byte)
                case .osc:
                    if byte == 0x07 {
                        finish(onMark)
                    } else if byte == 0x1B {
                        state = .oscEscape
                    } else {
                        append(byte)
                    }
                case .oscEscape:
                    if byte == 0x5C { // ESC \ ends the sequence
                        finish(onMark)
                    } else { // another sequence cut this one off
                        beginSequence(byte)
                    }
                }
            }
        }
    }

    private mutating func beginSequence(_ byte: UInt8) {
        switch byte {
        case 0x5D: // ]
            state = .osc
            payload.removeAll(keepingCapacity: true)
            isCandidate = true
        case 0x1B:
            state = .escape
        default:
            state = .ground
        }
    }

    private mutating func append(_ byte: UInt8) {
        guard isCandidate else { return }
        let position = payload.count
        if position >= Self.maximumPayloadLength || (position < Self.prefix.count && Self.prefix[position] != byte) {
            isCandidate = false
            return
        }
        payload.append(byte)
    }

    private mutating func finish(_ onMark: (Mark) -> Void) {
        state = .ground
        guard isCandidate, payload.count > Self.prefix.count else { return }
        let fields = String(decoding: payload[Self.prefix.count...], as: UTF8.self)
            .split(separator: ";", omittingEmptySubsequences: false)
        switch fields.first {
        case "A": onMark(.promptStart)
        case "C": onMark(.commandStart)
        case "D": onMark(.commandEnd(exitCode: fields.count > 1 ? Int32(fields[1]) : nil))
        default: break
        }
    }
}

/// Who a local session's terminal is listening to right now.
public struct ShellForeground: Sendable, Equatable {
    /// The shell itself is in the foreground, not a program it started.
    public let isShell: Bool
    /// Name of the program in the foreground; nil for the shell.
    public let processName: String?
    /// The terminal hands over each key instead of whole lines, as while a shell edits its command line.
    public let readsKeys: Bool

    public init(isShell: Bool, processName: String?, readsKeys: Bool) {
        self.isShell = isShell
        self.processName = processName
        self.readsKeys = readsKeys
    }
}

/// Whether a session can take a new command.
public struct TerminalActivity: Sendable, Equatable {
    /// Nil when it cannot be known, as for an SSH session whose remote shell sends no OSC 133 marks.
    public let busy: Bool?
    /// The program running in a local session, when one is.
    public let foregroundProcess: String?

    public static let unknown = TerminalActivity(busy: nil, foregroundProcess: nil)

    public init(busy: Bool?, foregroundProcess: String?) {
        self.busy = busy
        self.foregroundProcess = foregroundProcess
    }

    /// - Parameters:
    ///   - foreground: Nil for an SSH session, where only the remote shell's marks tell.
    ///   - countsRunInFlight: Whether a `run_command` call that is still waiting makes the session busy.
    public init(tracker: ShellActivityTracker, foreground: ShellForeground?, countsRunInFlight: Bool = true) {
        let programName = foreground.flatMap { $0.isShell ? nil : $0.processName }
        let marks = tracker.snapshot
        let busy: Bool?
        if countsRunInFlight, tracker.isRunInFlight {
            busy = true
        } else {
            switch marks.state {
            case .running:
                busy = !Self.marksAreStale(marks, foreground: foreground)
            case .atPrompt where marks.startedCount == 0:
                // This shell does not mark a command's start, so a program it runs shows only as the foreground process.
                busy = foreground.map { !$0.isShell } ?? false
            case .atPrompt:
                busy = false
            case .unknown:
                // While a shell starts, its startup files run programs in the foreground.
                busy = tracker.isStartingUp ? nil : foreground.map { !$0.isShell }
            }
        }
        self.init(busy: busy, foregroundProcess: busy == true ? programName : nil)
    }

    /// The last mark says a command runs, yet the shell is editing a command line: it was replaced (`exec zsh`) by
    /// one without integration.
    static func marksAreStale(_ marks: ShellActivityTracker.Snapshot, foreground: ShellForeground?) -> Bool {
        guard marks.state == .running, let foreground else { return false }
        return foreground.isShell && foreground.readsKeys
            && Date().timeIntervalSince(marks.lastMarkAt) > 0.5
    }
}
