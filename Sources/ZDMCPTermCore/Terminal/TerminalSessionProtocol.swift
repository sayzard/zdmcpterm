import Foundation

public struct TerminalScreenSnapshot: Sendable, Equatable {
    public let text: String
    public let cols: Int
    public let rows: Int
    public let status: TerminalSessionStatus
    public let nextSeq: UInt64

    public init(
        text: String,
        cols: Int,
        rows: Int,
        status: TerminalSessionStatus,
        nextSeq: UInt64
    ) {
        self.text = text
        self.cols = cols
        self.rows = rows
        self.status = status
        self.nextSeq = nextSeq
    }
}

public struct CommandRunResult: Sendable, Equatable {
    public let output: String
    /// The last lines of the screen, when the request asked for them.
    public let screenTail: String?
    public let nextSeq: UInt64
    public let timedOut: Bool
    public let status: TerminalSessionStatus
    public let disconnected: Bool
    /// Exit code of the session's program after a disconnect, not of the command.
    public let exitCode: Int32?
    /// Whether the command ended; nil when nothing tells, as over SSH to a shell without OSC 133 marks.
    public let completed: Bool?
    /// The command's own exit code, when the shell reported it.
    public let commandExitCode: Int32?
    /// Whether the output matched the request's pattern; nil without one.
    public let waitForMatched: Bool?
    /// The command printed more than the output buffer holds, so `output` lacks its start.
    public let truncated: Bool

    public init(
        output: String,
        screenTail: String?,
        nextSeq: UInt64,
        timedOut: Bool,
        status: TerminalSessionStatus = .running,
        disconnected: Bool = false,
        exitCode: Int32? = nil,
        completed: Bool? = nil,
        commandExitCode: Int32? = nil,
        waitForMatched: Bool? = nil,
        truncated: Bool = false
    ) {
        self.output = output
        self.screenTail = screenTail
        self.nextSeq = nextSeq
        self.timedOut = timedOut
        self.status = status
        self.disconnected = disconnected
        self.exitCode = exitCode
        self.completed = completed
        self.commandExitCode = commandExitCode
        self.waitForMatched = waitForMatched
        self.truncated = truncated
    }
}

public struct SessionReconnectResult: Sendable, Equatable {
    public let sessionId: UUID
    public let profileId: UUID
    public let sessionIndex: Int
    public let reconnected: Bool
    public let connected: Bool
    public let alreadyConnected: Bool
    public let status: TerminalSessionStatus
    public let attempts: Int
    public let elapsedSeconds: Double
    public let output: String
    public let screenTail: String
    public let nextSeq: UInt64
    public let timedOut: Bool
    public let requiresInteraction: Bool
    public let interactionPrompt: SSHInteractivePromptKind?
    public let fatalError: SSHFatalErrorKind?
    public let message: String?

    public init(
        sessionId: UUID,
        profileId: UUID,
        sessionIndex: Int,
        reconnected: Bool,
        connected: Bool,
        alreadyConnected: Bool = false,
        status: TerminalSessionStatus,
        attempts: Int,
        elapsedSeconds: Double,
        output: String,
        screenTail: String,
        nextSeq: UInt64,
        timedOut: Bool = false,
        requiresInteraction: Bool = false,
        interactionPrompt: SSHInteractivePromptKind? = nil,
        fatalError: SSHFatalErrorKind? = nil,
        message: String? = nil
    ) {
        self.sessionId = sessionId
        self.profileId = profileId
        self.sessionIndex = sessionIndex
        self.reconnected = reconnected
        self.connected = connected
        self.alreadyConnected = alreadyConnected
        self.status = status
        self.attempts = attempts
        self.elapsedSeconds = elapsedSeconds
        self.output = output
        self.screenTail = screenTail
        self.nextSeq = nextSeq
        self.timedOut = timedOut
        self.requiresInteraction = requiresInteraction
        self.interactionPrompt = interactionPrompt
        self.fatalError = fatalError
        self.message = message
    }
}

