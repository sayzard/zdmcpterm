import AppKit
import Foundation
import GhosttyTerminal
import GhosttyTheme
import ZDMCPTermCore
import Observation

@MainActor
@Observable
final class SessionManager: TerminalSessionManaging {
    /// Keyed by unique `sessionId` (1:N live sessions per saved `TerminalProfile`).
    private(set) var controllers: [UUID: GhosttySessionController] = [:]
    private var autoReconnectTasks: [UUID: Task<Void, Never>] = [:]
    let ghosttyController: TerminalController

    var onOpenTabRequested: ((UUID, TerminalProfile, Bool) -> Void)?
    var onCloseSessionRequested: ((UUID) -> Void)?
    var onSessionFocused: ((UUID) -> Void)?
    var onUserKeystroke: ((UUID, Data) -> Void)?
    /// Called with a session and the files the user chose to upload to its host.
    var onRemoteUploadRequested: ((UUID, [URL]) -> Void)?
    /// Answers which session has keyboard focus; the coordinator owns tab and pane selection.
    var focusedSessionProvider: (() -> UUID?)?

    var focusedSessionId: UUID? {
        focusedSessionProvider?()
    }

    func workingDirectory(forSessionId sessionId: UUID) -> String? {
        guard let pid = controllers[sessionId]?.processIdentifier else { return nil }
        return ProcessWorkingDirectory.path(of: pid)
    }

    private(set) var currentBackgroundHex: String = "#1E1E2E"

    init(appearance: TerminalAppearance = TerminalAppearance()) {
        let resolvedTheme = Self.resolveThemeDefinition(named: appearance.themeName)
        let config = Self.buildTerminalConfiguration(from: appearance)
        self.ghosttyController = TerminalController(
            configuration: config,
            theme: resolvedTheme?.toTerminalTheme() ?? .default
        )
        self.currentBackgroundHex = resolvedTheme?.background ?? "#1E1E2E"
        self.ghosttyController.setColorScheme(.dark)
    }

    func applyAppearance(_ appearance: TerminalAppearance) {
        let resolvedTheme = Self.resolveThemeDefinition(named: appearance.themeName)
        if let resolvedTheme {
            _ = ghosttyController.setTheme(resolvedTheme.toTerminalTheme())
            currentBackgroundHex = resolvedTheme.background
            ghosttyController.setColorScheme(resolvedTheme.isDark ? .dark : .light)
        }
        let config = Self.buildTerminalConfiguration(from: appearance)
        _ = ghosttyController.setTerminalConfiguration(config)
    }

    private static func resolveThemeDefinition(named name: String) -> GhosttyThemeDefinition? {
        GhosttyThemeCatalog.theme(named: name)
            ?? GhosttyThemeCatalog.allThemes.first(where: { $0.name.lowercased() == name.lowercased() })
            ?? GhosttyThemeCatalog.theme(named: "Catppuccin Mocha")
            ?? GhosttyThemeCatalog.allThemes.first
    }

    private static func buildTerminalConfiguration(from appearance: TerminalAppearance) -> TerminalConfiguration {
        TerminalConfiguration(startingFrom: .default) { builder in
            if !appearance.fontFamily.trimmingCharacters(in: .whitespaces).isEmpty {
                builder.withFontFamily(appearance.fontFamily)
            }
            builder.withFontSize(Float(min(max(appearance.fontSize, 9.0), 32.0)))
            builder.withCursorStyle(.block)
            builder.withCursorStyleBlink(true)
            // Lets `ZDMCPTermTerminalView.keyDown` send Alt; see there for which Option keys do.
            builder.withCustom("macos-option-as-alt", "left")
            builder.withWindowPaddingX(10)
            builder.withWindowPaddingY(8)
            builder.withBackgroundOpacity(min(max(appearance.backgroundOpacity, 0.5), 1.0))
        }
    }

    // MARK: - 1:N Controller Lookup & Lifecycle

    func controller(forSessionId sessionId: UUID) -> GhosttySessionController? {
        controllers[sessionId]
    }

    func controllers(forProfileId profileId: UUID) -> [GhosttySessionController] {
        controllers.values
            .filter { $0.profileId == profileId }
            .sorted { $0.sessionIndex < $1.sessionIndex }
    }

    func activeSessionCount(for profileId: UUID) -> Int {
        controllers.values.filter { $0.profileId == profileId && $0.status.isActive }.count
    }

