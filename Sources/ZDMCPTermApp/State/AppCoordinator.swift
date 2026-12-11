import AppKit
import Foundation
import ZDMCPTermCore
import Observation

@MainActor
@Observable
final class AppCoordinator {
    let store: WorkspaceStore
    let sessionManager: SessionManager
    let approvalManager: MCPApprovalManager
    let specialKeyStore: SpecialKeyStore
    let specialKeyApprovalManager: SpecialKeyApprovalManager
    let toolRouter: MCPToolRouter
    let mcpServer: MCPHTTPServer

    // Per-group workspace tabs & split pane state
    var tabsByGroup: [UUID: [WorkspaceTab]] = [:]
    var selectedTabIdByGroup: [UUID: UUID] = [:]
    var selectedGroupId: UUID?
    var sidebarSearchText: String = ""

    // MCP Server status & auth
    var mcpAuthConfig: MCPAuthConfig
    var mcpServerState: MCPHTTPServerState = .stopped

    // Group Broadcast state
    var isShowingBroadcastBar: Bool = false
    var broadcastTargetGroupId: UUID?
    var broadcastExcludedProfileIds: Set<UUID> = []
    var broadcastCommandText: String = ""
    var isLiveKeystrokeBroadcastEnabled: Bool = false

    // UI Drawers, Sheets & Alerts
    var isShowingActivityDrawer: Bool = false
    var isShowingMCPSettings: Bool = false
    var isShowingThemeSettings: Bool = false
    var isShowingSSHImport: Bool = false
    var isShowingSpecialKeysSheet: Bool = false
    var focusedSpecialKeySlot: Int?
    var lastTriggeredSpecialKeySlot: Int?
    var editingProfileSheet: ProfileSheetRequest?
    var editingGroupSheet: GroupSheetRequest?
    var backupSheetRequest: BackupSheetRequest?
    var remoteUploadRequest: RemoteUploadRequest?
    var isShowingResetInventoryConfirm: Bool = false
    var alertMessage: String?

    private var hasBootstrapped = false
    private var specialKeyFlashTask: Task<Void, Never>?

    struct ProfileSheetRequest: Identifiable {
        let id = UUID()
        let existingProfile: TerminalProfile?
        let defaultGroupId: UUID?
    }

    struct GroupSheetRequest: Identifiable {
        let id = UUID()
        let existingGroup: TerminalGroup?
    }

    /// Files dropped on an SSH session that the user chose to upload to its host.
    struct RemoteUploadRequest: Identifiable {
        let id = UUID()
        let sessionId: UUID
        let files: [URL]
    }

    struct BackupSheetRequest: Identifiable {
        let id = UUID()
        let initialTab: WorkspaceBackupSheet.Tab
        let preselectedGroupNames: Set<String>?
    }

    init() {
        let store = WorkspaceStore()
        let sessionManager = SessionManager(appearance: store.appearance)
        let approvalManager = MCPApprovalManager()
        let specialKeyStore = SpecialKeyStore()
        let specialKeyApprovalManager = SpecialKeyApprovalManager()
        let router = MCPToolRouter(
            store: store,
            sessionManager: sessionManager,
            approvalManager: approvalManager,
            specialKeyStore: specialKeyStore,
            specialKeyApprovalManager: specialKeyApprovalManager
        )
        let auth = MCPAuthStore.loadOrCreate(port: store.securityPolicy.serverPort)
        let server = MCPHTTPServer(
            router: router,
            authToken: auth.token,
            requireAuthToken: store.securityPolicy.requireAuthToken
        )

        self.store = store
        self.sessionManager = sessionManager
        self.approvalManager = approvalManager
        self.specialKeyStore = specialKeyStore
        self.specialKeyApprovalManager = specialKeyApprovalManager
        self.toolRouter = router
        self.mcpAuthConfig = auth
        self.mcpServer = server
        self.selectedGroupId = store.groups.first?.id
        self.broadcastTargetGroupId = store.groups.first?.id

        L10n.setLanguage(store.appearance.language)
        wireCallbacks()
    }