public struct TerminalRuntimeInfo: Sendable, Equatable {
    public let profileId: UUID
    public let status: TerminalSessionStatus
    public let cols: Int
    public let rows: Int
    public let isOpenInTab: Bool

    public init(
        profileId: UUID,
        status: TerminalSessionStatus,
        cols: Int,
        rows: Int,
        isOpenInTab: Bool
    ) {
        self.profileId = profileId
        self.status = status
        self.cols = cols
        self.rows = rows
        self.isOpenInTab = isOpenInTab
    }
}

/// Represents one live terminal/split-pane session (1:N under a saved `TerminalProfile`).
public struct LiveSessionSummary: Sendable, Equatable, Identifiable {
    public let id: UUID              // Unique session_id
    public let profileId: UUID       // Saved profile ID
    public let sessionIndex: Int     // 1, 2, 3...
    public let status: TerminalSessionStatus
    public let cols: Int
    public let rows: Int
    public let isOpenInTab: Bool
    /// Title the user gave this session's tab, or `nil` when the default title is used.
    public let customTitle: String?

    public var shortId: String {
        String(id.uuidString.prefix(8)).lowercased()
    }

    public init(
        id: UUID,
        profileId: UUID,
        sessionIndex: Int,
        status: TerminalSessionStatus,
        cols: Int,
        rows: Int,
        isOpenInTab: Bool,
        customTitle: String? = nil
    ) {
        self.id = id
        self.profileId = profileId
        self.sessionIndex = sessionIndex
        self.status = status
        self.cols = cols
        self.rows = rows
        self.isOpenInTab = isOpenInTab
        self.customTitle = customTitle
    }

    /// Title shown for this session in the tab bar: the custom title, or the default title.
    public func title(profileName: String) -> String {
        customTitle ?? Self.defaultTitle(profileName: profileName, sessionIndex: sessionIndex)
    }
}

extension LiveSessionSummary {
    public static let maxCustomTitleLength = 64

    /// Default session title: the profile name, with `#index` for the second and later sessions.
    public static func defaultTitle(profileName: String, sessionIndex: Int) -> String {
        sessionIndex > 1 ? "\(profileName) #\(sessionIndex)" : profileName
    }

    /// Cleans up a title entered by the user. Control characters become spaces, surrounding
    /// whitespace is trimmed, and the result is capped at `maxCustomTitleLength` characters.
    /// Returns `nil` (use the default title) for blank input or input equal to `defaultTitle`.
    public static func normalizedCustomTitle(_ rawTitle: String?, defaultTitle: String) -> String? {
        guard let rawTitle else { return nil }
        let printable = String(String.UnicodeScalarView(rawTitle.unicodeScalars.map {
            CharacterSet.controlCharacters.contains($0) ? " " : $0
        }))
        let trimmed = String(printable.trimmingCharacters(in: .whitespacesAndNewlines).prefix(maxCustomTitleLength))
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed != defaultTitle else { return nil }
        return trimmed
    }
}

public enum TerminalControlKey {
    public static func encode(_ keyName: String) -> Data? {
        let normalized = keyName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        switch normalized {
        case "enter", "return", "cr": return Data([0x0D])
        case "lf", "newline": return Data([0x0A])
        case "tab": return Data([0x09])
        case "escape", "esc": return Data([0x1B])
        case "backspace", "bs": return Data([0x7F])
        case "delete", "del": return Data("\u{1B}[3~".utf8)
        case "space": return Data([0x20])
        case "up": return Data("\u{1B}[A".utf8)
        case "down": return Data("\u{1B}[B".utf8)
        case "right": return Data("\u{1B}[C".utf8)
        case "left": return Data("\u{1B}[D".utf8)
        case "home": return Data("\u{1B}[H".utf8)
        case "end": return Data("\u{1B}[F".utf8)
        case "pageup", "pgup": return Data("\u{1B}[5~".utf8)
        case "pagedown", "pgdn": return Data("\u{1B}[6~".utf8)
        default:
            if normalized.hasPrefix("ctrl+"), normalized.count == 6, let ch = normalized.last,
               let ascii = ch.asciiValue, ascii >= 0x61 && ascii <= 0x7A {
                return Data([ascii - 0x60])
            }
            if normalized.hasPrefix("c-"), normalized.count == 3, let ch = normalized.last,
               let ascii = ch.asciiValue, ascii >= 0x61 && ascii <= 0x7A {
                return Data([ascii - 0x60])
            }
            return nil
        }
    }
}