    func profileId(forSessionId sessionId: UUID) -> UUID? {
        controllers[sessionId]?.profileId
    }

    func status(forSessionId sessionId: UUID) -> TerminalSessionStatus {
        controllers[sessionId]?.status ?? .idle
    }

    /// Aggregated status across all live sessions of a saved profile (for sidebar LED).
    func status(for profileId: UUID) -> TerminalSessionStatus {
        let matching = controllers(forProfileId: profileId)
        if matching.contains(where: { $0.status == .awaitingApproval }) {
            return .awaitingApproval
        }
        if matching.contains(where: { $0.status == .connecting }) {
            return .connecting
        }
        if matching.contains(where: { $0.status == .running }) {
            return .running
        }
        if let disconnected = matching.first(where: {
            if case .disconnected = $0.status { return true }
            return false
        }) {
            return disconnected.status
        }
        return .idle
    }

    func updateProfileName(_ newName: String, forProfileId profileId: UUID) {
        for ctrl in controllers(forProfileId: profileId) {
            ctrl.updateProfileName(newName)
        }
    }

    func setCustomTitle(_ title: String?, forSessionId sessionId: UUID) {
        controllers[sessionId]?.setCustomTitle(title)
    }

    func setApprovalWaiting(_ waiting: Bool, forProfileId profileId: UUID?) {
        guard let profileId else { return }
        for ctrl in controllers(forProfileId: profileId) {
            ctrl.setApprovalWaiting(waiting)
        }
    }

    /// Spawns a brand-new independent live PTY/SSH session for `profile` with a fresh `sessionId`.
    func createAndStartSession(for profile: TerminalProfile) throws -> GhosttySessionController {
        let usedIndices = Set(controllers(forProfileId: profile.id).map(\.sessionIndex))
        var nextIndex = 1
        while usedIndices.contains(nextIndex) {
            nextIndex += 1
        }

        let sessionId = UUID()
        let ctrl = GhosttySessionController(
            sessionId: sessionId,
            sessionIndex: nextIndex,
            profile: profile,
            sharedController: ghosttyController,
            onUserKeystroke: { [weak self] data in
                self?.onUserKeystroke?(sessionId, data)
            },
            onFocusRequested: { [weak self] in
                self?.onSessionFocused?(sessionId)
            }
        )
        ctrl.onRemoteUploadRequested = { [weak self] urls in
            self?.onRemoteUploadRequested?(sessionId, urls)
        }
        controllers[sessionId] = ctrl
        do {
            try ctrl.start(profile: profile)
            return ctrl
        } catch {
            controllers.removeValue(forKey: sessionId)
            throw error
        }
    }

