import AppKit
import ZDMCPTermCore
import SwiftUI

struct MainWindowView: View {
    @Bindable var coordinator: AppCoordinator
    @State private var columnVisibility: NavigationSplitViewVisibility = .all
    @State private var terminalAreaWindowFrame: CGRect = .zero
    @State private var specialKeysAnchorMinX: CGFloat = 0
    @State private var specialKeysWidth: CGFloat = 190

    var body: some View {
        NavigationSplitView(columnVisibility: $columnVisibility) {
            SidebarView(coordinator: coordinator)
                .navigationSplitViewColumnWidth(min: 230, ideal: 268, max: 360)
        } detail: {
            ZStack(alignment: .topTrailing) {
                HStack(spacing: 0) {
                    workspaceDetailColumn
                    if coordinator.isShowingActivityDrawer {
                        Divider()
                        MCPActivityDrawerView(coordinator: coordinator)
                            .frame(width: 310)
                            .transition(.move(edge: .trailing))
                    }
                }

                // Independent floating approval queues (Special Key approvals vs MCP command approvals)
                if !coordinator.specialKeyApprovalManager.pendingRequests.isEmpty
                    || !coordinator.approvalManager.pendingRequests.isEmpty
                {
                    VStack(alignment: .trailing, spacing: 12) {
                        if !coordinator.specialKeyApprovalManager.pendingRequests.isEmpty {
                            SpecialKeyApprovalOverlayView(coordinator: coordinator)
                        }
                        if !coordinator.approvalManager.pendingRequests.isEmpty {
                            MCPApprovalOverlayView(coordinator: coordinator)
                        }
                    }
                    .padding(16)
                    .transition(.move(edge: .top).combined(with: .opacity))
                    .zIndex(100)
                }
            }
            .animation(.easeInOut(duration: 0.18), value: coordinator.isShowingActivityDrawer)
            .animation(.spring(response: 0.28, dampingFraction: 0.85), value: coordinator.approvalManager.pendingRequests.count)
            .animation(.spring(response: 0.28, dampingFraction: 0.85), value: coordinator.specialKeyApprovalManager.pendingRequests.count)
        }
        .toolbar {
            ToolbarItemGroup(placement: .navigation) {
                Button {
                    coordinator.presentNewProfileSheet(inGroupId: coordinator.activeGroupId)
                } label: {
                    Label(L10n.tr("toolbar.new_terminal"), systemImage: "plus")
                }
                .help(L10n.tr("toolbar.new_terminal.help"))
            }

            ToolbarItemGroup(placement: .primaryAction) {
                Button {
                    coordinator.splitFocusedPane(axis: .horizontal)
                } label: {
                    Label(L10n.tr("toolbar.split_right"), systemImage: "rectangle.split.2x1")
                }
                .help(L10n.tr("toolbar.split_right.help"))
                .disabled(coordinator.selectedTab == nil)

                Button {
                    coordinator.splitFocusedPane(axis: .vertical)
                } label: {
                    Label(L10n.tr("toolbar.split_down"), systemImage: "rectangle.split.1x2")
                }
                .help(L10n.tr("toolbar.split_down.help"))
                .disabled(coordinator.selectedTab == nil)

                Button {
                    coordinator.toggleBroadcastBar()
                } label: {
                    Label(L10n.tr("toolbar.broadcast"), systemImage: "antenna.radiowaves.left.and.right")
                }
                .tint(coordinator.isShowingBroadcastBar ? .orange : nil)
                .help(L10n.tr("toolbar.broadcast.help"))

                Button {
                    coordinator.isShowingThemeSettings = true
                } label: {
                    Label(L10n.tr("toolbar.appearance"), systemImage: "paintpalette")
                }
                .help(L10n.tr("toolbar.appearance.help"))

                Button {
                    coordinator.isShowingActivityDrawer.toggle()
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "waveform.path.ecg.rectangle")
                        if !coordinator.approvalManager.pendingRequests.isEmpty {
                            Text("\(coordinator.approvalManager.pendingRequests.count)")
                                .font(.caption2.bold())
                                .padding(.horizontal, 5)
                                .padding(.vertical, 1)
                                .background(Color.orange)
                                .foregroundStyle(.white)
                                .clipShape(Capsule())
                        }
                    }
                }
                .help(L10n.tr("toolbar.activity_log.help"))

                Button {
                    coordinator.isShowingMCPSettings = true
                } label: {
                    mcpToolbarBadge
                }
                .help(L10n.tr("toolbar.mcp_settings.help"))
            }