@MainActor
public protocol TerminalSessionManaging: AnyObject {
    func runtimeInfo(for profileId: UUID) -> TerminalRuntimeInfo
    func liveSessions(for profileId: UUID) -> [LiveSessionSummary]
    func allLiveSessions() -> [LiveSessionSummary]
    func liveSession(bySessionId sessionId: UUID) -> LiveSessionSummary?

    @discardableResult
    func openSession(for profile: TerminalProfile, focusTab: Bool, forceNew: Bool) throws -> UUID
    func reconnectSession(
        sessionId: UUID?,
        profile: TerminalProfile,
        focusTab: Bool,
        force: Bool,
        waitUntilConnected: Bool,
        initialDelaySeconds: Double,
        timeoutSeconds: Double,
        retryIntervalSeconds: Double
    ) async throws -> SessionReconnectResult
    func closeSession(bySessionId sessionId: UUID)
    func closeSessions(for profileId: UUID)

    func sendInput(toSessionId sessionId: UUID, data: Data) throws
    func runCommand(onSessionId sessionId: UUID, request: CommandRunRequest) async throws -> CommandRunResult
    /// Whether a session can take a new command, and what it runs if not.
    func activity(forSessionId sessionId: UUID) -> TerminalActivity
    func readScreen(forSessionId sessionId: UUID, maxLines: Int, includeANSI: Bool) throws -> TerminalScreenSnapshot
    func readOutput(forSessionId sessionId: UUID, sinceSeq: UInt64, stripANSI: Bool) throws -> OutputReadResult

    /// The session whose pane has keyboard focus in the selected tab, or `nil` when no session is focused.
    var focusedSessionId: UUID? { get }
    /// The current working directory of the process that the session started, such as the user's shell.
    /// It follows `cd`. For SSH sessions this is the local `ssh` process, so callers use it only for local sessions.
    func workingDirectory(forSessionId sessionId: UUID) -> String?
}

extension TerminalSessionManaging {
    public var focusedSessionId: UUID? { nil }
    public func workingDirectory(forSessionId sessionId: UUID) -> String? { nil }
}

public enum TerminalSessionError: LocalizedError, Sendable {
    case sessionNotRunning(String)
    case sessionDisconnected(name: String, exitCode: Int32?)
    case sessionBusy(name: String, process: String?)
    case invalidControlKey(String)
    case failedToStart(String)

    public var errorDescription: String? {
        switch self {
        case .sessionNotRunning(let name):
            return L10n.tr("err.session.not_running", name)
        case .sessionDisconnected(let name, let exitCode):
            let codeText = exitCode.map { " (exit code \($0))" } ?? ""
            return L10n.tr("err.session.disconnected", name, codeText)
        case .sessionBusy(let name, let process):
            return L10n.tr("err.session.busy", name, process.map { " ('\($0)')" } ?? "")
        case .invalidControlKey(let key):
            return L10n.tr("err.session.invalid_key", key)
        case .failedToStart(let reason):
            return L10n.tr("err.session.failed_to_start", reason)
        }
    }
}

/// Thread-safe cancellation token used to ignore stale PTY callbacks after restart/stop.
public final class ProcessLifecycleToken: @unchecked Sendable {
    private let lock = NSLock()
    private var cancelled = false

    public init() {}

    public var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return cancelled
    }

    public func cancel() {
        lock.lock()
        cancelled = true
        lock.unlock()
    }
}