    func reconnect(sessionId: UUID, profile: TerminalProfile) throws {
        cancelAutoReconnect(sessionId: sessionId)
        guard let ctrl = controllers[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        try ctrl.restart(profile: profile)
    }

    @discardableResult
    func reconnect(profile: TerminalProfile) throws -> UUID {
        let matching = controllers(forProfileId: profile.id)
        if let existing = matching.first(where: { $0.status.isDisconnected }) ?? matching.first {
            cancelAutoReconnect(sessionId: existing.sessionId)
            try existing.restart(profile: profile)
            return existing.sessionId
        }
        let ctrl = try createAndStartSession(for: profile)
        return ctrl.sessionId
    }

    /// UI-triggered background auto-reconnect loop (polls until the remote host comes back up after reboot).
    func startAutoReconnect(
        sessionId: UUID,
        profile: TerminalProfile,
        timeoutSeconds: Double = 300,
        retryIntervalSeconds: Double = 3
    ) {
        cancelAutoReconnect(sessionId: sessionId)
        guard controllers[sessionId] != nil else { return }

        let task = Task { @MainActor [weak self] in
            guard let self else { return }
            _ = try? await self.reconnectSession(
                sessionId: sessionId,
                profile: profile,
                focusTab: false,
                force: false,
                waitUntilConnected: true,
                initialDelaySeconds: 0,
                timeoutSeconds: timeoutSeconds,
                retryIntervalSeconds: retryIntervalSeconds
            )
            self.autoReconnectTasks.removeValue(forKey: sessionId)
        }
        autoReconnectTasks[sessionId] = task
    }

    func cancelAutoReconnect(sessionId: UUID) {
        autoReconnectTasks.removeValue(forKey: sessionId)?.cancel()
        controllers[sessionId]?.setReconnectProgress(active: false)
    }

    func terminateAll() {
        for (_, task) in autoReconnectTasks {
            task.cancel()
        }
        autoReconnectTasks.removeAll()
        for (_, ctrl) in controllers {
            ctrl.stop()
        }
        controllers.removeAll()
    }

    // MARK: - TerminalSessionManaging (1:N Protocol for MCPToolRouter & UI)

    func liveSessions(for profileId: UUID) -> [LiveSessionSummary] {
        controllers(forProfileId: profileId).map { $0.summary() }
    }

    func allLiveSessions() -> [LiveSessionSummary] {
        controllers.values
            .sorted { ($0.profileId.uuidString, $0.sessionIndex) < ($1.profileId.uuidString, $1.sessionIndex) }
            .map { $0.summary() }
    }

    func liveSession(bySessionId sessionId: UUID) -> LiveSessionSummary? {
        controllers[sessionId]?.summary()
    }

    func runtimeInfo(for profileId: UUID) -> TerminalRuntimeInfo {
        let matching = liveSessions(for: profileId)
        guard let primary = matching.first(where: { $0.status.isActive }) ?? matching.last else {
            return TerminalRuntimeInfo(profileId: profileId, status: .idle, cols: 100, rows: 32, isOpenInTab: false)
        }
        return TerminalRuntimeInfo(
            profileId: profileId,
            status: status(for: profileId),
            cols: primary.cols,
            rows: primary.rows,
            isOpenInTab: matching.contains { $0.isOpenInTab }
        )
    }

    @discardableResult
    func openSession(for profile: TerminalProfile, focusTab: Bool, forceNew: Bool = false) throws -> UUID {
        if !forceNew {
            let existingList = controllers(forProfileId: profile.id)
            if let existing = existingList.first(where: { $0.status.isActive }) ?? existingList.first {
                existing.updateProfileName(profile.uniqueName)
                if !existing.status.isActive {
                    try existing.start(profile: profile)
                }
                onOpenTabRequested?(existing.sessionId, profile, focusTab)
                return existing.sessionId
            }
        }

        let ctrl = try createAndStartSession(for: profile)
        onOpenTabRequested?(ctrl.sessionId, profile, focusTab)
        return ctrl.sessionId
    }

    func reconnectSession(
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
        let ctrl: GhosttySessionController
        let createdFresh: Bool

        if let sid = sessionId, let existing = controllers[sid] {
            ctrl = existing
            createdFresh = false
        } else {
            let existingList = controllers(forProfileId: profile.id)
            if let existing = existingList.first(where: { $0.status.isDisconnected }) ?? existingList.first {
                ctrl = existing
                createdFresh = false
            } else {
                ctrl = try createAndStartSession(for: profile)
                createdFresh = true
            }
        }

        ctrl.updateProfileName(profile.uniqueName)
        onOpenTabRequested?(ctrl.sessionId, profile, focusTab)

        if !createdFresh && !force && ctrl.status == .running {
            let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
            return SessionReconnectResult(
                sessionId: ctrl.sessionId,
                profileId: profile.id,
                sessionIndex: ctrl.sessionIndex,
                reconnected: false,
                connected: true,
                alreadyConnected: true,
                status: ctrl.status,
                attempts: 0,
                elapsedSeconds: 0,
                output: "",
                screenTail: screen.text,
                nextSeq: ctrl.outputBuffer.latestSeq,
                message: L10n.tr("reconnect.already_connected")
            )
        }

        let clampedInitialDelay = min(max(initialDelaySeconds, 0), 60)
        if !createdFresh && clampedInitialDelay > 0 {
            ctrl.setReconnectProgress(
                active: true,
                attempt: 0,
                message: L10n.tr("reconnect.starting_in", Int(clampedInitialDelay.rounded()))
            )
            do {
                try await Task.sleep(nanoseconds: UInt64(clampedInitialDelay * 1_000_000_000))
            } catch {
                ctrl.setReconnectProgress(active: false)
                throw error
            }
        }

        let clampedTimeout = min(max(timeoutSeconds, 2), 600)
        let clampedInterval = min(max(retryIntervalSeconds, 0.5), 30)
        let deadline = Date().addingTimeInterval(clampedTimeout)
        let overallStartSeq = ctrl.outputBuffer.latestSeq
        var attempts = 0

        defer {
            ctrl.setReconnectProgress(active: false)
        }

        while true {
            try Task.checkCancellation()
            guard controllers[ctrl.sessionId] === ctrl else {
                throw TerminalSessionError.sessionNotRunning(ctrl.sessionId.uuidString)
            }

            attempts += 1
            let attemptStartSeq = ctrl.outputBuffer.latestSeq
            ctrl.setReconnectProgress(
                active: waitUntilConnected,
                attempt: attempts,
                message: attempts == 1 ? L10n.tr("reconnect.connecting") : L10n.tr("reconnect.attempt_n", attempts)
            )

            if !(createdFresh && attempts == 1) {
                try ctrl.restart(profile: profile)
            }

            if !waitUntilConnected {
                let delta = ctrl.outputBuffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
                return SessionReconnectResult(
                    sessionId: ctrl.sessionId,
                    profileId: profile.id,
                    sessionIndex: ctrl.sessionIndex,
                    reconnected: true,
                    connected: ctrl.status == .running,
                    status: ctrl.status,
                    attempts: attempts,
                    elapsedSeconds: Date().timeIntervalSince(startTime),
                    output: delta.text,
                    screenTail: screen.text,
                    nextSeq: delta.nextSeq,
                    message: L10n.tr("reconnect.started")
                )
            }

            while Date() < deadline {
                try Task.checkCancellation()
                guard controllers[ctrl.sessionId] === ctrl else {
                    throw TerminalSessionError.sessionNotRunning(ctrl.sessionId.uuidString)
                }

                if ctrl.status == .running {
                    // Brief settle so initial shell prompt/MOTD renders cleanly
                    try await Task.sleep(nanoseconds: 250_000_000)
                    let delta = ctrl.outputBuffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                    let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
                    return SessionReconnectResult(
                        sessionId: ctrl.sessionId,
                        profileId: profile.id,
                        sessionIndex: ctrl.sessionIndex,
                        reconnected: true,
                        connected: true,
                        status: ctrl.status,
                        attempts: attempts,
                        elapsedSeconds: Date().timeIntervalSince(startTime),
                        output: delta.text,
                        screenTail: screen.text,
                        nextSeq: delta.nextSeq,
                        message: L10n.tr("reconnect.succeeded")
                    )
                }

                let attemptOutput = ctrl.outputBuffer.read(sinceSeq: attemptStartSeq, stripANSI: true).text
                if ctrl.status == .connecting,
                   let prompt = SSHConnectionStateDetector.detectInteractivePrompt(inStrippedText: attemptOutput),
                   Date().timeIntervalSince(ctrl.outputBuffer.lastActivityDate) >= 0.45
                {
                    let delta = ctrl.outputBuffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                    let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
                    return SessionReconnectResult(
                        sessionId: ctrl.sessionId,
                        profileId: profile.id,
                        sessionIndex: ctrl.sessionIndex,
                        reconnected: false,
                        connected: false,
                        status: ctrl.status,
                        attempts: attempts,
                        elapsedSeconds: Date().timeIntervalSince(startTime),
                        output: delta.text,
                        screenTail: screen.text,
                        nextSeq: delta.nextSeq,
                        requiresInteraction: true,
                        interactionPrompt: prompt,
                        message: L10n.tr("reconnect.awaiting_prompt", prompt.rawValue)
                    )
                }

                if !ctrl.status.isActive {
                    if let fatal = SSHConnectionStateDetector.detectFatalError(inStrippedText: attemptOutput) {
                        let delta = ctrl.outputBuffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                        let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
                        return SessionReconnectResult(
                            sessionId: ctrl.sessionId,
                            profileId: profile.id,
                            sessionIndex: ctrl.sessionIndex,
                            reconnected: false,
                            connected: false,
                            status: ctrl.status,
                            attempts: attempts,
                            elapsedSeconds: Date().timeIntervalSince(startTime),
                            output: delta.text,
                            screenTail: screen.text,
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
                let delta = ctrl.outputBuffer.read(sinceSeq: overallStartSeq, stripANSI: true)
                let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
                return SessionReconnectResult(
                    sessionId: ctrl.sessionId,
                    profileId: profile.id,
                    sessionIndex: ctrl.sessionIndex,
                    reconnected: false,
                    connected: ctrl.status == .running,
                    status: ctrl.status,
                    attempts: attempts,
                    elapsedSeconds: Date().timeIntervalSince(startTime),
                    output: delta.text,
                    screenTail: screen.text,
                    nextSeq: delta.nextSeq,
                    timedOut: true,
                    message: L10n.tr("reconnect.timed_out", Int(clampedTimeout))
                )
            }

            let remaining = deadline.timeIntervalSinceNow
            let sleepSec = min(clampedInterval, max(0.1, remaining))
            ctrl.setReconnectProgress(
                active: true,
                attempt: attempts,
                message: L10n.tr("reconnect.waiting_retry", attempts + 1, Int(sleepSec.rounded()))
            )
            try await Task.sleep(nanoseconds: UInt64(sleepSec * 1_000_000_000))
        }
    }

    func closeSession(bySessionId sessionId: UUID) {
        cancelAutoReconnect(sessionId: sessionId)
        if let ctrl = controllers.removeValue(forKey: sessionId) {
            ctrl.stop()
        }
        onCloseSessionRequested?(sessionId)
    }

    func closeSessions(for profileId: UUID) {
        let ids = controllers(forProfileId: profileId).map(\.sessionId)
        for sid in ids {
            closeSession(bySessionId: sid)
        }
    }

    func sendInput(toSessionId sessionId: UUID, data: Data) throws {
        guard let ctrl = controllers[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        if case .disconnected(let code) = ctrl.status {
            throw TerminalSessionError.sessionDisconnected(name: ctrl.profileName, exitCode: code)
        }
        guard ctrl.status.isActive else {
            throw TerminalSessionError.sessionNotRunning(ctrl.profileName)
        }
        ctrl.sendRawToPTY(data)
    }

    func runCommand(
        onSessionId sessionId: UUID,
        command: String,
        timeoutSeconds: Double,
        idleWaitMilliseconds: UInt64
    ) async throws -> CommandRunResult {
        guard let ctrl = controllers[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        if case .disconnected(let code) = ctrl.status {
            throw TerminalSessionError.sessionDisconnected(name: ctrl.profileName, exitCode: code)
        }
        guard ctrl.status.isActive else {
            throw TerminalSessionError.sessionNotRunning(ctrl.profileName)
        }

        let startSeq = ctrl.outputBuffer.latestSeq
        ctrl.sendRawToPTY(Data((command + "\r").utf8))

        let clampedTimeout = min(max(timeoutSeconds, 0.5), 60.0)
        let deadline = Date().addingTimeInterval(clampedTimeout)
        let idleSeconds = Double(max(idleWaitMilliseconds, 150)) / 1000.0
        var sawNewOutput = false
        var timedOut = false

        while Date() < deadline {
            try await Task.sleep(nanoseconds: 50_000_000)
            if ctrl.outputBuffer.latestSeq > startSeq {
                sawNewOutput = true
            }
            if sawNewOutput && Date().timeIntervalSince(ctrl.outputBuffer.lastActivityDate) >= idleSeconds {
                break
            }
            if !ctrl.status.isActive {
                break
            }
        }

        if ctrl.status.isActive && Date() >= deadline && (!sawNewOutput || Date().timeIntervalSince(ctrl.outputBuffer.lastActivityDate) < idleSeconds) {
            timedOut = true
        }

        let delta = ctrl.outputBuffer.read(sinceSeq: startSeq, stripANSI: true)
        let screen = ctrl.readScreenSnapshot(maxLines: 40, includeANSI: false)
        return CommandRunResult(
            output: delta.text,
            screenTail: screen.text,
            nextSeq: delta.nextSeq,
            timedOut: timedOut,
            status: ctrl.status,
            disconnected: ctrl.status.isDisconnected,
            exitCode: ctrl.status.exitCode
        )
    }

    func readScreen(forSessionId sessionId: UUID, maxLines: Int, includeANSI: Bool) throws -> TerminalScreenSnapshot {
        guard let ctrl = controllers[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        return ctrl.readScreenSnapshot(maxLines: maxLines, includeANSI: includeANSI)
    }

    func readOutput(forSessionId sessionId: UUID, sinceSeq: UInt64, stripANSI: Bool) throws -> OutputReadResult {
        guard let ctrl = controllers[sessionId] else {
            throw TerminalSessionError.sessionNotRunning(sessionId.uuidString)
        }
        return ctrl.outputBuffer.read(sinceSeq: sinceSeq, stripANSI: stripANSI)
    }
}
