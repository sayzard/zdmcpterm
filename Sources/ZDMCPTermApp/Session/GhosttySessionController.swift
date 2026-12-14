import AppKit
import Foundation
import GhosttyTerminal
import ZDMCPTermCore
import Observation

/// Subclass of Ghostty's `AppTerminalView` that ensures macOS clipboard shortcuts (`⌘C`, `⌘V`, `⌘A`)
/// work reliably under both English and Korean (2-Set) input sources and inside SwiftUI menus.
@MainActor
final class ZDMCPTermTerminalView: GhosttyTerminal.TerminalView, NSUserInterfaceValidations {
    /// Opens the session's find bar for ⌘F.
    var onFindRequested: (() -> Void)?
    var onClearRequested: (() -> Void)?

    /// Whether pasting an image-only clipboard writes the image to a file and pastes the file's path,
    /// which Claude Code attaches as an image. Only local sessions turn it on: a path on this Mac
    /// means nothing to a program on a remote host.
    var pastesClipboardImagesAsFiles = false

    /// Set for SSH sessions: files dropped on the terminal then open a menu that uploads them to the
    /// remote host (this closure) or pastes their local paths, instead of always pasting local paths.
    var onRemoteUploadRequested: (([URL]) -> Void)?

    override func draggingEntered(_ sender: any NSDraggingInfo) -> NSDragOperation {
        if onRemoteUploadRequested != nil, DroppedFiles.isAvailable(in: sender.draggingPasteboard) {
            return .copy
        }
        return super.draggingEntered(sender)
    }

    override func draggingUpdated(_ sender: any NSDraggingInfo) -> NSDragOperation {
        if onRemoteUploadRequested != nil, DroppedFiles.isAvailable(in: sender.draggingPasteboard) {
            return .copy
        }
        return super.draggingUpdated(sender)
    }

    override func performDragOperation(_ sender: any NSDraggingInfo) -> Bool {
        guard onRemoteUploadRequested != nil, DroppedFiles.isAvailable(in: sender.draggingPasteboard) else {
            return super.performDragOperation(sender)
        }
        guard let urls = DroppedFiles.read(from: sender.draggingPasteboard) else {
            NSSound.beep()
            return false
        }
        let point = convert(sender.draggingLocation, from: nil)
        // The drag session waits for this method; open the menu once it has ended.
        DispatchQueue.main.async { [weak self] in
            self?.showFileDropMenu(for: urls, at: point)
        }
        return true
    }

    private func showFileDropMenu(for urls: [URL], at point: NSPoint) {
        let menu = NSMenu()
        let upload = NSMenuItem(
            title: L10n.tr("upload.menu.upload", urls.count),
            action: #selector(uploadDroppedFiles(_:)),
            keyEquivalent: ""
        )
        upload.representedObject = urls
        upload.target = self
        upload.image = NSImage(systemSymbolName: "arrow.up.doc", accessibilityDescription: nil)
        let pasteLocal = NSMenuItem(
            title: L10n.tr("upload.menu.paste_local"),
            action: #selector(pasteDroppedLocalPaths(_:)),
            keyEquivalent: ""
        )
        pasteLocal.representedObject = urls
        pasteLocal.target = self
        pasteLocal.image = NSImage(systemSymbolName: "text.cursor", accessibilityDescription: nil)
        menu.addItem(upload)
        menu.addItem(pasteLocal)
        NSApp.activate()
        window?.makeKeyAndOrderFront(nil)
        menu.popUp(positioning: upload, at: point, in: self)
    }

    @objc private func uploadDroppedFiles(_ sender: NSMenuItem) {
        guard let urls = sender.representedObject as? [URL] else { return }
        onRemoteUploadRequested?(urls)
    }

    @objc private func pasteDroppedLocalPaths(_ sender: NSMenuItem) {
        guard let urls = sender.representedObject as? [URL] else { return }
        window?.makeFirstResponder(self)
        _ = pasteWithProtection(text: urls.map { PastedImageStaging.shellEscaped($0.path) }.joined(separator: " "))
    }