/// Headless 1:N POSIX PTY session manager used by automated integration tests and non-GUI harnesses.
@MainActor
public final class HeadlessPTYSessionManager: TerminalSessionManaging {
    private final class LiveSession {
        let sessionId: UUID
        let profileId: UUID
        let sessionIndex: Int
        var profileName: String
        var customTitle: String?
        let buffer = OutputRingBuffer()
        let shellActivity = ShellActivityTracker()
        var isSSH = false
        var process: POSIXPTYProcess?
        /// Nil for an SSH session, whose foreground process is always the local `ssh`.
        var foreground: ShellForeground? { isSSH ? nil : process?.foreground }
        var lifecycleToken: ProcessLifecycleToken?
        var status: TerminalSessionStatus = .idle
        var cols: Int = 120
        var rows: Int = 36

        init(sessionId: UUID = UUID(), profileId: UUID, profileName: String, sessionIndex: Int) {
            self.sessionId = sessionId
            self.profileId = profileId
            self.profileName = profileName
            self.sessionIndex = sessionIndex
        }

        func summary() -> LiveSessionSummary {
            LiveSessionSummary(
                id: sessionId,
                profileId: profileId,
                sessionIndex: sessionIndex,
                status: status,
                cols: cols,
                rows: rows,
                isOpenInTab: status.isActive || status.isDisconnected,
                customTitle: customTitle
            )
        }
    }

    private var sessionsById: [UUID: LiveSession] = [:]

    /// Headless sessions have no UI, so a caller (such as a test) says which session is focused.
    public var focusedSessionId: UUID?

    public init() {}

    public func workingDirectory(forSessionId sessionId: UUID) -> String? {
        guard let pid = sessionsById[sessionId]?.process?.processIdentifier else { return nil }
        return ProcessWorkingDirectory.path(of: pid)
    }

    /// Sets the tab title of a session, the same way the app does when the user renames a tab.
    /// Blank input or the default title clears the custom title.
    public func setCustomTitle(_ title: String?, forSessionId sessionId: UUID) {
        guard let session = sessionsById[sessionId] else { return }
        session.customTitle = LiveSessionSummary.normalizedCustomTitle(
            title,
            defaultTitle: LiveSessionSummary.defaultTitle(profileName: session.profileName, sessionIndex: session.sessionIndex)
        )
    }

    public func liveSessions(for profileId: UUID) -> [LiveSessionSummary] {
        sessionsById.values
            .filter { $0.profileId == profileId }
            .sorted { $0.sessionIndex < $1.sessionIndex }
            .map { $0.summary() }
    }

    public func allLiveSessions() -> [LiveSessionSummary] {
        sessionsById.values
            .sorted { ($0.profileId.uuidString, $0.sessionIndex) < ($1.profileId.uuidString, $1.sessionIndex) }
            .map { $0.summary() }
    }

    public func liveSession(bySessionId sessionId: UUID) -> LiveSessionSummary? {
        sessionsById[sessionId]?.summary()
    }

    public func runtimeInfo(for profileId: UUID) -> TerminalRuntimeInfo {
        let matching = liveSessions(for: profileId)
        guard let primary = matching.first(where: { $0.status.isActive }) ?? matching.last else {
            return TerminalRuntimeInfo(profileId: profileId, status: .idle, cols: 120, rows: 36, isOpenInTab: false)
        }
        return TerminalRuntimeInfo(
            profileId: profileId,
            status: primary.status,
            cols: primary.cols,
            rows: primary.rows,
            isOpenInTab: matching.contains { $0.isOpenInTab }
        )
    }