            if #available(macOS 26.0, *) {
                ToolbarItem(placement: .primaryAction) {
                    centeredSpecialKeysToolbarItem
                }
                .sharedBackgroundVisibility(.hidden)
            } else {
                ToolbarItem(placement: .primaryAction) {
                    centeredSpecialKeysToolbarItem
                }
            }

            ToolbarItemGroup(placement: .primaryAction) {
                Spacer()
            }
        }
        .sheet(item: $coordinator.editingProfileSheet) { req in
            ProfileEditorSheet(
                coordinator: coordinator,
                existingProfile: req.existingProfile,
                defaultGroupId: req.defaultGroupId
            )
        }
        .sheet(item: $coordinator.editingGroupSheet) { req in
            GroupEditorSheet(
                coordinator: coordinator,
                existingGroup: req.existingGroup
            )
        }
        .sheet(isPresented: $coordinator.isShowingSSHImport) {
            SSHConfigImportSheet(coordinator: coordinator)
        }
        .sheet(isPresented: $coordinator.isShowingMCPSettings) {
            MCPSettingsSheet(coordinator: coordinator)
        }
        .sheet(isPresented: $coordinator.isShowingThemeSettings) {
            ThemeSettingsSheet(coordinator: coordinator)
        }
        .sheet(isPresented: $coordinator.isShowingSpecialKeysSheet) {
            SpecialKeysSheet(coordinator: coordinator)
        }
        .sheet(item: $coordinator.remoteUploadRequest) { req in
            RemoteUploadSheet(coordinator: coordinator, request: req)
        }
        .sheet(item: $coordinator.backupSheetRequest) { req in
            WorkspaceBackupSheet(
                coordinator: coordinator,
                initialTab: req.initialTab,
                preselectedGroupNames: req.preselectedGroupNames
            )
        }
        .alert(L10n.tr("common.notice"), isPresented: Binding(
            get: { coordinator.alertMessage != nil },
            set: { if !$0 { coordinator.alertMessage = nil } }
        )) {
            Button(L10n.tr("common.ok"), role: .cancel) { coordinator.alertMessage = nil }
        } message: {
            Text(coordinator.alertMessage ?? "")
        }
        .alert(L10n.tr("backup.reset.confirm_title"), isPresented: $coordinator.isShowingResetInventoryConfirm) {
            Button(L10n.tr("common.cancel"), role: .cancel) {}
            Button(L10n.tr("backup.reset.confirm_action"), role: .destructive) {
                do {
                    _ = try coordinator.resetTerminalsToDefaults()
                } catch {
                    coordinator.alertMessage = error.localizedDescription
                }
            }
        } message: {
            Text(L10n.tr("backup.reset.confirm_message", coordinator.store.groups.count, coordinator.store.profiles.count))
        }
    }

    @ViewBuilder
    private var workspaceDetailColumn: some View {
        VStack(spacing: 0) {
            TabBarView(coordinator: coordinator)

            if coordinator.isShowingBroadcastBar && coordinator.isLiveKeystrokeBroadcastEnabled {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill")
                    let groupName = coordinator.broadcastTargetGroupId.flatMap { coordinator.store.group(byId: $0)?.name } ?? ""
                    Text(L10n.tr("main.live_broadcast_banner", groupName, coordinator.broadcastSelectedProfiles.count))
                        .font(.caption.weight(.semibold))
                    Spacer()
                    Button(L10n.tr("common.stop")) {
                        coordinator.isLiveKeystrokeBroadcastEnabled = false
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.mini)
                    .tint(.black.opacity(0.35))
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .background(Color.orange)
                .foregroundStyle(.white)
            }

            Divider()

            if let tab = coordinator.selectedTab {
                SplitPaneView(
                    coordinator: coordinator,
                    tabId: tab.id,
                    node: tab.rootNode,
                    focusedPaneId: tab.focusedPaneId
                )
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(Color(hex: coordinator.sessionManager.currentBackgroundHex))
            } else {
                emptyWorkspaceView
            }

            if coordinator.isShowingBroadcastBar {
                Divider()
                BroadcastBarView(coordinator: coordinator)
            }
        }
        .background(
            WindowFrameTracker { frame in
                if abs(terminalAreaWindowFrame.minX - frame.minX) > 0.5
                    || abs(terminalAreaWindowFrame.width - frame.width) > 0.5
                {
                    terminalAreaWindowFrame = frame
                }
            }
        )
    }

    private var emptyWorkspaceView: some View {
        let currentGroup = coordinator.activeGroup
        let groupProfiles = currentGroup.map { coordinator.store.profiles(in: $0.id) } ?? []

        return VStack(spacing: 14) {
            Image(systemName: currentGroup?.iconName ?? "terminal")
                .font(.system(size: 42))
                .foregroundStyle(currentGroup.map { Color(hex: $0.accentColor) } ?? .secondary)
            Text(
                currentGroup != nil
                    ? L10n.tr("main.empty.group_title", currentGroup!.name)
                    : L10n.tr("main.empty.title")
            )
            .font(.title3.weight(.semibold))
            Text(L10n.tr("main.empty.subtitle"))
                .font(.callout)
                .foregroundStyle(.secondary)
            HStack(spacing: 10) {
                if let currentGroup, !groupProfiles.isEmpty {
                    Button(L10n.tr("main.empty.open_all", currentGroup.name, groupProfiles.count)) {
                        coordinator.openAllInGroup(currentGroup)
                    }
                    .buttonStyle(.borderedProminent)
                }

                Button(L10n.tr("main.empty.new_terminal")) {
                    coordinator.presentNewProfileSheet(inGroupId: coordinator.activeGroupId)
                }
                .buttonStyle(.bordered)

                Button(L10n.tr("main.empty.import_ssh")) {
                    coordinator.isShowingSSHImport = true
                }
                .buttonStyle(.bordered)

                Button(L10n.tr("main.empty.import_terminals")) {
                    coordinator.presentImportTerminalsSheet()
                }
                .buttonStyle(.bordered)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Color(nsColor: .windowBackgroundColor))
    }

    @ViewBuilder
    private var mcpToolbarBadge: some View {
        HStack(spacing: 5) {
            Circle()
                .fill(mcpDotColor)
                .frame(width: 7, height: 7)
            switch coordinator.mcpServerState {
            case .running(let port):
                Text(L10n.tr("toolbar.mcp_running", Int(port)))
                    .font(.caption.monospacedDigit().weight(.medium))
            case .stopped:
                Text(L10n.tr("toolbar.mcp_stopped"))
                    .font(.caption)
            case .failed:
                Text(L10n.tr("toolbar.mcp_failed"))
                    .font(.caption)
                    .foregroundStyle(.red)
            }
        }
    }

    private var mcpDotColor: Color {
        switch coordinator.mcpServerState {
        case .running: Color(hex: "#34D399")
        case .stopped: Color.secondary
        case .failed: Color(hex: "#F87171")
        }
    }

    private var specialKeysLeadingOffset: CGFloat {
        guard terminalAreaWindowFrame.width > 0, specialKeysAnchorMinX > 0, specialKeysWidth > 0 else {
            return 0
        }
        let terminalCenterX = terminalAreaWindowFrame.midX
        let desiredMinX = terminalCenterX - (specialKeysWidth / 2.0)
        let idealGap = desiredMinX - specialKeysAnchorMinX
        let maxGapBeforeRightEdge = max(0, terminalAreaWindowFrame.maxX - specialKeysAnchorMinX - specialKeysWidth - 12)
        return max(0, min(idealGap, maxGapBeforeRightEdge))
    }

    private var centeredSpecialKeysToolbarItem: some View {
        HStack(spacing: 0) {
            Color.clear
                .frame(width: 1, height: 22)
                .background(
                    WindowFrameTracker(recheckKey: terminalAreaWindowFrame) { frame in
                        if frame.minX > 0 && abs(specialKeysAnchorMinX - frame.minX) > 0.5 {
                            specialKeysAnchorMinX = frame.minX
                        }
                    }
                )

            Color.clear
                .frame(width: specialKeysLeadingOffset, height: 22)

            specialKeysToolbarGroup
                .background(
                    WindowFrameTracker(recheckKey: terminalAreaWindowFrame) { frame in
                        if frame.width > 0 && abs(specialKeysWidth - frame.width) > 0.5 {
                            specialKeysWidth = frame.width
                        }
                    }
                )
        }
    }

    private var specialKeysToolbarGroup: some View {
        HStack(spacing: 3) {
            ForEach(coordinator.specialKeyStore.slots) { slot in
                specialKeyToolbarButton(slot)
            }

            Divider()
                .frame(height: 14)
                .padding(.horizontal, 2)

            Button {
                coordinator.presentSpecialKeysSheet()
            } label: {
                HStack(spacing: 3) {
                    Image(systemName: "key.horizontal")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(
                            coordinator.specialKeyApprovalManager.pendingRequests.isEmpty ? .secondary : Color.indigo
                        )
                    if !coordinator.specialKeyApprovalManager.pendingRequests.isEmpty {
                        Text("\(coordinator.specialKeyApprovalManager.pendingRequests.count)")
                            .font(.system(size: 9, weight: .bold))
                            .padding(.horizontal, 4)
                            .padding(.vertical, 1)
                            .background(Color.indigo)
                            .foregroundStyle(.white)
                            .clipShape(Capsule())
                    }
                }
                .frame(minWidth: 24, minHeight: 22)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(L10n.tr("toolbar.special_keys.help"))
        }
        .padding(.horizontal, 6)
        .padding(.vertical, 3)
        .background(
            RoundedRectangle(cornerRadius: 7)
                .fill(Color(nsColor: .controlBackgroundColor).opacity(0.65))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 7)
                .stroke(Color.primary.opacity(0.1), lineWidth: 1)
        )
    }

    private func specialKeyToolbarButton(_ slot: SpecialKeySlot) -> some View {
        let isConfigured = slot.isConfigured
        let activeGrant = coordinator.specialKeyStore.activeGrant(forSlot: slot.slot)
        let isFlashing = coordinator.lastTriggeredSpecialKeySlot == slot.slot
        let shortLabel = slot.trimmedLabel.isEmpty ? "" : String(slot.trimmedLabel.prefix(8))

        return Button {
            coordinator.triggerSpecialKey(slot: slot.slot)
        } label: {
            HStack(spacing: 4) {
                Image(systemName: isFlashing ? "checkmark" : "key.fill")
                    .font(.system(size: 9, weight: .semibold))
                    .foregroundStyle(
                        isFlashing
                            ? Color(hex: "#34D399")
                            : (isConfigured ? Color.accentColor : Color.secondary.opacity(0.65))
                    )

                Text(shortLabel.isEmpty ? "K\(slot.slot)" : "\(slot.slot)·\(shortLabel)")
                    .font(.system(size: 11, weight: isConfigured ? .semibold : .regular, design: .rounded))
                    .foregroundStyle(isConfigured ? .primary : .secondary)
                    .lineLimit(1)

                if let activeGrant {
                    if activeGrant.expiresAt != nil {
                        TimelineView(.periodic(from: .now, by: 10)) { context in
                            if activeGrant.isActive(at: context.date) {
                                RoundedRectangle(cornerRadius: 1.5)
                                    .fill(Color(hex: "#34D399"))
                                    .frame(width: 6, height: 6)
                                    .help(L10n.tr("badge.special_key.granted", slot.slot, activeGrant.statusDescription(at: context.date)))
                            }
                        }
                    } else {
                        RoundedRectangle(cornerRadius: 1.5)
                            .fill(Color(hex: "#34D399"))
                            .frame(width: 6, height: 6)
                            .help(L10n.tr("badge.special_key.granted", slot.slot, activeGrant.statusDescription()))
                    }
                }
            }
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .background(
                RoundedRectangle(cornerRadius: 5)
                    .fill(
                        isFlashing
                            ? Color(hex: "#34D399").opacity(0.2)
                            : (isConfigured ? Color.accentColor.opacity(0.13) : Color.clear)
                    )
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(specialKeyHelpText(slot, activeGrant: activeGrant))
        .contextMenu {
            if isConfigured {
                Button(L10n.tr("ctx.send_to_terminal")) {
                    coordinator.triggerSpecialKey(slot: slot.slot)
                }
            }
            Button(L10n.tr("common.edit_ellipsis")) {
                coordinator.presentSpecialKeysSheet(focusSlot: slot.slot)
            }
            if activeGrant != nil {
                Button(L10n.tr("ctx.revoke_mcp_grant")) {
                    coordinator.specialKeyStore.revokeMCPGrant(forSlot: slot.slot)
                }
            }
            if isConfigured {
                Divider()
                Button(L10n.tr("common.clear"), role: .destructive) {
                    coordinator.specialKeyStore.clear(slot: slot.slot)
                }
            }
        }
    }

    private func specialKeyHelpText(_ slot: SpecialKeySlot, activeGrant: SpecialKeyGrant?) -> String {
        guard slot.isConfigured else {
            return L10n.tr("toolbar.special_key.unconfigured.help", slot.slot)
        }
        var parts = [L10n.tr("toolbar.special_key.configured.help", slot.slot, slot.displayName, slot.slot)]
        if slot.appendEnter {
            parts.append(L10n.tr("toolbar.special_key.enter_tag"))
        }
        if let activeGrant {
            parts.append("MCP \(activeGrant.statusDescription())")
        }
        return parts.joined(separator: " · ")
    }
}

/// Tracks an NSView's frame in NSWindow coordinates across window resizes, sidebar drags, and layout passes.
private struct WindowFrameTracker: NSViewRepresentable {
    var recheckKey: CGRect = .zero
    let onFrameChange: (CGRect) -> Void

    func makeNSView(context: Context) -> TrackingNSView {
        let view = TrackingNSView()
        view.onFrameChange = onFrameChange
        return view
    }

    func updateNSView(_ nsView: TrackingNSView, context: Context) {
        nsView.onFrameChange = onFrameChange
        nsView.reportFrameIfNeeded()
        DispatchQueue.main.async {
            nsView.reportFrameIfNeeded()
        }
    }

    final class TrackingNSView: NSView {
        var onFrameChange: ((CGRect) -> Void)?
        private var lastReported: CGRect = .zero

        override init(frame frameRect: NSRect) {
            super.init(frame: frameRect)
            postsFrameChangedNotifications = true
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) {
            fatalError("init(coder:) has not been implemented")
        }

        override func viewWillMove(toWindow newWindow: NSWindow?) {
            NotificationCenter.default.removeObserver(self)
            super.viewWillMove(toWindow: newWindow)
        }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            NotificationCenter.default.removeObserver(self)

            if let window {
                NotificationCenter.default.addObserver(
                    self,
                    selector: #selector(handleGeometryNotification),
                    name: NSWindow.didResizeNotification,
                    object: window
                )
            }
            NotificationCenter.default.addObserver(
                self,
                selector: #selector(handleGeometryNotification),
                name: NSView.frameDidChangeNotification,
                object: self
            )
            reportFrameIfNeeded()
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) { [weak self] in
                self?.reportFrameIfNeeded()
            }
        }

        @objc private func handleGeometryNotification() {
            reportFrameIfNeeded()
        }

        override func layout() {
            super.layout()
            reportFrameIfNeeded()
        }

        func reportFrameIfNeeded() {
            guard window != nil else { return }
            let frameInWindow = convert(bounds, to: nil)
            guard frameInWindow.width > 0 || frameInWindow.height > 0 else { return }
            if abs(lastReported.minX - frameInWindow.minX) > 0.5
                || abs(lastReported.width - frameInWindow.width) > 0.5
            {
                lastReported = frameInWindow
                let callback = onFrameChange
                DispatchQueue.main.async {
                    callback?(frameInWindow)
                }
            }
        }
    }
}