    private func wireCallbacks() {
        sessionManager.focusedSessionProvider = { [weak self] in
            self?.focusedSessionId
        }

        sessionManager.onOpenTabRequested = { [weak self] sessionId, profile, focusTab in
            self?.ensureTabShowing(sessionId: sessionId, profile: profile, focus: focusTab)
        }

        sessionManager.onCloseSessionRequested = { [weak self] sessionId in
            self?.removeAllPanes(forSessionId: sessionId)
        }

        sessionManager.onSessionFocused = { [weak self] sessionId in
            self?.syncFocusFromTerminal(sessionId: sessionId)
        }

        sessionManager.onUserKeystroke = { [weak self] sourceSessionId, data in
            self?.mirrorLiveBroadcastKeystroke(from: sourceSessionId, data: data)
        }

        sessionManager.onRemoteUploadRequested = { [weak self] sessionId, files in
            self?.remoteUploadRequest = RemoteUploadRequest(sessionId: sessionId, files: files)
        }

        store.onInventoryImported = { [weak self] result in
            guard let self else { return }
            for removedId in result.removedProfileIds {
                self.sessionManager.closeSessions(for: removedId)
            }
            for moved in result.movedProfiles {
                self.reconcileProfileGroupChange(
                    profileId: moved.profileId,
                    oldGroupId: moved.oldGroupId,
                    newGroupId: moved.newGroupId
                )
            }
            for profile in self.store.profiles {
                self.sessionManager.updateProfileName(profile.uniqueName, forProfileId: profile.id)
            }
            if let currentSelected = self.selectedGroupId, self.store.group(byId: currentSelected) == nil {
                self.selectedGroupId = self.store.groups.first?.id
            } else if self.selectedGroupId == nil {
                self.selectedGroupId = self.store.groups.first?.id
            }
            if self.tabsByGroup.values.allSatisfy(\.isEmpty),
               let initial = self.store.profile(named: "local-main") ?? self.store.profiles.first(where: { $0.kind == .local })
            {
                self.openProfileInTab(initial)
            }
        }

        approvalManager.onApprovalRequested = { [weak self] request in
            guard let self else { return }
            self.sessionManager.setApprovalWaiting(true, forProfileId: request.targetTerminalId)
            if !NSApp.isActive {
                NSApp.requestUserAttention(.criticalRequest)
            }
            if self.store.securityPolicy.notifyOnApproval {
                ApprovalNotificationService.shared.notifyMCPApproval(
                    request,
                    pendingCount: self.totalPendingApprovalCount
                )
            } else {
                ApprovalNotificationService.shared.updateDockBadge(pendingCount: self.totalPendingApprovalCount)
            }
        }

        approvalManager.onApprovalResolved = { [weak self] request, _ in
            guard let self else { return }
            self.syncApprovalWaitingState(forProfileId: request.targetTerminalId)
            ApprovalNotificationService.shared.dismissNotification(
                forRequestId: request.id,
                pendingCount: self.totalPendingApprovalCount
            )
        }

        specialKeyApprovalManager.onApprovalRequested = { [weak self] request in
            guard let self else { return }
            self.sessionManager.setApprovalWaiting(true, forProfileId: request.targetTerminalId)
            if !NSApp.isActive {
                NSApp.requestUserAttention(.criticalRequest)
            }
            if self.store.securityPolicy.notifyOnApproval {
                ApprovalNotificationService.shared.notifySpecialKeyApproval(
                    request,
                    pendingCount: self.totalPendingApprovalCount
                )
            } else {
                ApprovalNotificationService.shared.updateDockBadge(pendingCount: self.totalPendingApprovalCount)
            }
        }

        specialKeyApprovalManager.onApprovalResolved = { [weak self] request, _ in
            guard let self else { return }
            self.syncApprovalWaitingState(forProfileId: request.targetTerminalId)
            ApprovalNotificationService.shared.dismissNotification(
                forRequestId: request.id,
                pendingCount: self.totalPendingApprovalCount
            )
        }

        mcpServer.onStateChange = { [weak self] state in
            Task { @MainActor [weak self] in
                self?.mcpServerState = state
            }
        }
    }

    func bootstrapIfNeeded() {
        guard !hasBootstrapped else { return }
        hasBootstrapped = true

        ApprovalNotificationService.shared.configure { [weak self] profileId in
            self?.focusTerminalForApproval(profileId: profileId)
        }

        if store.securityPolicy.autoStartServer {
            startMCPServer()
        }

        // Open the first local terminal automatically so the user lands in a live shell immediately
        if tabsByGroup.values.allSatisfy(\.isEmpty),
           let initial = store.profiles.first(where: { $0.kind == .local }) ?? store.profiles.first
        {
            openProfileInTab(initial)
        }
    }

    var totalPendingApprovalCount: Int {
        approvalManager.pendingRequests.count + specialKeyApprovalManager.pendingRequests.count
    }

    func focusTerminalForApproval(profileId: UUID?) {
        guard let profileId, let profile = store.profile(byId: profileId) else { return }
        selectedGroupId = profile.groupId
        if let activeSession = sessionManager.controllers(forProfileId: profileId).first {
            ensureTabShowing(sessionId: activeSession.sessionId, profile: profile, focus: true)
        }
    }

    // MARK: - MCP Server Controls

    func startMCPServer() {
        let port = store.securityPolicy.serverPort
        mcpAuthConfig = MCPAuthStore.loadOrCreate(port: port)
        mcpServer.updateAuth(token: mcpAuthConfig.token, requireAuthToken: store.securityPolicy.requireAuthToken)
        do {
            try mcpServer.start(port: port)
        } catch {
            mcpServerState = .failed(error.localizedDescription)
        }
    }

    func stopMCPServer() {
        mcpServer.stop()
    }

    func restartMCPServer() {
        stopMCPServer()
        startMCPServer()
    }

    func regenerateMCPToken() {
        mcpAuthConfig = MCPAuthStore.regenerateToken(port: store.securityPolicy.serverPort)
        mcpServer.updateAuth(token: mcpAuthConfig.token, requireAuthToken: store.securityPolicy.requireAuthToken)
    }

    func updateSecurityPolicy(_ policy: MCPSecurityPolicy) {
        let portChanged = store.securityPolicy.serverPort != policy.serverPort
        let authChanged = store.securityPolicy.requireAuthToken != policy.requireAuthToken
        store.securityPolicy = policy
        if authChanged {
            mcpServer.updateAuth(token: mcpAuthConfig.token, requireAuthToken: policy.requireAuthToken)
        }
        if portChanged {
            if case .running = mcpServerState {
                restartMCPServer()
            } else {
                mcpAuthConfig = MCPAuthStore.loadOrCreate(port: policy.serverPort)
            }
        }
    }