    override func paste(_ sender: Any?) {
        if pastesClipboardImagesAsFiles, let image = ClipboardImage.read(from: .general) {
            pasteImageFile(image)
            return
        }
        super.paste(sender)
    }

    private func pasteImageFile(_ image: ClipboardImage) {
        do {
            let url = try PastedImageStaging.stage(image.data, fileExtension: image.fileExtension)
            _ = paste(text: PastedImageStaging.shellEscaped(url.path))
        } catch {
            NSSound.beep()
        }
    }

    // MARK: - File paths

    private(set) lazy var pathLinks = TerminalPathLinks(view: self)
    /// A click that began on a path. Ghostty hears of it only if it turns into a drag, which selects text.
    private var pathPress: NSEvent?

    override func mouseMoved(with event: NSEvent) {
        super.mouseMoved(with: event)
        pathLinks.pointerMoved(to: convert(event.locationInWindow, from: nil))
    }

    override func mouseExited(with event: NSEvent) {
        super.mouseExited(with: event)
        pathLinks.clear()
    }

    /// A click without modifiers on a path opens its menu, also in a program that tracks the mouse. With text
    /// selected it clears the selection as anywhere else.
    override func mouseDown(with event: NSEvent) {
        pathPress = nil
        if event.clickCount == 1,
           event.modifierFlags.isDisjoint(with: [.command, .control, .option, .shift]),
           pathLinks.surface?.hasSelection() == false,
           pathLinks.containsLink(at: convert(event.locationInWindow, from: nil))
        {
            window?.makeFirstResponder(self)
            pathPress = event
            return
        }
        super.mouseDown(with: event)
    }

    override func mouseDragged(with event: NSEvent) {
        if let press = pathPress {
            let start = press.locationInWindow
            guard hypot(event.locationInWindow.x - start.x, event.locationInWindow.y - start.y) > 4 else { return }
            pathPress = nil
            pathLinks.clear()
            super.mouseDown(with: press)
        }
        super.mouseDragged(with: event)
    }

    override func mouseUp(with event: NSEvent) {
        guard pathPress != nil else {
            super.mouseUp(with: event)
            return
        }
        pathPress = nil
        pathLinks.showMenu(at: convert(event.locationInWindow, from: nil))
    }

    // MARK: - Keys

    /// The Option key press being handled, as AppKit delivered it.
    private var typingOptionEvent: NSEvent?

    /// `SessionManager` sets `macos-option-as-alt = left`, without which Ghostty never encodes Alt. Only
    /// `HangulOptionKey` chords use it; any other Option key is handed over as the right one, so it still
    /// types its character (`µ`, `@`, `` ` ``).
    override func keyDown(with event: NSEvent) {
        guard event.modifierFlags.contains(.option) else {
            super.keyDown(with: event)
            return
        }
        if event.modifierFlags.isDisjoint(with: [.command, .control]),
           let letter = HangulOptionKey.altLetter(
               plain: event.characters(byApplyingModifiers: []),
               withOption: event.characters(byApplyingModifiers: .option)
           ),
           let press = TerminalKeyPress(
               typing: letter,
               modifiers: event.modifierFlags.contains(.shift) ? [.alt, .shift] : .alt
           )
        {
            // Skips the input method, which would type the letter; an open composition is committed first.
            _ = sendKey(press)
            return
        }
        typingOptionEvent = event
        defer { typingOptionEvent = nil }
        super.keyDown(with: Self.asRightOption(event))
    }

    /// The input method gets the event AppKit delivered, not the `asRightOption` copy.
    override func interpretKeyEvents(_ events: [NSEvent]) {
        super.interpretKeyEvents(typingOptionEvent.map { [$0] } ?? events)
    }

