import AppKit
import ZDMCPTermCore
import SwiftUI
import UniformTypeIdentifiers

struct TerminalRowView: View {
    @Bindable var coordinator: AppCoordinator
    let profile: TerminalProfile
    let group: TerminalGroup

    @State private var isHovering = false
    @State private var dropEdge: TerminalRowDropEdge?
    @State private var rowHeight: CGFloat = 0

    private var status: TerminalSessionStatus {
        coordinator.sessionManager.status(for: profile.id)
    }

    private var isFocused: Bool {
        coordinator.focusedSessionId.flatMap { coordinator.sessionManager.profileId(forSessionId: $0) } == profile.id
    }

    private var activeSessionCount: Int {
        coordinator.sessionManager.activeSessionCount(for: profile.id)
    }

    private var effectiveAccess: MCPAccessLevel {
        coordinator.store.effectiveMCPAccess(for: profile)
    }

    var body: some View {
        HStack(spacing: 6) {
            // Live blinking green LED while connected
            StatusIndicatorDot(status: status, size: 8)

            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 4) {
                    Text(profile.uniqueName)
                        .font(.callout.weight(isFocused ? .semibold : .medium))
                        .foregroundStyle(isFocused ? Color.accentColor : .primary)
                        .lineLimit(1)

                    if effectiveAccess == .readOnly {
                        MCPAccessSquareBadge(state: .readOnly)
                    } else if effectiveAccess == .alwaysAsk {
                        MCPAccessSquareBadge(state: .alwaysAsk)
                    } else if effectiveAccess == .autoApprove {
                        MCPAccessSquareBadge(state: .autoApprove)
                    } else if let expiresAt = coordinator.approvalManager.temporaryGrantExpiration(for: profile.id) {
                        MCPAccessSquareBadge(state: .temporaryApproved(expiresAt: expiresAt))
                    }
                }

                Text(profile.subtitle)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

            Spacer(minLength: 4)

            if activeSessionCount > 1 {
                Text("×\(activeSessionCount)")
                    .font(.system(size: 9, weight: .bold, design: .monospaced))
                    .padding(.horizontal, 4)
                    .padding(.vertical, 2)
                    .background(Color.accentColor.opacity(0.18))
                    .foregroundStyle(Color.accentColor)
                    .clipShape(RoundedRectangle(cornerRadius: 4))
                    .help(L10n.tr("sidebar.row.active_sessions.help", activeSessionCount))
            }

            Text(profile.kind == .ssh ? "SSH" : "LOC")
                .font(.system(size: 9, weight: .bold, design: .monospaced))
                .padding(.horizontal, 5)
                .padding(.vertical, 2)
                .background(profile.kind == .ssh ? Color(hex: "#5E9EFF").opacity(0.18) : Color(hex: "#34D399").opacity(0.15))
                .foregroundStyle(profile.kind == .ssh ? Color(hex: "#5E9EFF") : Color(hex: "#34D399"))
                .clipShape(RoundedRectangle(cornerRadius: 4))
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .background(
            RoundedRectangle(cornerRadius: 6)
                .fill(
                    isFocused
                        ? Color.accentColor.opacity(0.15)
                        : (isHovering ? Color.primary.opacity(0.06) : Color.clear)
                )
        )
        .overlay(alignment: dropEdge == .bottom ? .bottom : .top) {
            if dropEdge != nil {
                Rectangle()
                    .fill(Color.accentColor)
                    .frame(height: 2)
            }
        }
        .onGeometryChange(for: CGFloat.self) { proxy in
            proxy.size.height
        } action: { height in
            rowHeight = height
        }
        .contentShape(Rectangle())
        .onHover { hovering in
            isHovering = hovering
        }
        .onTapGesture {
            coordinator.openProfileInTab(profile)
        }
        .draggable("profile:\(profile.id.uuidString)") {
            HStack(spacing: 6) {
                Image(systemName: profile.kind == .ssh ? "server.rack" : "terminal")
                Text(profile.uniqueName)
                    .font(.caption.weight(.semibold))
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 5)
            .background(.ultraThinMaterial)
            .clipShape(RoundedRectangle(cornerRadius: 6))
        }
        .onDrop(
            of: TerminalRowDropDelegate.acceptedTypes,
            delegate: TerminalRowDropDelegate(
                rowHeight: rowHeight,
                dropEdge: $dropEdge
            ) { draggedId, edge in
                guard draggedId != profile.id else { return }
                switch edge {
                case .top:
                    coordinator.moveProfile(id: draggedId, toGroupId: group.id, beforeProfileId: profile.id)
                case .bottom:
                    coordinator.moveProfile(id: draggedId, toGroupId: group.id, afterProfileId: profile.id)
                }
            }
        )
        .contextMenu {
            Button(L10n.tr("ctx.open")) {
                coordinator.openProfileInTab(profile)
            }
            Button(L10n.tr("ctx.open_new_tab")) {
                coordinator.openProfileInTab(profile, forceNew: true)
            }
            Button(L10n.tr("ctx.split_right")) {
                coordinator.openProfileInSplit(profile, axis: .horizontal)
            }
            Button(L10n.tr("ctx.split_down")) {
                coordinator.openProfileInSplit(profile, axis: .vertical)
            }
            Divider()
            if status.isActive || status.isDisconnected {
                Button(L10n.tr("ctx.reconnect")) {
                    coordinator.reconnectProfile(profile)
                }
                if status.isDisconnected && profile.kind == .ssh {
                    Button(L10n.tr("ctx.auto_reconnect")) {
                        coordinator.startAutoReconnect(profile: profile)
                    }
                }
                Button(L10n.tr("ctx.disconnect")) {
                    coordinator.disconnectProfile(profile)
                }
                Divider()
            }
            Button(L10n.tr("common.edit_ellipsis")) {
                coordinator.presentEditProfileSheet(profile)
            }
            Button(L10n.tr("common.duplicate")) {
                if let copy = try? coordinator.store.duplicateProfile(id: profile.id) {
                    coordinator.presentEditProfileSheet(copy)
                }
            }
            Button(L10n.tr("ctx.copy_name")) {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(profile.uniqueName, forType: .string)
            }
            Button(L10n.tr("ctx.copy_id")) {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(profile.id.uuidString, forType: .string)
            }
            Menu(L10n.tr("ctx.mcp_access")) {
                ForEach(MCPAccessLevel.allCases) { level in
                    Button {
                        coordinator.setMCPAccess(level, forProfileId: profile.id)
                    } label: {
                        if profile.mcpAccess == level {
                            Label(level.displayName, systemImage: "checkmark")
                        } else {
                            Text(level.displayName)
                        }
                    }
                }
            }
            Menu(L10n.tr("ctx.move_to_group")) {
                ForEach(coordinator.store.groups) { targetGroup in
                    if targetGroup.id != profile.groupId {
                        Button(targetGroup.name) {
                            coordinator.moveProfile(id: profile.id, toGroupId: targetGroup.id)
                        }
                    }
                }
            }
            Divider()
            Button(L10n.tr("common.delete"), role: .destructive) {
                coordinator.deleteProfile(profile)
            }
        }
    }
}