    private func startPTY(in session: LiveSession, profile: TerminalProfile) throws {
        session.lifecycleToken?.cancel()
        session.process?.terminate()
        session.process = nil

        let token = ProcessLifecycleToken()
        session.lifecycleToken = token
        let buffer = session.buffer
        let shellActivity = session.shellActivity
        let sessionId = session.sessionId
        let isSSH = profile.kind == .ssh
        session.status = isSSH ? .connecting : .running
        session.isSSH = isSSH

        let pty = POSIXPTYProcess(
            label: "\(profile.uniqueName)-\(session.sessionIndex)",
            onData: { [weak self] data in
                guard !token.isCancelled else { return }
                shellActivity.consume(data)
                buffer.append(data)
                let established = !isSSH || SSHConnectionStateDetector.hasEstablishedSession(in: data)
                Task { @MainActor [weak self] in
                    guard !token.isCancelled, let live = self?.sessionsById[sessionId] else { return }
                    if live.status == .connecting && established {
                        live.status = .running
                    }
                }
            },
            onExit: { [weak self] exitCode, _ in
                guard !token.isCancelled else { return }
                Task { @MainActor [weak self] in
                    guard !token.isCancelled else { return }
                    self?.sessionsById[sessionId]?.status = .disconnected(exitCode: exitCode)
                }
            }
        )
        let spec = SSHCommandBuilder.buildLaunchSpec(for: profile)
        let integratedSpec = isSSH ? nil : ShellIntegration.applied(to: spec)
        shellActivity.begin(expectsMarks: integratedSpec != nil)
        try pty.start(spec: integratedSpec ?? spec, cols: UInt16(session.cols), rows: UInt16(session.rows))
        session.process = pty

        if let startup = profile.startupCommand, !startup.isEmpty {
            pty.write(Data((startup + "\r").utf8))
        }
    }

    @discardableResult
    public func openSession(for profile: TerminalProfile, focusTab: Bool, forceNew: Bool = false) throws -> UUID {
        if !forceNew {
            let matching = sessionsById.values
                .filter { $0.profileId == profile.id }
                .sorted(by: { $0.sessionIndex < $1.sessionIndex })
            if let existing = matching.first(where: { $0.status.isActive }) ?? matching.first {
                if !existing.status.isActive {
                    try startPTY(in: existing, profile: profile)
                }
                return existing.sessionId
            }
        }

        let usedIndices = Set(sessionsById.values.filter { $0.profileId == profile.id }.map(\.sessionIndex))
        var nextIndex = 1
        while usedIndices.contains(nextIndex) { nextIndex += 1 }

        let sessionId = UUID()
        let session = LiveSession(sessionId: sessionId, profileId: profile.id, profileName: profile.uniqueName, sessionIndex: nextIndex)
        sessionsById[sessionId] = session
        do {
            try startPTY(in: session, profile: profile)
            return sessionId
        } catch {
            sessionsById.removeValue(forKey: sessionId)
            throw error
        }
    }