    private static func asRightOption(_ event: NSEvent) -> NSEvent {
        let flags = NSEvent.ModifierFlags(rawValue: event.modifierFlags.rawValue | UInt(NX_DEVICERALTKEYMASK))
        return NSEvent.keyEvent(
            with: event.type,
            location: event.locationInWindow,
            modifierFlags: flags,
            timestamp: event.timestamp,
            windowNumber: event.windowNumber,
            context: nil,
            characters: event.characters ?? "",
            charactersIgnoringModifiers: event.charactersIgnoringModifiers ?? "",
            isARepeat: event.isARepeat,
            keyCode: event.keyCode
        ) ?? event
    }

    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        guard event.type == .keyDown, window?.firstResponder === self else {
            return super.performKeyEquivalent(with: event)
        }

        let mods = event.modifierFlags.intersection([.command, .control, .option, .shift])
        if mods == .command {
            // Physical ANSI keyCodes work regardless of active IME (e.g. CJK / 2-Set Korean):
            // 0x08 = C, 0x09 = V, 0x00 = A, 0x03 = F, 0x28 = K
            switch event.keyCode {
            case 8: // Cmd+C -> Copy selected text
                _ = copySelectedTextToPasteboard()
                return true
            case 9: // Cmd+V -> Paste from clipboard
                paste(nil)
                return true
            case 0: // Cmd+A -> Select all
                selectAll(nil)
                return true
            case 3: // Cmd+F -> Find in terminal
                guard let onFindRequested else { break }
                onFindRequested()
                return true
            case 40: // Cmd+K -> Clear the screen and scrollback
                guard let onClearRequested else { break }
                onClearRequested()
                return true
            default:
                break
            }
        }

        return super.performKeyEquivalent(with: event)
    }

    func validateUserInterfaceItem(_ item: any NSValidatedUserInterfaceItem) -> Bool {
        switch item.action {
        case #selector(copy(_:)):
            return true
        case #selector(paste(_:)):
            return NSPasteboard.general.string(forType: .string) != nil
                || (pastesClipboardImagesAsFiles && ClipboardImage.isAvailable(in: .general))
        case #selector(selectAll(_:)):
            return true
        default:
            return true
        }
    }

    override func selectionContextMenu() -> NSMenu {
        let menu = super.selectionContextMenu()
        let pasteItem = NSMenuItem(
            title: L10n.tr("menu.paste"),
            action: #selector(paste(_:)),
            keyEquivalent: ""
        )
        pasteItem.target = self
        menu.addItem(pasteItem)
        return menu
    }
}

/// Owns one live terminal session: `POSIXPTYProcess` <-> `InMemoryTerminalSession` <-> `ZDMCPTermTerminalView`.
/// Owned by `SessionManager` (never recreated by SwiftUI view diffs), preserving live SSH/shell sessions
/// across tab switches, split-pane re-layouts, and sidebar moves.
@MainActor
@Observable
final class GhosttySessionController {
    let sessionId: UUID
    let profileId: UUID
    let sessionIndex: Int
    private(set) var profileName: String
    private(set) var status: TerminalSessionStatus = .idle
    private(set) var dynamicTitle: String?
    /// Tab title the user set for this session; `nil` shows the default title.
    private(set) var customTitle: String?
    private(set) var cols: Int = 100
    private(set) var rows: Int = 32
    private(set) var lastExitCode: Int32?
    private(set) var hasUnreadActivity: Bool = false

    /// The directory the remote shell last reported with OSC 7, for SSH sessions whose shell reports it.
    private(set) var remoteWorkingDirectory: String?
    /// The SSH profile as the running session was started, and the socket that shares its connection.
    @ObservationIgnored private(set) var launchedSSHProfile: TerminalProfile?
    @ObservationIgnored private(set) var controlPath: String?
    /// Called with the files dropped on an SSH session that the user chose to upload.
    @ObservationIgnored var onRemoteUploadRequested: (([URL]) -> Void)? {
        didSet { updateRemoteFileDrop() }
    }