    func resolveApprovalOnce(_ request: MCPApprovalRequest) {
        approvalManager.approveOnce(requestId: request.id)
    }

    func resolveApprovalTemporarily(_ request: MCPApprovalRequest, minutes: Int? = nil) {
        approvalManager.approveTemporarily(
            requestId: request.id,
            minutes: minutes ?? store.securityPolicy.temporaryApprovalMinutes
        )
    }

    func resolveApprovalAlways(_ request: MCPApprovalRequest) {
        if let tid = request.targetTerminalId, var profile = store.profile(byId: tid) {
            profile.mcpAccess = .autoApprove
            try? store.updateProfile(profile)
        }
        approvalManager.approveAlways(requestId: request.id)
    }

    func resolveSpecialKeyApprovalOnce(_ request: SpecialKeyApprovalRequest) {
        specialKeyApprovalManager.approveOnce(requestId: request.id)
    }

    func resolveSpecialKeyApprovalForDuration(_ request: SpecialKeyApprovalRequest, minutes: Int) {
        specialKeyApprovalManager.approveForDuration(requestId: request.id, minutes: minutes)
    }

    func resolveSpecialKeyApprovalUntilExit(_ request: SpecialKeyApprovalRequest) {
        specialKeyApprovalManager.approveUntilAppExit(requestId: request.id)
    }

    func rejectSpecialKeyApproval(_ request: SpecialKeyApprovalRequest) {
        specialKeyApprovalManager.reject(requestId: request.id)
    }

    // MARK: - Ephemeral Special Keys (1..3)

    func presentSpecialKeysSheet(focusSlot: Int? = nil) {
        focusedSpecialKeySlot = focusSlot
        isShowingSpecialKeysSheet = true
    }

    /// Injects the registered special key (1..3) into the currently focused live terminal session.
    /// If the slot is empty, opens the Special Keys registration sheet focused on that slot.
    func triggerSpecialKey(slot: Int) {
        guard let keySlot = specialKeyStore.slot(slot), keySlot.isConfigured else {
            presentSpecialKeysSheet(focusSlot: slot)
            return
        }
        guard let sid = focusedSessionId,
              let ctrl = sessionManager.controller(forSessionId: sid),
              ctrl.status.isActive
        else {
            alertMessage = L10n.tr("special_keys.no_active_session_alert", slot, keySlot.displayName)
            return
        }
        guard let payload = specialKeyStore.payloadData(forSlot: slot) else { return }
        do {
            try sessionManager.sendInput(toSessionId: sid, data: payload)
            DispatchQueue.main.async {
                ctrl.focusInWindow()
            }
            flashTriggeredSpecialKey(slot)
        } catch {
            alertMessage = error.localizedDescription
        }
    }