    public func reconnectSession(
        sessionId: UUID?,
        profile: TerminalProfile,
        focusTab: Bool,
        force: Bool,
        waitUntilConnected: Bool,
        initialDelaySeconds: Double,
        timeoutSeconds: Double,
        retryIntervalSeconds: Double
    ) async throws -> SessionReconnectResult {
        let startTime = Date()
        let targetSession: LiveSession
        if let sid = sessionId, let existing = sessionsById[sid] {
            targetSession = existing
        } else if let existing = sessionsById.values
            .filter({ $0.profileId == profile.id })
            .sorted(by: { $0.sessionIndex < $1.sessionIndex })
            .first(where: { $0.status.isDisconnected }) ?? sessionsById.values
            .filter({ $0.profileId == profile.id })
            .sorted(by: { $0.sessionIndex < $1.sessionIndex })
            .first
        {
            targetSession = existing
        } else {
            let newId = try openSession(for: profile, focusTab: focusTab, forceNew: true)
            targetSession = sessionsById[newId]!
            if !waitUntilConnected || targetSession.status == .running {
                let tail = targetSession.buffer.tailLines(40, stripANSI: true)
                return SessionReconnectResult(
                    sessionId: targetSession.sessionId,
                    profileId: profile.id,
                    sessionIndex: targetSession.sessionIndex,
                    reconnected: true,
                    connected: targetSession.status == .running,
                    status: targetSession.status,
                    attempts: 1,
                    elapsedSeconds: Date().timeIntervalSince(startTime),
                    output: tail,
                    screenTail: tail,
                    nextSeq: targetSession.buffer.latestSeq
                )
            }
        }

        if !force && targetSession.status == .running {
            let tail = targetSession.buffer.tailLines(40, stripANSI: true)
            return SessionReconnectResult(
                sessionId: targetSession.sessionId,
                profileId: profile.id,
                sessionIndex: targetSession.sessionIndex,
                reconnected: false,
                connected: true,
                alreadyConnected: true,
                status: targetSession.status,
                attempts: 0,
                elapsedSeconds: 0,
                output: "",
                screenTail: tail,
                nextSeq: targetSession.buffer.latestSeq,
                message: L10n.tr("reconnect.already_connected")
            )
        }

        let clampedInitialDelay = min(max(initialDelaySeconds, 0), 60)
        if clampedInitialDelay > 0 {
            try await Task.sleep(nanoseconds: UInt64(clampedInitialDelay * 1_000_000_000))
        }

        let clampedTimeout = min(max(timeoutSeconds, 2), 600)
        let clampedInterval = min(max(retryIntervalSeconds, 0.5), 30)
        let deadline = Date().addingTimeInterval(clampedTimeout)
        let overallStartSeq = targetSession.buffer.latestSeq
        var attempts = 0

        while true {
            attempts += 1
            let attemptStartSeq = targetSession.buffer.latestSeq
            try startPTY(in: targetSession, profile: profile)

            if !waitUntilConnected {
                let delta = targetSession.buffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                let tail = targetSession.buffer.tailLines(40, stripANSI: true)
                return SessionReconnectResult(
                    sessionId: targetSession.sessionId,
                    profileId: profile.id,
                    sessionIndex: targetSession.sessionIndex,
                    reconnected: true,
                    connected: targetSession.status == .running,
                    status: targetSession.status,
                    attempts: attempts,
                    elapsedSeconds: Date().timeIntervalSince(startTime),
                    output: delta.text,
                    screenTail: tail,
                    nextSeq: delta.nextSeq,
                    message: L10n.tr("reconnect.started")
                )
            }

            while Date() < deadline {
                if targetSession.status == .running {
                    // Brief settle so initial prompt/banner arrives cleanly
                    try await Task.sleep(nanoseconds: 150_000_000)
                    let delta = targetSession.buffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                    let tail = targetSession.buffer.tailLines(40, stripANSI: true)
                    return SessionReconnectResult(
                        sessionId: targetSession.sessionId,
                        profileId: profile.id,
                        sessionIndex: targetSession.sessionIndex,
                        reconnected: true,
                        connected: true,
                        status: targetSession.status,
                        attempts: attempts,
                        elapsedSeconds: Date().timeIntervalSince(startTime),
                        output: delta.text,
                        screenTail: tail,
                        nextSeq: delta.nextSeq,
                        message: L10n.tr("reconnect.succeeded")
                    )
                }

                let attemptOutput = targetSession.buffer.read(sinceSeq: attemptStartSeq, stripANSI: true).text
                if targetSession.status == .connecting,
                   let prompt = SSHConnectionStateDetector.detectInteractivePrompt(inStrippedText: attemptOutput),
                   Date().timeIntervalSince(targetSession.buffer.lastActivityDate) >= 0.4
                {
                    let delta = targetSession.buffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                    let tail = targetSession.buffer.tailLines(40, stripANSI: true)
                    return SessionReconnectResult(
                        sessionId: targetSession.sessionId,
                        profileId: profile.id,
                        sessionIndex: targetSession.sessionIndex,
                        reconnected: false,
                        connected: false,
                        status: targetSession.status,
                        attempts: attempts,
                        elapsedSeconds: Date().timeIntervalSince(startTime),
                        output: delta.text,
                        screenTail: tail,
                        nextSeq: delta.nextSeq,
                        requiresInteraction: true,
                        interactionPrompt: prompt,
                        message: L10n.tr("reconnect.awaiting_prompt", prompt.rawValue)
                    )
                }

                if !targetSession.status.isActive {
                    if let fatal = SSHConnectionStateDetector.detectFatalError(inStrippedText: attemptOutput) {
                        let delta = targetSession.buffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                        let tail = targetSession.buffer.tailLines(40, stripANSI: true)
                        return SessionReconnectResult(
                            sessionId: targetSession.sessionId,
                            profileId: profile.id,
                            sessionIndex: targetSession.sessionIndex,
                            reconnected: false,
                            connected: false,
                            status: targetSession.status,
                            attempts: attempts,
                            elapsedSeconds: Date().timeIntervalSince(startTime),
                            output: delta.text,
                            screenTail: tail,
                            nextSeq: delta.nextSeq,
                            fatalError: fatal,
                            message: L10n.tr("reconnect.fatal_error", fatal.rawValue)
                        )
                    }
                    break
                }

                try await Task.sleep(nanoseconds: 100_000_000)
            }

            if Date() >= deadline {
                let delta = targetSession.buffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                let tail = targetSession.buffer.tailLines(40, stripANSI: true)
                return SessionReconnectResult(
                    sessionId: targetSession.sessionId,
                    profileId: profile.id,
                    sessionIndex: targetSession.sessionIndex,
                    reconnected: false,
                    connected: targetSession.status == .running,
                    status: targetSession.status,
                    attempts: attempts,
                    elapsedSeconds: Date().timeIntervalSince(startTime),
                    output: delta.text,
                    screenTail: tail,
                    nextSeq: delta.nextSeq,
                    timedOut: true,
                    message: L10n.tr("reconnect.timed_out", Int(clampedTimeout))
                )
            }

            let remaining = deadline.timeIntervalSinceNow
            let sleepSec = min(clampedInterval, max(0.1, remaining))
            try await Task.sleep(nanoseconds: UInt64(sleepSec * 1_000_000_000))
        }
    }