    // Live UI reconnect state (driven either by UI Auto-Reconnect or MCP `reconnect_terminal`)
    private(set) var isAutoReconnecting: Bool = false
    private(set) var reconnectAttempt: Int = 0
    private(set) var reconnectStatusMessage: String?

    // Find bar state. Ghostty searches the screen and scrollback and highlights the matches.
    private(set) var isSearchPresented = false
    private(set) var searchNeedle = ""
    /// Matches Ghostty found; nil while it counts or when no search runs.
    private(set) var searchMatchCount: Int?
    /// Zero-based index of the selected match; nil when none is selected.
    private(set) var searchSelectedIndex: Int?
    /// Bumped each time the find bar should take keyboard focus.
    private(set) var searchFocusRequest = 0
    @ObservationIgnored private var appliedSearchNeedle = ""
    @ObservationIgnored private var searchDebounceTask: Task<Void, Never>?

    var shortSessionId: String {
        String(sessionId.uuidString.prefix(8)).lowercased()
    }

    let outputBuffer = OutputRingBuffer()
    /// The prompts and commands the session's shell marks in its output.
    @ObservationIgnored let shellActivity = ShellActivityTracker()
    let terminalView: ZDMCPTermTerminalView
    private(set) var inMemorySession: InMemoryTerminalSession!

    private var ptyProcess: POSIXPTYProcess?

    /// The process the session started, such as the user's shell, while it runs.
    var processIdentifier: pid_t? {
        guard let pid = ptyProcess?.processIdentifier, pid > 0 else { return nil }
        return pid
    }

    /// The program in the foreground of a local session; nil for SSH, where it is always the local `ssh`.
    var shellForeground: ShellForeground? {
        launchedSSHProfile == nil ? ptyProcess?.foreground : nil
    }

    /// Where relative paths on a local session's screen start: the folder of the program in the foreground, then
    /// the shell's. nil when the screen shows another machine's paths.
    private var pathSearchDirectories: [String]? {
        guard launchedSSHProfile == nil else { return nil }
        if let program = ptyProcess?.foreground?.processName, ["ssh", "mosh-client"].contains(program) { return nil }
        var directories: [String] = []
        for pid in [ptyProcess?.foregroundProcessGroup, processIdentifier] {
            if let pid, let path = ProcessWorkingDirectory.path(of: pid), !directories.contains(path) {
                directories.append(path)
            }
        }
        return directories
    }

    private var lifecycleToken: ProcessLifecycleToken?
    private var delegateProxy: DelegateProxy?
    private var onUserKeystroke: ((Data) -> Void)?
    private var onFocusRequested: (() -> Void)?

    init(
        sessionId: UUID = UUID(),
        sessionIndex: Int = 1,
        profile: TerminalProfile,
        sharedController: TerminalController,
        onUserKeystroke: @escaping (Data) -> Void,
        onFocusRequested: @escaping () -> Void
    ) {
        self.sessionId = sessionId
        self.profileId = profile.id
        self.sessionIndex = sessionIndex
        self.profileName = profile.uniqueName
        self.onUserKeystroke = onUserKeystroke
        self.onFocusRequested = onFocusRequested
        self.terminalView = ZDMCPTermTerminalView(frame: NSRect(x: 0, y: 0, width: 800, height: 500))

        self.inMemorySession = InMemoryTerminalSession(
            write: { [weak self] data in
                Task { @MainActor [weak self] in
                    self?.handleTerminalUserInput(data)
                }
            },
            resize: { [weak self] viewport in
                Task { @MainActor [weak self] in
                    self?.handleTerminalResize(viewport)
                }
            },
            suppressesPixelOnlyResizes: true
        )

        let proxy = DelegateProxy(owner: self)
        self.delegateProxy = proxy

        terminalView.delegate = proxy
        terminalView.controller = sharedController
        terminalView.configuration = TerminalSurfaceOptions(
            backend: .inMemory(inMemorySession),
            resizeThrottleMilliseconds: 16
        )
        terminalView.setAccessibilityElement(true)
        terminalView.setAccessibilityIdentifier("zdmcpterm.terminal.\(profile.uniqueName).\(shortSessionId)")
        terminalView.onFindRequested = { [weak self] in
            self?.presentSearch()
        }
        terminalView.onClearRequested = { [weak self] in
            self?.clearScreen()
        }
        terminalView.pastesClipboardImagesAsFiles = profile.kind == .local
        terminalView.pathLinks.workingDirectories = { [weak self] in
            self?.pathSearchDirectories
        }
    }