/// Which half of a terminal row a dragged profile is hovering over.
/// The top half inserts before the row, the bottom half inserts after it,
/// so every position in a group (including the very end) is reachable.
enum TerminalRowDropEdge {
    case top
    case bottom
}

private struct TerminalRowDropDelegate: DropDelegate {
    static let acceptedTypes: [UTType] = [.utf8PlainText, .plainText]

    let rowHeight: CGFloat
    @Binding var dropEdge: TerminalRowDropEdge?
    let onDropProfile: @MainActor (UUID, TerminalRowDropEdge) -> Void

    func validateDrop(info: DropInfo) -> Bool {
        info.hasItemsConforming(to: Self.acceptedTypes)
    }

    func dropEntered(info: DropInfo) {
        dropEdge = edge(for: info)
    }

    func dropUpdated(info: DropInfo) -> DropProposal? {
        dropEdge = edge(for: info)
        return nil
    }

    func dropExited(info: DropInfo) {
        dropEdge = nil
    }

    func performDrop(info: DropInfo) -> Bool {
        let edge = edge(for: info)
        dropEdge = nil
        guard let provider = info.itemProviders(for: Self.acceptedTypes).first else { return false }
        let onDropProfile = onDropProfile
        Task { @MainActor in
            guard let payload = await Self.loadString(from: provider),
                  let draggedId = Self.profileId(fromPayload: payload)
            else { return }
            onDropProfile(draggedId, edge)
        }
        return true
    }

    private func edge(for info: DropInfo) -> TerminalRowDropEdge {
        guard rowHeight > 0 else { return .top }
        return info.location.y < rowHeight / 2 ? .top : .bottom
    }

    private static func profileId(fromPayload payload: String) -> UUID? {
        guard !payload.hasPrefix("group:") else { return nil }
        let rawId = payload.hasPrefix("profile:") ? String(payload.dropFirst("profile:".count)) : payload
        return UUID(uuidString: rawId)
    }

    private static func loadString(from provider: NSItemProvider) async -> String? {
        await withCheckedContinuation { continuation in
            _ = provider.loadTransferable(type: String.self) { result in
                continuation.resume(returning: try? result.get())
            }
        }
    }
}