    private func flashTriggeredSpecialKey(_ slot: Int) {
        specialKeyFlashTask?.cancel()
        lastTriggeredSpecialKeySlot = slot
        specialKeyFlashTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 850_000_000)
            guard !Task.isCancelled else { return }
            if self?.lastTriggeredSpecialKeySlot == slot {
                self?.lastTriggeredSpecialKeySlot = nil
            }
        }
    }

    func setMCPAccess(_ access: MCPAccessLevel, forProfileId profileId: UUID) {
        guard var profile = store.profile(byId: profileId) else { return }
        profile.mcpAccess = access
        try? store.updateProfile(profile)
    }

    func setMCPAccess(_ access: MCPAccessLevel, forGroupId groupId: UUID) {
        guard var group = store.group(byId: groupId) else { return }
        group.defaultMCPAccess = access
        try? store.updateGroup(group)
    }

    func rejectApproval(_ request: MCPApprovalRequest) {
        approvalManager.reject(requestId: request.id)
    }

    private func syncApprovalWaitingState(forProfileId profileId: UUID?) {
        guard let profileId else { return }
        let stillWaiting = approvalManager.pendingRequests.contains { $0.targetTerminalId == profileId }
            || specialKeyApprovalManager.pendingRequests.contains { $0.targetTerminalId == profileId }
        sessionManager.setApprovalWaiting(stillWaiting, forProfileId: profileId)
    }

    var helperBridgeBinaryPath: String {
        if let bundleHelper = Bundle.main.bundleURL
            .appendingPathComponent("Contents/Helpers/zdmcpterm-mcp").path as String?,
           FileManager.default.isExecutableFile(atPath: bundleHelper)
        {
            return bundleHelper
        }
        let releaseHelper = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
            .appendingPathComponent(".build/release/zdmcpterm-mcp").path
        if FileManager.default.isExecutableFile(atPath: releaseHelper) {
            return releaseHelper
        }
        return "/Applications/zdmcpterm.app/Contents/Helpers/zdmcpterm-mcp"
    }

    // MARK: - Appearance

    func updateAppearance(_ appearance: TerminalAppearance) {
        store.appearance = appearance
        L10n.setLanguage(appearance.language)
        sessionManager.applyAppearance(appearance)
    }

    func updateLanguage(_ language: AppLanguage) {
        var next = store.appearance
        next.language = language
        store.appearance = next
        L10n.setLanguage(language)
    }

    func adjustFontSize(delta: Double) {
        var next = store.appearance
        next.fontSize = min(max(next.fontSize + delta, 9.0), 32.0)
        updateAppearance(next)
    }

    func resetFontSize() {
        var next = store.appearance
        next.fontSize = 13.0
        updateAppearance(next)
    }

    // MARK: - Per-Group Tabs & Split Panes

    var activeGroupId: UUID? {
        if let selectedGroupId, store.group(byId: selectedGroupId) != nil {
            return selectedGroupId
        }
        return store.groups.first?.id
    }

    var activeGroup: TerminalGroup? {
        activeGroupId.flatMap { store.group(byId: $0) }
    }

    var activeGroupTabs: [WorkspaceTab] {
        guard let gid = activeGroupId else { return [] }
        return tabsByGroup[gid] ?? []
    }

    var selectedTab: WorkspaceTab? {
        guard let gid = activeGroupId, let groupTabs = tabsByGroup[gid], !groupTabs.isEmpty else {
            return nil
        }
        if let selId = selectedTabIdByGroup[gid], let found = groupTabs.first(where: { $0.id == selId }) {
            return found
        }
        return groupTabs.first
    }

    var focusedSessionId: UUID? {
        selectedTab?.focusedSessionId
    }

    func profile(forSessionId sessionId: UUID) -> TerminalProfile? {
        if let profileId = sessionManager.profileId(forSessionId: sessionId) {
            return store.profile(byId: profileId)
        }
        return store.profile(byId: sessionId)
    }

    func tab(byId tabId: UUID) -> WorkspaceTab? {
        for groupTabs in tabsByGroup.values {
            if let found = groupTabs.first(where: { $0.id == tabId }) {
                return found
            }
        }
        return nil
    }

    func selectGroup(_ groupId: UUID) {
        selectedGroupId = groupId
        if !isLiveKeystrokeBroadcastEnabled {
            broadcastTargetGroupId = groupId
            broadcastExcludedProfileIds.removeAll()
        }
        if let sid = selectedTab?.focusedSessionId,
           let ctrl = sessionManager.controller(forSessionId: sid)
        {
            DispatchQueue.main.async {
                ctrl.focusInWindow()
            }
        }
    }

    func selectTab(_ tabId: UUID) {
        guard let loc = locateTab(tabId) else { return }
        selectedGroupId = loc.groupId
        selectedTabIdByGroup[loc.groupId] = tabId
        if let sid = tabsByGroup[loc.groupId]?[loc.index].focusedSessionId,
           let ctrl = sessionManager.controller(forSessionId: sid)
        {
            DispatchQueue.main.async {
                ctrl.focusInWindow()
            }
        }
    }

    func moveSelectedGroup(offset: Int) {
        guard let gid = activeGroupId else { return }
        store.moveGroup(id: gid, offset: offset)
    }

    func moveProfile(id: UUID, toGroupId targetGroupId: UUID, beforeProfileId: UUID? = nil) {
        performProfileMove(id: id, toGroupId: targetGroupId) {
            store.moveProfile(id: id, toGroupId: targetGroupId, beforeProfileId: beforeProfileId)
        }
    }

    func moveProfile(id: UUID, toGroupId targetGroupId: UUID, afterProfileId: UUID) {
        performProfileMove(id: id, toGroupId: targetGroupId) {
            store.moveProfile(id: id, toGroupId: targetGroupId, afterProfileId: afterProfileId)
        }
    }

    private func performProfileMove(id: UUID, toGroupId targetGroupId: UUID, _ move: () -> Void) {
        let oldGroupId = store.profile(byId: id)?.groupId
        move()
        if let oldGroupId, oldGroupId != targetGroupId {
            reconcileProfileGroupChange(profileId: id, oldGroupId: oldGroupId, newGroupId: targetGroupId)
        }
    }

    func reconcileProfileGroupChange(profileId: UUID, oldGroupId: UUID, newGroupId: UUID) {
        guard oldGroupId != newGroupId, var oldTabs = tabsByGroup[oldGroupId] else { return }
        var movedTabs: [WorkspaceTab] = []
        oldTabs.removeAll { tab in
            let sessions = tab.rootNode.allSessionIds
            if !sessions.isEmpty && sessions.allSatisfy({ sessionManager.profileId(forSessionId: $0) == profileId }) {
                movedTabs.append(tab)
                return true
            }
            return false
        }
        guard !movedTabs.isEmpty else { return }
        tabsByGroup[oldGroupId] = oldTabs
        if let sel = selectedTabIdByGroup[oldGroupId], !oldTabs.contains(where: { $0.id == sel }) {
            selectedTabIdByGroup[oldGroupId] = oldTabs.last?.id
        }
        var destTabs = tabsByGroup[newGroupId] ?? []
        destTabs.append(contentsOf: movedTabs)
        tabsByGroup[newGroupId] = destTabs
        if selectedTabIdByGroup[newGroupId] == nil {
            selectedTabIdByGroup[newGroupId] = movedTabs.first?.id
        }
    }

    func deleteGroup(_ group: TerminalGroup) {
        guard store.groups.count > 1,
              let fallback = store.groups.first(where: { $0.id != group.id })
        else { return }
        let movingProfileIds = store.profiles(in: group.id).map(\.id)
        try? store.deleteGroup(id: group.id, moveProfilesTo: fallback.id)
        for pid in movingProfileIds {
            reconcileProfileGroupChange(profileId: pid, oldGroupId: group.id, newGroupId: fallback.id)
        }
        tabsByGroup.removeValue(forKey: group.id)
        selectedTabIdByGroup.removeValue(forKey: group.id)
        if selectedGroupId == group.id {
            selectedGroupId = fallback.id
        }
    }

    func openProfileInTab(_ profile: TerminalProfile, forceNew: Bool = false) {
        selectedGroupId = profile.groupId
        do {
            let sid = try sessionManager.openSession(for: profile, focusTab: true, forceNew: forceNew)
            if let ctrl = sessionManager.controller(forSessionId: sid) {
                DispatchQueue.main.async {
                    ctrl.focusInWindow()
                }
            }
        } catch {
            alertMessage = error.localizedDescription
        }
    }

    /// Always spawns a brand-new independent PTY/SSH session with its own unique `sessionId`
    /// so splitting the same host opens a clean separate shell without sidebar clutter.
    func openProfileInSplit(_ profile: TerminalProfile, axis: SplitAxis) {
        let gid = profile.groupId
        selectedGroupId = gid
        guard let activeTabIndex = selectedTabIndex(inGroup: gid) else {
            openProfileInTab(profile, forceNew: true)
            return
        }
        do {
            let ctrl = try sessionManager.createAndStartSession(for: profile)
            let newPaneId = UUID()
            var groupTabs = tabsByGroup[gid] ?? []
            var tab = groupTabs[activeTabIndex]
            tab.rootNode = tab.rootNode.splitting(
                paneId: tab.focusedPaneId,
                axis: axis,
                newPaneId: newPaneId,
                newSessionId: ctrl.sessionId
            )
            tab.focusedPaneId = newPaneId
            groupTabs[activeTabIndex] = tab
            tabsByGroup[gid] = groupTabs
            selectedTabIdByGroup[gid] = tab.id
            DispatchQueue.main.async {
                ctrl.focusInWindow()
            }
        } catch {
            alertMessage = error.localizedDescription
        }
    }

    func quickNewLocalTerminal() {
        let targetGroup = activeGroup ?? store.group(named: "Local") ?? store.groups.first!
        let suggested = NameValidator.suggestUniqueName(base: "local", existingProfiles: store.profiles)
        do {
            let profile = try store.createProfile(
                uniqueName: suggested,
                groupId: targetGroup.id,
                kind: .local
            )
            openProfileInTab(profile)
        } catch {
            alertMessage = error.localizedDescription
        }
    }

    /// Splits the currently focused pane by opening a fresh independent session to the SAME host/profile.
    /// Falls back to a new local shell if no pane is open.
    func splitFocusedPane(axis: SplitAxis) {
        if let sid = focusedSessionId, let currentProfile = profile(forSessionId: sid) {
            openProfileInSplit(currentProfile, axis: axis)
            return
        }
        quickNewLocalTerminal()
    }

    func focusPane(_ paneId: UUID, inTab tabId: UUID) {
        guard let loc = locateTab(tabId) else { return }
        selectedGroupId = loc.groupId
        selectedTabIdByGroup[loc.groupId] = tabId
        tabsByGroup[loc.groupId]?[loc.index].focusedPaneId = paneId
        if let sid = tabsByGroup[loc.groupId]?[loc.index].rootNode.sessionId(for: paneId) {
            sessionManager.controller(forSessionId: sid)?.focusInWindow()
        }
    }

    func focusNextPane() {
        navigatePane(offset: 1)
    }

    func focusPreviousPane() {
        navigatePane(offset: -1)
    }

    private func navigatePane(offset: Int) {
        guard let tab = selectedTab else { return }
        guard let nextPane = tab.rootNode.neighborPaneId(from: tab.focusedPaneId, offset: offset) else { return }
        focusPane(nextPane, inTab: tab.id)
    }

    func updateSplitRatio(splitId: UUID, ratio: Double, inTab tabId: UUID) {
        guard let loc = locateTab(tabId) else { return }
        tabsByGroup[loc.groupId]?[loc.index].rootNode =
            tabsByGroup[loc.groupId]![loc.index].rootNode.updatingRatio(splitId: splitId, ratio: ratio)
    }

    func closePane(_ paneId: UUID, inTab tabId: UUID, stopSessionIfUnreferenced: Bool = true) {
        guard let loc = locateTab(tabId), var groupTabs = tabsByGroup[loc.groupId] else { return }
        let removedSessionId = groupTabs[loc.index].rootNode.sessionId(for: paneId)
        if let updatedRoot = groupTabs[loc.index].rootNode.removing(paneId: paneId) {
            groupTabs[loc.index].rootNode = updatedRoot
            if groupTabs[loc.index].focusedPaneId == paneId, let firstPane = updatedRoot.allPaneIds.first {
                groupTabs[loc.index].focusedPaneId = firstPane
            }
            tabsByGroup[loc.groupId] = groupTabs
        } else {
            groupTabs.remove(at: loc.index)
            tabsByGroup[loc.groupId] = groupTabs
            if selectedTabIdByGroup[loc.groupId] == tabId {
                selectedTabIdByGroup[loc.groupId] = groupTabs.indices.contains(loc.index)
                    ? groupTabs[loc.index].id
                    : groupTabs.last?.id
            }
        }

        if stopSessionIfUnreferenced, let sid = removedSessionId, !isSessionDisplayedInAnyTab(sid) {
            sessionManager.closeSession(bySessionId: sid)
        }
    }

    func closeFocusedPane() {
        guard let tab = selectedTab else { return }
        closePane(tab.focusedPaneId, inTab: tab.id)
    }

    func closeTab(_ tabId: UUID) {
        guard let loc = locateTab(tabId), var groupTabs = tabsByGroup[loc.groupId] else { return }
        let sessionIds = groupTabs[loc.index].rootNode.allSessionIds
        groupTabs.remove(at: loc.index)
        tabsByGroup[loc.groupId] = groupTabs
        if selectedTabIdByGroup[loc.groupId] == tabId {
            selectedTabIdByGroup[loc.groupId] = groupTabs.indices.contains(loc.index)
                ? groupTabs[loc.index].id
                : groupTabs.last?.id
        }
        for sid in sessionIds where !isSessionDisplayedInAnyTab(sid) {
            sessionManager.closeSession(bySessionId: sid)
        }
    }

    func selectAdjacentTab(offset: Int) {
        guard let gid = activeGroupId,
              let groupTabs = tabsByGroup[gid],
              groupTabs.count > 1,
              let idx = selectedTabIndex(inGroup: gid)
        else { return }
        let nextIdx = (idx + offset + groupTabs.count) % groupTabs.count
        selectTab(groupTabs[nextIdx].id)
    }

    func selectTab(atIndex index: Int) {
        guard let gid = activeGroupId,
              let groupTabs = tabsByGroup[gid],
              groupTabs.indices.contains(index)
        else { return }
        selectTab(groupTabs[index].id)
    }

    func moveTab(fromId sourceId: UUID, beforeId targetId: UUID) {
        guard sourceId != targetId,
              let src = locateTab(sourceId),
              let dst = locateTab(targetId),
              src.groupId == dst.groupId,
              var groupTabs = tabsByGroup[src.groupId]
        else { return }
        let moving = groupTabs.remove(at: src.index)
        groupTabs.insert(moving, at: min(dst.index, groupTabs.count))
        tabsByGroup[src.groupId] = groupTabs
    }

    func clearFocusedTerminal() {
        guard let sid = focusedSessionId else { return }
        sessionManager.controller(forSessionId: sid)?.clearScreen()
    }

    func reconnectFocusedSession() {
        guard let sid = focusedSessionId else { return }
        reconnectSession(sessionId: sid)
    }

    func reconnectSession(sessionId: UUID) {
        if let ctrl = sessionManager.controller(forSessionId: sessionId),
           let prof = store.profile(byId: ctrl.profileId)
        {
            do {
                try sessionManager.reconnect(sessionId: sessionId, profile: prof)
                DispatchQueue.main.async {
                    ctrl.focusInWindow()
                }
            } catch {
                alertMessage = error.localizedDescription
            }
            return
        }
        if let prof = profile(forSessionId: sessionId) {
            reconnectProfile(prof)
        }
    }

    func startAutoReconnect(sessionId: UUID) {
        guard let ctrl = sessionManager.controller(forSessionId: sessionId),
              let prof = store.profile(byId: ctrl.profileId)
        else { return }
        sessionManager.startAutoReconnect(sessionId: sessionId, profile: prof)
    }

    func cancelAutoReconnect(sessionId: UUID) {
        sessionManager.cancelAutoReconnect(sessionId: sessionId)
    }

    func startAutoReconnect(profile: TerminalProfile) {
        if let disconnected = sessionManager.controllers(forProfileId: profile.id).first(where: { $0.status.isDisconnected }) {
            sessionManager.startAutoReconnect(sessionId: disconnected.sessionId, profile: profile)
            ensureTabShowing(sessionId: disconnected.sessionId, profile: profile, focus: true)
            return
        }
        reconnectProfile(profile)
    }

    // MARK: - Clipboard Menu Routing (Terminal + Text Fields)

    func handleCopyCommand() {
        if let termView = NSApp.keyWindow?.firstResponder as? ZDMCPTermTerminalView {
            _ = termView.copySelectedTextToPasteboard()
            return
        }
        if NSApp.sendAction(#selector(NSText.copy(_:)), to: nil, from: nil) {
            return
        }
        if let sid = focusedSessionId {
            _ = sessionManager.controller(forSessionId: sid)?.copySelectionToPasteboard()
        }
    }

    func handlePasteCommand() {
        if let termView = NSApp.keyWindow?.firstResponder as? ZDMCPTermTerminalView {
            termView.paste(nil)
            return
        }
        _ = NSApp.sendAction(#selector(NSText.paste(_:)), to: nil, from: nil)
    }

    func handleCutCommand() {
        _ = NSApp.sendAction(#selector(NSText.cut(_:)), to: nil, from: nil)
    }

    // MARK: - Find in Terminal

    private var focusedSessionController: GhosttySessionController? {
        focusedSessionId.flatMap { sessionManager.controller(forSessionId: $0) }
    }

    func showFindBar() {
        focusedSessionController?.presentSearch()
    }

    func findNextInFocusedTerminal() {
        guard let controller = focusedSessionController else { return }
        if controller.isSearchPresented, !controller.searchNeedle.isEmpty {
            controller.findNext()
        } else {
            controller.presentSearch()
        }
    }

    func findPreviousInFocusedTerminal() {
        guard let controller = focusedSessionController else { return }
        if controller.isSearchPresented, !controller.searchNeedle.isEmpty {
            controller.findPrevious()
        } else {
            controller.presentSearch()
        }
    }

    func handleSelectAllCommand() {
        if let termView = NSApp.keyWindow?.firstResponder as? ZDMCPTermTerminalView {
            termView.selectAll(nil)
            return
        }
        _ = NSApp.sendAction(#selector(NSText.selectAll(_:)), to: nil, from: nil)
    }

    func reconnectProfile(_ profile: TerminalProfile) {
        do {
            let sid = try sessionManager.reconnect(profile: profile)
            ensureTabShowing(sessionId: sid, profile: profile, focus: true)
        } catch {
            alertMessage = error.localizedDescription
        }
    }

    func disconnectProfile(_ profile: TerminalProfile) {
        sessionManager.closeSessions(for: profile.id)
    }

    func openAllInGroup(_ group: TerminalGroup) {
        for profile in store.profiles(in: group.id) {
            openProfileInTab(profile)
        }
    }

    func closeAllInGroup(_ group: TerminalGroup) {
        for profile in store.profiles(in: group.id) {
            sessionManager.closeSessions(for: profile.id)
        }
    }

    func deleteProfile(_ profile: TerminalProfile) {
        sessionManager.closeSessions(for: profile.id)
        store.deleteProfile(id: profile.id)
    }

    /// Renames the tab of a live session. Blank input restores the default title.
    func renameSession(_ sessionId: UUID, to title: String) {
        sessionManager.setCustomTitle(title, forSessionId: sessionId)
    }

    func tabTitle(for tab: WorkspaceTab) -> String {
        if let custom = tab.customTitle, !custom.isEmpty {
            return custom
        }
        let labels: [String] = tab.rootNode.allSessionIds.compactMap { sid in
            guard let prof = profile(forSessionId: sid) else { return nil }
            guard let ctrl = sessionManager.controller(forSessionId: sid) else { return prof.uniqueName }
            return ctrl.customTitle
                ?? LiveSessionSummary.defaultTitle(profileName: prof.uniqueName, sessionIndex: ctrl.sessionIndex)
        }
        if labels.isEmpty { return "Terminal" }
        if labels.count == 1 { return labels[0] }
        return "\(labels[0]) +\(labels.count - 1)"
    }

    // MARK: - Group Broadcast

    func toggleBroadcastBar(forGroupId groupId: UUID? = nil) {
        if let groupId {
            broadcastTargetGroupId = groupId
            broadcastExcludedProfileIds.removeAll()
            isShowingBroadcastBar = true
        } else {
            isShowingBroadcastBar.toggle()
            if isShowingBroadcastBar && broadcastTargetGroupId == nil {
                broadcastTargetGroupId = store.groups.first?.id
            }
            if !isShowingBroadcastBar {
                isLiveKeystrokeBroadcastEnabled = false
            }
        }
    }

    var broadcastEligibleProfiles: [TerminalProfile] {
        guard let gid = broadcastTargetGroupId else { return [] }
        return store.profiles(in: gid).filter { sessionManager.status(for: $0.id).isActive }
    }

    var broadcastSelectedProfiles: [TerminalProfile] {
        broadcastEligibleProfiles.filter { !broadcastExcludedProfileIds.contains($0.id) }
    }

    func sendGroupBroadcastCommand() {
        let cmd = broadcastCommandText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cmd.isEmpty else { return }
        let targets = broadcastSelectedProfiles
        guard !targets.isEmpty else { return }

        let payload = Data((cmd + "\r").utf8)
        for profile in targets {
            for ctrl in sessionManager.controllers(forProfileId: profile.id) where ctrl.status.isActive {
                try? sessionManager.sendInput(toSessionId: ctrl.sessionId, data: payload)
            }
        }
        broadcastCommandText = ""
    }

    private func mirrorLiveBroadcastKeystroke(from sourceSessionId: UUID, data: Data) {
        guard isShowingBroadcastBar, isLiveKeystrokeBroadcastEnabled else { return }
        // A click or a focus change in one terminal is not typing, and means nothing at the others' screens.
        guard !TerminalGeneratedInput.isOnlyPointerOrFocusReports(data) else { return }
        let targets = broadcastSelectedProfiles
        let targetProfileIds = Set(targets.map(\.id))
        guard let sourceProfileId = sessionManager.profileId(forSessionId: sourceSessionId),
              targetProfileIds.contains(sourceProfileId)
        else { return }

        for profile in targets {
            for ctrl in sessionManager.controllers(forProfileId: profile.id)
            where ctrl.status.isActive && ctrl.sessionId != sourceSessionId {
                try? sessionManager.sendInput(toSessionId: ctrl.sessionId, data: data)
            }
        }
    }

    // MARK: - Sheets

    func presentNewProfileSheet(inGroupId groupId: UUID? = nil) {
        editingProfileSheet = ProfileSheetRequest(
            existingProfile: nil,
            defaultGroupId: groupId ?? activeGroupId
        )
    }

    func presentEditProfileSheet(_ profile: TerminalProfile) {
        editingProfileSheet = ProfileSheetRequest(
            existingProfile: profile,
            defaultGroupId: profile.groupId
        )
    }

    func presentNewGroupSheet() {
        editingGroupSheet = GroupSheetRequest(existingGroup: nil)
    }

    func presentEditGroupSheet(_ group: TerminalGroup) {
        editingGroupSheet = GroupSheetRequest(existingGroup: group)
    }

    func presentExportTerminalsSheet(onlyGroupName: String? = nil) {
        let filter = onlyGroupName.map { Set([$0]) }
        backupSheetRequest = BackupSheetRequest(initialTab: .exportList, preselectedGroupNames: filter)
    }

    func presentImportTerminalsSheet() {
        backupSheetRequest = BackupSheetRequest(initialTab: .importList, preselectedGroupNames: nil)
    }

    @discardableResult
    func resetTerminalsToDefaults() throws -> String? {
        let (_, backupName) = try store.resetInventoryToDefaults(
            saveBackupSnapshot: true,
            enforceReadOnlyProtection: false
        )
        approvalManager.revokeTemporaryGrants()
        if let localGroup = store.group(named: "Local") {
            selectedGroupId = localGroup.id
        }
        if let localMain = store.profile(named: "local-main"),
           tabsByGroup.values.allSatisfy(\.isEmpty)
        {
            openProfileInTab(localMain)
        }
        return backupName
    }

    // MARK: - Private Tab Helpers

    private func locateTab(_ tabId: UUID) -> (groupId: UUID, index: Int)? {
        for (gid, groupTabs) in tabsByGroup {
            if let idx = groupTabs.firstIndex(where: { $0.id == tabId }) {
                return (gid, idx)
            }
        }
        return nil
    }

    private func selectedTabIndex(inGroup groupId: UUID) -> Int? {
        guard let groupTabs = tabsByGroup[groupId], !groupTabs.isEmpty else { return nil }
        if let selId = selectedTabIdByGroup[groupId],
           let idx = groupTabs.firstIndex(where: { $0.id == selId })
        {
            return idx
        }
        return 0
    }

    private func isSessionDisplayedInAnyTab(_ sessionId: UUID) -> Bool {
        tabsByGroup.values.contains { groupTabs in
            groupTabs.contains { $0.rootNode.allSessionIds.contains(sessionId) }
        }
    }

    private func ensureTabShowing(sessionId: UUID, profile: TerminalProfile, focus: Bool) {
        let groupId = profile.groupId

        // If this exact session is already displayed in any tab (e.g., split pane in its group), focus that tab/pane
        for (gid, groupTabs) in tabsByGroup {
            if let existingIdx = groupTabs.firstIndex(where: { $0.rootNode.allSessionIds.contains(sessionId) }) {
                if focus {
                    selectedGroupId = gid
                    selectedTabIdByGroup[gid] = groupTabs[existingIdx].id
                    if let paneId = groupTabs[existingIdx].rootNode.firstPaneId(for: sessionId) {
                        tabsByGroup[gid]?[existingIdx].focusedPaneId = paneId
                    }
                }
                return
            }
        }

        let newTab = WorkspaceTab(sessionId: sessionId)
        var groupTabs = tabsByGroup[groupId] ?? []
        groupTabs.append(newTab)
        tabsByGroup[groupId] = groupTabs
        if focus {
            selectedGroupId = groupId
            selectedTabIdByGroup[groupId] = newTab.id
        } else if selectedTabIdByGroup[groupId] == nil {
            selectedTabIdByGroup[groupId] = newTab.id
        }
    }

    private func removeAllPanes(forSessionId sessionId: UUID) {
        for gid in Array(tabsByGroup.keys) {
            guard let groupTabs = tabsByGroup[gid] else { continue }
            var remaining: [WorkspaceTab] = []
            for var tab in groupTabs {
                var dropped = false
                for paneId in tab.rootNode.allPaneIds where tab.rootNode.sessionId(for: paneId) == sessionId {
                    if let updated = tab.rootNode.removing(paneId: paneId) {
                        tab.rootNode = updated
                        if tab.focusedPaneId == paneId, let first = updated.allPaneIds.first {
                            tab.focusedPaneId = first
                        }
                    } else {
                        dropped = true
                        break
                    }
                }
                if !dropped {
                    remaining.append(tab)
                }
            }
            tabsByGroup[gid] = remaining
            if let sel = selectedTabIdByGroup[gid], !remaining.contains(where: { $0.id == sel }) {
                selectedTabIdByGroup[gid] = remaining.last?.id
            }
        }
    }

    private func syncFocusFromTerminal(sessionId: UUID) {
        guard let gid = activeGroupId,
              let idx = selectedTabIndex(inGroup: gid),
              let paneId = tabsByGroup[gid]?[idx].rootNode.firstPaneId(for: sessionId)
        else { return }
        tabsByGroup[gid]?[idx].focusedPaneId = paneId
    }
}