    /// The connection an upload uses to reach this session's host; nil for a local session.
    var uploadConnection: RemoteFileUpload.Connection? {
        launchedSSHProfile.map { RemoteFileUpload.Connection(profile: $0, controlPath: controlPath) }
    }

    private func updateRemoteFileDrop() {
        terminalView.onRemoteUploadRequested = launchedSSHProfile == nil ? nil : onRemoteUploadRequested
    }

    func updateProfileName(_ newName: String) {
        profileName = newName
        terminalView.setAccessibilityIdentifier("zdmcpterm.terminal.\(newName).\(shortSessionId)")
    }

    var defaultTitle: String {
        LiveSessionSummary.defaultTitle(profileName: profileName, sessionIndex: sessionIndex)
    }

    var displayTitle: String {
        customTitle ?? defaultTitle
    }

    /// Blank input or the default title clears the custom title.
    func setCustomTitle(_ rawTitle: String?) {
        customTitle = LiveSessionSummary.normalizedCustomTitle(rawTitle, defaultTitle: defaultTitle)
    }

    func setReconnectProgress(active: Bool, attempt: Int = 0, message: String? = nil) {
        isAutoReconnecting = active
        reconnectAttempt = attempt
        reconnectStatusMessage = message
    }

    func appendSystemNotice(_ message: String, ansiColor: String = "90") {
        let notice = "\r\n\u{1B}[\(ansiColor)m[zdmcpterm: \(message)]\u{1B}[0m\r\n"
        let noticeData = Data(notice.utf8)
        outputBuffer.append(noticeData)
        inMemorySession.receive(noticeData)
    }

    func summary() -> LiveSessionSummary {
        LiveSessionSummary(
            id: sessionId,
            profileId: profileId,
            sessionIndex: sessionIndex,
            status: status,
            cols: cols,
            rows: rows,
            isOpenInTab: status.isActive || status.isDisconnected || terminalView.window != nil,
            customTitle: customTitle
        )
    }