    public func closeSession(bySessionId sessionId: UUID) {
        if let session = sessionsById.removeValue(forKey: sessionId) {
            session.lifecycleToken?.cancel()
            session.process?.terminate()
            session.status = .idle
        }
    }

    public func closeSessions(for profileId: UUID) {
        let ids = sessionsById.values.filter { $0.profileId == profileId }.map(\.sessionId)
        for sid in ids {
            closeSession(bySessionId: sid)
        }
    }

    public func sendInput(toSessionId sessionId: UUID, data: Data) throws {
        guard let session = sessionsById[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        if case .disconnected(let code) = session.status {
            throw TerminalSessionError.sessionDisconnected(name: sessionId.uuidString, exitCode: code)
        }
        guard let pty = session.process, session.status.isActive else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        pty.write(data)
    }

    public func runCommand(onSessionId sessionId: UUID, request: CommandRunRequest) async throws -> CommandRunResult {
        guard let session = sessionsById[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        if case .disconnected(let code) = session.status {
            throw TerminalSessionError.sessionDisconnected(name: sessionId.uuidString, exitCode: code)
        }
        guard session.process != nil, session.status.isActive else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        return try await CommandRunner(
            sessionName: session.profileName,
            buffer: session.buffer,
            tracker: session.shellActivity,
            isSSH: session.isSSH,
            status: { session.status },
            foreground: { session.foreground },
            write: { session.process?.write($0) },
            screenTail: { session.buffer.tailLines(40, stripANSI: true) }
        ).run(request)
    }

    public func activity(forSessionId sessionId: UUID) -> TerminalActivity {
        guard let session = sessionsById[sessionId], session.status.isActive else { return .unknown }
        return TerminalActivity(tracker: session.shellActivity, foreground: session.foreground)
    }

    public func readScreen(forSessionId sessionId: UUID, maxLines: Int, includeANSI: Bool) throws -> TerminalScreenSnapshot {
        guard let session = sessionsById[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        let text = session.buffer.tailLines(maxLines, stripANSI: !includeANSI)
        return TerminalScreenSnapshot(
            text: text,
            cols: session.cols,
            rows: session.rows,
            status: session.status,
            nextSeq: session.buffer.latestSeq
        )
    }

    public func readOutput(forSessionId sessionId: UUID, sinceSeq: UInt64, stripANSI: Bool) throws -> OutputReadResult {
        guard let session = sessionsById[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        return session.buffer.read(sinceSeq: sinceSeq, stripANSI: stripANSI)
    }
}
