import AppKit
import ZDMCPTermCore
import SwiftUI

struct TabBarView: View {
    @Bindable var coordinator: AppCoordinator

    @State private var renamingSessionId: UUID?
    @State private var renameText = ""

    var body: some View {
        HStack(spacing: 0) {
            if let group = coordinator.activeGroup {
                HStack(spacing: 5) {
                    Image(systemName: group.iconName)
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(Color(hex: group.accentColor))
                    Text(group.name)
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(Color(hex: group.accentColor))
                        .lineLimit(1)
                }
                .padding(.horizontal, 9)
                .padding(.vertical, 4)
                .background(Color(hex: group.accentColor).opacity(0.14))
                .clipShape(RoundedRectangle(cornerRadius: 6))
                .padding(.leading, 8)
                .padding(.trailing, 4)

                Divider()
                    .frame(height: 16)
                    .padding(.horizontal, 2)
            }

            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 4) {
                    ForEach(coordinator.activeGroupTabs) { tab in
                        TabItemView(
                            coordinator: coordinator,
                            tab: tab,
                            isSelected: coordinator.selectedTab?.id == tab.id,
                            onRename: { sessionId, currentTitle in
                                renameText = currentTitle
                                renamingSessionId = sessionId
                            }
                        )
                    }
                }
                .padding(.horizontal, 8)
                .padding(.vertical, 5)
            }

            Divider()
                .frame(height: 18)

            Button {
                coordinator.presentNewProfileSheet(inGroupId: coordinator.activeGroupId)
            } label: {
                Image(systemName: "plus")
                    .font(.caption.weight(.semibold))
                    .frame(width: 28, height: 24)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(L10n.tr("toolbar.new_terminal.help"))
            .padding(.horizontal, 4)
        }
        .frame(height: 36)
        .background(Color(nsColor: .windowBackgroundColor))
        .alert(
            L10n.tr("tab.rename.title"),
            isPresented: Binding(
                get: { renamingSessionId != nil },
                set: { if !$0 { renamingSessionId = nil } }
            )
        ) {
            TextField(L10n.tr("tab.rename.placeholder"), text: $renameText)
            Button(L10n.tr("tab.rename.confirm")) {
                if let sessionId = renamingSessionId {
                    coordinator.renameSession(sessionId, to: renameText)
                }
                renamingSessionId = nil
            }
            Button(L10n.tr("common.cancel"), role: .cancel) {
                renamingSessionId = nil
            }
        } message: {
            Text(L10n.tr("tab.rename.message"))
        }
    }
}

private struct TabItemView: View {
    @Bindable var coordinator: AppCoordinator
    let tab: WorkspaceTab
    let isSelected: Bool
    let onRename: (_ sessionId: UUID, _ currentTitle: String) -> Void

    @State private var isHovering = false
    @State private var isDropTargeted = false

    private var focusedController: GhosttySessionController? {
        tab.focusedSessionId.flatMap { coordinator.sessionManager.controller(forSessionId: $0) }
    }

    private var focusedProfile: TerminalProfile? {
        tab.focusedSessionId.flatMap { coordinator.profile(forSessionId: $0) }
    }

    private var status: TerminalSessionStatus {
        focusedController?.status ?? .idle
    }

    var body: some View {
        HStack(spacing: 5) {
            StatusIndicatorDot(status: status, size: 7)

            if let kind = focusedProfile?.kind {
                Image(systemName: kind == .ssh ? "server.rack" : "terminal")
                    .font(.system(size: 10))
                    .foregroundStyle(.secondary)
            }

            Text(coordinator.tabTitle(for: tab))
                .font(.caption.weight(isSelected ? .semibold : .regular))
                .lineLimit(1)
                .foregroundStyle(isSelected ? .primary : .secondary)

            if let shortId = focusedController?.shortSessionId {
                Text("#\(shortId)")
                    .font(.system(size: 9, weight: .medium, design: .monospaced))
                    .foregroundStyle(.tertiary)
            }

            if tab.rootNode.paneCount > 1 {
                Image(systemName: "rectangle.split.2x1")
                    .font(.system(size: 9))
                    .foregroundStyle(.secondary)
            }

            Button {
                coordinator.closeTab(tab.id)
            } label: {
                Image(systemName: "xmark")
                    .font(.system(size: 9, weight: .bold))
                    .foregroundStyle(.secondary)
                    .frame(width: 14, height: 14)
                    .background(isHovering ? Color.primary.opacity(0.1) : Color.clear)
                    .clipShape(Circle())
            }
            .buttonStyle(.plain)
            .opacity(isSelected || isHovering ? 1 : 0.35)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 5)
        .background(
            RoundedRectangle(cornerRadius: 6)
                .fill(
                    isSelected
                        ? Color(nsColor: .controlBackgroundColor)
                        : (isHovering ? Color.primary.opacity(0.06) : Color.clear)
                )
        )
        .overlay(
            RoundedRectangle(cornerRadius: 6)
                .stroke(
                    isDropTargeted
                        ? Color.accentColor
                        : (isSelected ? Color.primary.opacity(0.14) : Color.clear),
                    lineWidth: isDropTargeted ? 1.5 : 1
                )
        )
        .contentShape(Rectangle())
        .onHover { isHovering = $0 }
        .onTapGesture {
            coordinator.selectTab(tab.id)
        }
        .draggable(tab.id.uuidString)
        .dropDestination(for: String.self) { items, _ in
            guard let idString = items.first, let draggedTabId = UUID(uuidString: idString) else {
                return false
            }
            coordinator.moveTab(fromId: draggedTabId, beforeId: tab.id)
            return true
        } isTargeted: { isDropTargeted = $0 }
        .contextMenu {
            Button(L10n.tr("ctx.open_new_tab")) {
                if let profile = focusedProfile {
                    coordinator.openProfileInTab(profile, forceNew: true)
                }
            }
            .disabled(focusedProfile == nil)

            Button(L10n.tr("ctx.split_right")) {
                splitTab(axis: .horizontal)
            }
            .disabled(focusedProfile == nil)

            Button(L10n.tr("ctx.split_down")) {
                splitTab(axis: .vertical)
            }
            .disabled(focusedProfile == nil)

            Divider()

            Button(L10n.tr("ctx.rename_tab")) {
                if let sessionId = tab.focusedSessionId, let controller = focusedController {
                    onRename(sessionId, controller.displayTitle)
                }
            }
            .disabled(focusedController == nil)

            Button(L10n.tr("ctx.copy_session_id")) {
                if let sessionId = tab.focusedSessionId {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(sessionId.uuidString, forType: .string)
                }
            }
            .disabled(tab.focusedSessionId == nil)
        }
    }

    /// Opens a fresh session of the focused terminal beside the focused pane of this tab,
    /// even when the menu was opened on a tab that is not selected.
    private func splitTab(axis: SplitAxis) {
        guard let profile = focusedProfile else { return }
        coordinator.selectTab(tab.id)
        coordinator.openProfileInSplit(profile, axis: axis)
    }
}