    func start(profile: TerminalProfile, isReconnect: Bool = false) throws {
        if status.isActive {
            return
        }

        let wasDisconnected = status.isDisconnected || isReconnect
        lifecycleToken?.cancel()
        let token = ProcessLifecycleToken()
        lifecycleToken = token

        status = profile.kind == .ssh ? .connecting : .running
        lastExitCode = nil
        profileName = profile.uniqueName
        terminalView.pastesClipboardImagesAsFiles = profile.kind == .local
        launchedSSHProfile = profile.kind == .ssh ? profile : nil
        controlPath = profile.kind == .ssh ? SSHConnectionSharing.preparedControlPath() : nil
        remoteWorkingDirectory = nil
        updateRemoteFileDrop()
        let workingDirectoryTracker = profile.kind == .ssh ? WorkingDirectoryTracker() : nil
        let sessionControlPath = controlPath

        if wasDisconnected {
            appendSystemNotice(L10n.tr("pty.notice.reconnecting"), ansiColor: "36")
        }

        let buffer = self.outputBuffer
        let shellActivity = self.shellActivity
        let ghosttySession = self.inMemorySession!
        let isSSH = profile.kind == .ssh
        let ptyLabel = sessionIndex > 1 ? "\(profile.uniqueName)-\(sessionIndex)" : profile.uniqueName
        let pty = POSIXPTYProcess(
            label: ptyLabel,
            onData: { [weak self] data in
                guard !token.isCancelled else { return }
                shellActivity.consume(data)
                buffer.append(data)
                ghosttySession.receive(data)
                let established = !isSSH || SSHConnectionStateDetector.hasEstablishedSession(in: data)
                let reportedDirectory = workingDirectoryTracker?.consume(data)
                Task { @MainActor [weak self] in
                    guard !token.isCancelled, let self else { return }
                    if self.status == .connecting && established {
                        self.status = .running
                    }
                    if let reportedDirectory, self.remoteWorkingDirectory != reportedDirectory {
                        self.remoteWorkingDirectory = reportedDirectory
                    }
                    self.hasUnreadActivity = true
                }
            },
            onExit: { [weak self] exitCode, _ in
                // A master ended by a signal leaves its socket file behind.
                if let sessionControlPath {
                    SSHConnectionSharing.removeSocket(atPath: sessionControlPath)
                }
                guard !token.isCancelled else { return }
                // IMPORTANT: Do NOT call `ghosttySession.finish(...)` here!
                // Calling `ghostty_surface_process_exit` puts Ghostty into a permanent `child_exited`
                // state ("Process exited. Press any key to close the terminal.") which blocks Cmd+C
                // selection copying and prevents cleanly reusing the surface on reconnect.
                let notice = "\r\n\u{1B}[90m[zdmcpterm: \(L10n.tr("pty.notice.disconnected", exitCode))]\u{1B}[0m\r\n"
                let noticeData = Data(notice.utf8)
                buffer.append(noticeData)
                ghosttySession.receive(noticeData)
                Task { @MainActor [weak self] in
                    guard !token.isCancelled, let self else { return }
                    self.lastExitCode = exitCode
                    self.status = .disconnected(exitCode: exitCode)
                }
            }
        )

        let spec = SSHCommandBuilder.buildLaunchSpec(for: profile, controlPath: controlPath)
        let integratedSpec = isSSH ? nil : ShellIntegration.applied(to: spec)
        shellActivity.begin(expectsMarks: integratedSpec != nil)
        try pty.start(
            spec: integratedSpec ?? spec,
            cols: UInt16(max(20, cols)),
            rows: UInt16(max(6, rows))
        )
        self.ptyProcess = pty
        // Local shell is immediately connected; SSH stays `.connecting` (blinking green)
        // until OpenSSH completes handshake/authentication and remote shell output arrives.

        if let startup = profile.startupCommand?.trimmingCharacters(in: .whitespacesAndNewlines), !startup.isEmpty {
            Task { @MainActor [weak self] in
                try? await Task.sleep(nanoseconds: 350_000_000)
                guard !token.isCancelled else { return }
                self?.sendRawToPTY(Data((startup + "\r").utf8))
            }
        }
    }

    func restart(profile: TerminalProfile) throws {
        stop()
        try start(profile: profile, isReconnect: true)
    }

    func stop() {
        lifecycleToken?.cancel()
        lifecycleToken = nil
        ptyProcess?.terminate()
        ptyProcess = nil
        if let controlPath {
            SSHConnectionSharing.removeSocket(atPath: controlPath)
        }
        if status.isActive {
            status = .idle
        }
    }

    @discardableResult
    func copySelectionToPasteboard() -> Bool {
        terminalView.copySelectedTextToPasteboard()
    }

    func markRead() {
        hasUnreadActivity = false
    }

    func focusInWindow() {
        hasUnreadActivity = false
        terminalView.window?.makeFirstResponder(terminalView)
    }

    // MARK: - Find in Terminal

    /// Opens the find bar, or gives it keyboard focus again when it is already open.
    /// A non-empty `needle`, such as the selection Ghostty passes for ⌘E, replaces the text.
    func presentSearch(needle: String? = nil) {
        isSearchPresented = true
        if let needle, !needle.isEmpty {
            searchNeedle = needle
        }
        // Reopening with the previous text searches for it again.
        applySearchNeedle()
        searchFocusRequest &+= 1
    }

