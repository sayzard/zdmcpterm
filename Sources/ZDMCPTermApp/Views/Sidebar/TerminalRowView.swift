import AppKit
import ZDMCPTermCore
import SwiftUI

struct TerminalRowView: View {
    @Bindable var coordinator: AppCoordinator
    let profile: TerminalProfile
    let group: TerminalGroup

    @State private var isHovering = false
    @State private var isDropTargeted = false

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
        .overlay(
            VStack {
                if isDropTargeted {
                    Rectangle()
                        .fill(Color.accentColor)
                        .frame(height: 2)
                }
                Spacer()
            }
        )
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
        .dropDestination(for: String.self) { items, _ in
            guard let payload = items.first, !payload.hasPrefix("group:") else { return false }
            let rawId = payload.hasPrefix("profile:") ? String(payload.dropFirst("profile:".count)) : payload
            guard let draggedId = UUID(uuidString: rawId), draggedId != profile.id else { return false }
            coordinator.moveProfile(id: draggedId, toGroupId: group.id, beforeProfileId: profile.id)
            return true
        } isTargeted: { targeted in
            isDropTargeted = targeted
        }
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
