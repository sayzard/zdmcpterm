import ZDMCPTermCore
import SwiftUI

struct GroupSectionView: View {
    @Bindable var coordinator: AppCoordinator
    let group: TerminalGroup
    let profiles: [TerminalProfile]

    @State private var isHoveringHeader = false
    @State private var isDropTargeted = false

    private var activeCount: Int {
        profiles.filter { coordinator.sessionManager.status(for: $0.id).isActive }.count
    }

    private var isSelectedGroup: Bool {
        coordinator.selectedGroupId == group.id
    }

    private var groupIndex: Int? {
        coordinator.store.groups.firstIndex(where: { $0.id == group.id })
    }

    private var canMoveUp: Bool {
        (groupIndex ?? 0) > 0
    }

    private var canMoveDown: Bool {
        guard let idx = groupIndex else { return false }
        return idx < coordinator.store.groups.count - 1
    }

    var body: some View {
        VStack(spacing: 2) {
            // Group Header
            HStack(spacing: 4) {
                GroupHeaderIconButton(
                    systemName: group.isExpanded ? "chevron.down" : "chevron.right",
                    iconSize: 10,
                    helpText: group.isExpanded ? L10n.tr("sidebar.group.collapse") : L10n.tr("sidebar.group.expand")
                ) {
                    coordinator.selectGroup(group.id)
                    coordinator.store.toggleGroupExpanded(group.id)
                }

                HStack(spacing: 6) {
                    Image(systemName: group.iconName)
                        .font(.caption)
                        .foregroundStyle(Color(hex: group.accentColor))

                    Text(group.name)
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(isSelectedGroup ? Color(hex: group.accentColor) : .primary)
                        .lineLimit(1)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .frame(minHeight: 22)
                .contentShape(Rectangle())
                .onTapGesture {
                    coordinator.selectGroup(group.id)
                    if !group.isExpanded {
                        coordinator.store.toggleGroupExpanded(group.id)
                    }
                }

                switch group.defaultMCPAccess {
                case .readOnly:
                    MCPAccessSquareBadge(state: .readOnly, size: 12)
                case .alwaysAsk:
                    MCPAccessSquareBadge(state: .alwaysAsk, size: 12)
                case .autoApprove:
                    MCPAccessSquareBadge(state: .autoApprove, size: 12)
                case .inheritPolicy:
                    EmptyView()
                }

                if isHoveringHeader || isSelectedGroup {
                    HStack(spacing: 1) {
                        if coordinator.store.groups.count > 1 {
                            GroupHeaderIconButton(
                                systemName: "arrow.up",
                                iconSize: 10,
                                isDisabled: !canMoveUp,
                                helpText: L10n.tr("sidebar.group.move_up.help")
                            ) {
                                withAnimation(.easeInOut(duration: 0.15)) {
                                    coordinator.store.moveGroup(id: group.id, offset: -1)
                                }
                            }

                            GroupHeaderIconButton(
                                systemName: "arrow.down",
                                iconSize: 10,
                                isDisabled: !canMoveDown,
                                helpText: L10n.tr("sidebar.group.move_down.help")
                            ) {
                                withAnimation(.easeInOut(duration: 0.15)) {
                                    coordinator.store.moveGroup(id: group.id, offset: 1)
                                }
                            }
                        }

                        GroupHeaderIconButton(
                            systemName: "plus",
                            iconSize: 10,
                            helpText: L10n.tr("sidebar.group.add_terminal.help")
                        ) {
                            coordinator.selectGroup(group.id)
                            coordinator.presentNewProfileSheet(inGroupId: group.id)
                        }

                        GroupHeaderIconButton(
                            systemName: "antenna.radiowaves.left.and.right",
                            iconSize: 10,
                            helpText: L10n.tr("sidebar.group.broadcast.help")
                        ) {
                            coordinator.toggleBroadcastBar(forGroupId: group.id)
                        }
                    }
                }

                Text("\(activeCount)/\(profiles.count)")
                    .font(.caption2.monospacedDigit())
                    .padding(.horizontal, 5)
                    .padding(.vertical, 1)
                    .background(activeCount > 0 ? Color(hex: "#34D399").opacity(0.18) : Color.secondary.opacity(0.12))
                    .foregroundStyle(activeCount > 0 ? Color(hex: "#34D399") : .secondary)
                    .clipShape(Capsule())
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 3)
            .background(
                RoundedRectangle(cornerRadius: 6)
                    .fill(
                        isDropTargeted
                            ? Color.accentColor.opacity(0.22)
                            : (isSelectedGroup
                                ? Color(hex: group.accentColor).opacity(0.14)
                                : (isHoveringHeader ? Color.primary.opacity(0.05) : Color.clear))
                    )
            )
            .overlay(
                RoundedRectangle(cornerRadius: 6)
                    .stroke(
                        isDropTargeted
                            ? Color.accentColor
                            : (isSelectedGroup ? Color(hex: group.accentColor).opacity(0.45) : Color.clear),
                        lineWidth: isDropTargeted ? 1.5 : 1
                    )
            )
            .onHover { hovering in
                isHoveringHeader = hovering
            }
            .contextMenu {
                Button(L10n.tr("menu.new_terminal")) {
                    coordinator.presentNewProfileSheet(inGroupId: group.id)
                }
                Button(L10n.tr("ctx.open_all")) {
                    coordinator.openAllInGroup(group)
                }
                Button(L10n.tr("ctx.close_all")) {
                    coordinator.closeAllInGroup(group)
                }
                Button(L10n.tr("ctx.broadcast_ellipsis")) {
                    coordinator.toggleBroadcastBar(forGroupId: group.id)
                }
                Button(L10n.tr("ctx.export_group")) {
                    coordinator.presentExportTerminalsSheet(onlyGroupName: group.name)
                }
                Divider()
                Button(L10n.tr("ctx.move_up")) {
                    withAnimation(.easeInOut(duration: 0.15)) {
                        coordinator.store.moveGroup(id: group.id, offset: -1)
                    }
                }
                .disabled(!canMoveUp)

                Button(L10n.tr("ctx.move_down")) {
                    withAnimation(.easeInOut(duration: 0.15)) {
                        coordinator.store.moveGroup(id: group.id, offset: 1)
                    }
                }
                .disabled(!canMoveDown)

                Divider()
                Menu(L10n.tr("ctx.mcp_access")) {
                    ForEach(MCPAccessLevel.allCases) { level in
                        Button {
                            coordinator.setMCPAccess(level, forGroupId: group.id)
                        } label: {
                            if group.defaultMCPAccess == level {
                                Label(level.displayName, systemImage: "checkmark")
                            } else {
                                Text(level.displayName)
                            }
                        }
                    }
                }
                Button(L10n.tr("common.edit_ellipsis")) {
                    coordinator.presentEditGroupSheet(group)
                }
                if coordinator.store.groups.count > 1 {
                    Divider()
                    Button(L10n.tr("common.delete"), role: .destructive) {
                        coordinator.deleteGroup(group)
                    }
                }
            }
            .draggable("group:\(group.id.uuidString)") {
                HStack(spacing: 6) {
                    Image(systemName: group.iconName)
                        .foregroundStyle(Color(hex: group.accentColor))
                    Text(group.name)
                        .font(.caption.weight(.semibold))
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 5)
                .background(.ultraThinMaterial)
                .clipShape(RoundedRectangle(cornerRadius: 6))
            }
            .dropDestination(for: String.self) { items, _ in
                guard let payload = items.first else { return false }
                if payload.hasPrefix("group:") {
                    let rawId = String(payload.dropFirst("group:".count))
                    guard let draggedGroupId = UUID(uuidString: rawId), draggedGroupId != group.id else {
                        return false
                    }
                    withAnimation(.easeInOut(duration: 0.15)) {
                        coordinator.store.moveGroup(id: draggedGroupId, beforeGroupId: group.id)
                    }
                    return true
                }
                let rawProfileId = payload.hasPrefix("profile:")
                    ? String(payload.dropFirst("profile:".count))
                    : payload
                guard let profileId = UUID(uuidString: rawProfileId) else {
                    return false
                }
                coordinator.moveProfile(id: profileId, toGroupId: group.id, beforeProfileId: nil)
                return true
            } isTargeted: { targeted in
                isDropTargeted = targeted
            }

            // Group's Terminal Rows
            if group.isExpanded {
                if profiles.isEmpty {
                    Text(L10n.tr("sidebar.group.empty_hint"))
                        .font(.caption2)
                        .foregroundStyle(.tertiary)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.leading, 22)
                        .padding(.vertical, 4)
                } else {
                    VStack(spacing: 2) {
                        ForEach(profiles) { profile in
                            TerminalRowView(
                                coordinator: coordinator,
                                profile: profile,
                                group: group
                            )
                        }
                    }
                    .padding(.leading, 8)
                }
            }
        }
    }
}

private struct GroupHeaderIconButton: View {
    let systemName: String
    var iconSize: CGFloat = 10
    var isDisabled: Bool = false
    let helpText: String
    let action: () -> Void

    @State private var isHovering = false

    var body: some View {
        Button(action: action) {
            Image(systemName: systemName)
                .font(.system(size: iconSize, weight: .semibold))
                .foregroundStyle(isDisabled ? Color.secondary.opacity(0.3) : (isHovering ? Color.primary : Color.secondary))
                .frame(width: 22, height: 22)
                .background(
                    RoundedRectangle(cornerRadius: 5)
                        .fill(isHovering && !isDisabled ? Color.primary.opacity(0.12) : Color.clear)
                )
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(isDisabled)
        .onHover { isHovering = $0 }
        .help(helpText)
    }
}