    func updateSearchNeedle(_ needle: String) {
        guard needle != searchNeedle else { return }
        searchNeedle = needle
        searchDebounceTask?.cancel()
        // Like Ghostty's own find bar, a one- or two-character needle waits for typing to
        // pause, because it can match most of the scrollback.
        guard !needle.isEmpty, needle.count < 3 else {
            applySearchNeedle()
            return
        }
        searchDebounceTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 300_000_000)
            guard !Task.isCancelled else { return }
            self?.applySearchNeedle()
        }
    }

    func findNext() {
        navigateSearch("next")
    }

    func findPrevious() {
        navigateSearch("previous")
    }

    /// Closes the find bar, clears the match highlights, and returns focus to the terminal.
    func dismissSearch() {
        guard isSearchPresented else { return }
        isSearchPresented = false
        _ = terminalView.performBindingAction("end_search")
        resetSearchResults()
        focusInWindow()
    }

    private func navigateSearch(_ direction: String) {
        applySearchNeedle()
        guard isSearchPresented, !appliedSearchNeedle.isEmpty else { return }
        _ = terminalView.performBindingAction("navigate_search:\(direction)")
    }

    /// Sends the needle to Ghostty now, skipping any pending debounce. An empty needle stops the search.
    private func applySearchNeedle() {
        searchDebounceTask?.cancel()
        searchDebounceTask = nil
        guard isSearchPresented, searchNeedle != appliedSearchNeedle else { return }
        appliedSearchNeedle = searchNeedle
        _ = terminalView.performBindingAction("search:\(searchNeedle)")
    }

    private func resetSearchResults() {
        searchDebounceTask?.cancel()
        searchDebounceTask = nil
        appliedSearchNeedle = ""
        searchMatchCount = nil
        searchSelectedIndex = nil
    }

    private func handleSearchEnded() {
        isSearchPresented = false
        resetSearchResults()
    }

    private func handleSearchTotal(_ total: Int?) {
        guard isSearchPresented else { return }
        searchMatchCount = total
    }

    private func handleSearchSelected(_ selected: Int?) {
        guard isSearchPresented else { return }
        searchSelectedIndex = selected
    }

    func setApprovalWaiting(_ waiting: Bool) {
        if waiting && status == .running {
            status = .awaitingApproval
        } else if !waiting && status == .awaitingApproval {
            if ptyProcess?.isRunning == true {
                status = .running
            } else if let code = lastExitCode {
                status = .disconnected(exitCode: code)
            } else {
                status = .idle
            }
        }
    }

    /// Writes bytes directly to the underlying PTY (used by MCP, Broadcast, and startup commands).
    func sendRawToPTY(_ data: Data) {
        ptyProcess?.write(data)
    }

    /// Cmd+K, as in iTerm2 and Terminal.app: drops the scrollback and the screen above the cursor line, keeping
    /// the line the shell's prompt is on. Ghostty does this itself and leaves a full-screen program's display alone.
    /// Nothing reaches the program, so a stray Ctrl+L never lands in `cat`, a REPL or a remote session.
    func clearScreen() {
        if !terminalView.performBindingAction("clear_screen") {
            sendRawToPTY(Data([0x0C]))
        }
        outputBuffer.clear()
    }

    func readScreenSnapshot(maxLines: Int, includeANSI: Bool) -> TerminalScreenSnapshot {
        // Flush pending Ghostty bytes so the viewport reflects the very latest PTY output
        _ = inMemorySession.waitForPendingOutput()

        let text: String
        if !includeANSI, let viewportText = inMemorySession.readViewportText(), !viewportText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            let trimmedViewport = viewportText
                .components(separatedBy: "\n")
                .map { $0.replacingOccurrences(of: #"\s+$"#, with: "", options: .regularExpression) }
            // Drop trailing empty viewport rows
            var lastNonEmpty = trimmedViewport.count - 1
            while lastNonEmpty >= 0 && trimmedViewport[lastNonEmpty].isEmpty {
                lastNonEmpty -= 1
            }
            let cleanViewport = lastNonEmpty >= 0
                ? trimmedViewport[0...lastNonEmpty].joined(separator: "\n")
                : ""

            if maxLines > rows {
                let history = outputBuffer.tailLines(maxLines, stripANSI: true)
                text = history.count > cleanViewport.count ? history : cleanViewport
            } else {
                text = cleanViewport
            }
        } else {
            text = outputBuffer.tailLines(maxLines, stripANSI: !includeANSI)
        }

        return TerminalScreenSnapshot(
            text: text,
            cols: cols,
            rows: rows,
            status: status,
            nextSeq: outputBuffer.latestSeq
        )
    }

    private func handleTerminalUserInput(_ data: Data) {
        ptyProcess?.write(data)
        onUserKeystroke?(data)
    }

    private func handleTerminalResize(_ viewport: InMemoryTerminalViewport) {
        cols = Int(max(1, viewport.columns))
        rows = Int(max(1, viewport.rows))
        let wPx = UInt16(min(viewport.widthPixels, UInt32(UInt16.max)))
        let hPx = UInt16(min(viewport.heightPixels, UInt32(UInt16.max)))
        ptyProcess?.resize(cols: viewport.columns, rows: viewport.rows, widthPixels: wPx, heightPixels: hPx)
    }

    // MARK: - Ghostty Delegate Proxy

    @MainActor
    private final class DelegateProxy:
        TerminalSurfaceTitleDelegate,
        TerminalSurfaceFocusDelegate,
        TerminalSurfaceGridResizeDelegate,
        TerminalSurfaceOpenURLDelegate,
        TerminalSurfaceClipboardConfirmationDelegate,
        TerminalSurfaceSearchDelegate,
        TerminalSurfaceLifecycleDelegate
    {
        weak var owner: GhosttySessionController?

        init(owner: GhosttySessionController) {
            self.owner = owner
        }

        func terminalDidChangeTitle(_ title: String) {
            let trimmed = title.trimmingCharacters(in: .whitespacesAndNewlines)
            owner?.dynamicTitle = trimmed.isEmpty ? nil : trimmed
        }

        func terminalDidChangeFocus(_ focused: Bool) {
            if focused {
                owner?.hasUnreadActivity = false
                owner?.onFocusRequested?()
            }
        }

        func terminalDidResize(_ size: TerminalGridMetrics) {
            owner?.cols = Int(max(1, size.columns))
            owner?.rows = Int(max(1, size.rows))
            owner?.terminalView.pathLinks.grid = size
        }

        func terminalDidRequestOpenURL(_ url: String, kind: TerminalOpenURLKind) {
            if let parsed = URL(string: url) {
                NSWorkspace.shared.open(parsed)
            }
        }

        func terminalDidRequestClipboardConfirmation(_ request: TerminalClipboardConfirmationRequest) {
            // Allow standard user paste seamlessly
            request.respond(allow: true)
        }

        func terminalDidAttachSurface(_ surface: TerminalSurface) {
            owner?.terminalView.pathLinks.surface = surface
        }

        func terminalDidDetachSurface() {
            owner?.terminalView.pathLinks.surface = nil
        }

        func terminalDidStartSearch(needle: String?) {
            owner?.presentSearch(needle: needle)
        }

        func terminalDidEndSearch() {
            owner?.handleSearchEnded()
        }

        func terminalDidUpdateSearchTotal(_ total: Int?) {
            owner?.handleSearchTotal(total)
        }

        func terminalDidUpdateSearchSelected(_ selected: Int?) {
            owner?.handleSearchSelected(selected)
        }
    }
}

/// Feeds one session's output to an `OSC7WorkingDirectoryParser` from the PTY's read thread.
private final class WorkingDirectoryTracker: @unchecked Sendable {
    private let lock = NSLock()
    private var parser = OSC7WorkingDirectoryParser()

    func consume(_ data: Data) -> String? {
        lock.lock()
        defer { lock.unlock() }
        return parser.consume(data)
    }
}
