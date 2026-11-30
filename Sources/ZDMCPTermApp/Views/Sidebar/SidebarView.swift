import ZDMCPTermCore
import SwiftUI

struct SidebarView: View {
    @Bindable var coordinator: AppCoordinator

    var body: some View {
        VStack(spacing: 0) {
            // Search header
            HStack(spacing: 6) {
                Image(systemName: "magnifyingglass")
                    .foregroundStyle(.secondary)
                    .font(.caption)
                TextField(
                    "",
                    text: $coordinator.sidebarSearchText,
                    prompt: Text(L10n.tr("sidebar.search_placeholder")).foregroundStyle(Color.secondary.opacity(0.7))
                )
                .textFieldStyle(.plain)
                .font(.callout)
                if !coordinator.sidebarSearchText.isEmpty {
                    Button {
                        coordinator.sidebarSearchText = ""
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(Color(nsColor: .textBackgroundColor))
            .overlay(
                RoundedRectangle(cornerRadius: 7)
                    .stroke(Color.primary.opacity(0.20), lineWidth: 1)
            )
            .clipShape(RoundedRectangle(cornerRadius: 7))
            .padding(.horizontal, 10)
            .padding(.top, 10)
            .padding(.bottom, 8)

            Divider()

            // Grouped terminals list
            ScrollView {
                LazyVStack(spacing: 6) {
                    ForEach(filteredGroups) { group in
                        GroupSectionView(
                            coordinator: coordinator,
                            group: group,
                            profiles: filteredProfiles(in: group)
                        )
                    }
                }
                .padding(.horizontal, 8)
                .padding(.vertical, 8)
            }

            Divider()

            SidebarFooterView(coordinator: coordinator)
        }
        .background(Color(nsColor: .underPageBackgroundColor).opacity(0.6))
    }

    private var query: String {
        coordinator.sidebarSearchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }

    private var filteredGroups: [TerminalGroup] {
        guard !query.isEmpty else { return coordinator.store.groups }
        return coordinator.store.groups.filter { group in
            group.name.lowercased().contains(query) || !filteredProfiles(in: group).isEmpty
        }
    }

    private func filteredProfiles(in group: TerminalGroup) -> [TerminalProfile] {
        let all = coordinator.store.profiles(in: group.id)
        guard !query.isEmpty else { return all }
        if group.name.lowercased().contains(query) {
            return all
        }
        return all.filter { profile in
            profile.uniqueName.lowercased().contains(query)
                || profile.subtitle.lowercased().contains(query)
                || (profile.ssh?.host.lowercased().contains(query) ?? false)
        }
    }
}

struct SidebarFooterView: View {
    @Bindable var coordinator: AppCoordinator

    var body: some View {
        VStack(spacing: 6) {
            HStack(spacing: 6) {
                Button {
                    coordinator.presentNewProfileSheet(inGroupId: nil)
                } label: {
                    Label(L10n.tr("sidebar.add_terminal"), systemImage: "plus")
                        .font(.caption.weight(.medium))
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)

                Button {
                    coordinator.presentNewGroupSheet()
                } label: {
                    Label(L10n.tr("sidebar.add_group"), systemImage: "folder.badge.plus")
                        .font(.caption.weight(.medium))
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)

                Menu {
                    Button {
                        coordinator.presentExportTerminalsSheet()
                    } label: {
                        Label(L10n.tr("menu.export_terminals"), systemImage: "square.and.arrow.up")
                    }

                    Button {
                        coordinator.presentImportTerminalsSheet()
                    } label: {
                        Label(L10n.tr("menu.import_terminals"), systemImage: "square.and.arrow.down")
                    }

                    Divider()

                    Button {
                        coordinator.isShowingSSHImport = true
                    } label: {
                        Label(L10n.tr("menu.import_ssh_config"), systemImage: "terminal")
                    }

                    Divider()

                    Button(role: .destructive) {
                        coordinator.isShowingResetInventoryConfirm = true
                    } label: {
                        Label(L10n.tr("menu.reset_terminals"), systemImage: "arrow.counterclockwise")
                    }
                } label: {
                    Image(systemName: "arrow.up.arrow.down.square")
                        .font(.caption.weight(.medium))
                }
                .menuStyle(.borderlessButton)
                .fixedSize()
                .padding(.horizontal, 6)
                .padding(.vertical, 4)
                .background(
                    RoundedRectangle(cornerRadius: 5)
                        .fill(Color(nsColor: .controlBackgroundColor))
                )
                .overlay(
                    RoundedRectangle(cornerRadius: 5)
                        .stroke(Color.primary.opacity(0.16), lineWidth: 1)
                )
                .help(L10n.tr("sidebar.inventory_menu.help"))
            }

            Button {
                coordinator.isShowingMCPSettings = true
            } label: {
                HStack(spacing: 6) {
                    Circle()
                        .fill(statusColor)
                        .frame(width: 7, height: 7)
                    Text(statusText)
                        .font(.caption2.monospacedDigit())
                        .foregroundStyle(.secondary)
                    Spacer()
                    Text(coordinator.store.securityPolicy.mode.shortName)
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 5)
                        .padding(.vertical, 1)
                        .background(Color.accentColor.opacity(0.16))
                        .foregroundStyle(Color.accentColor)
                        .clipShape(RoundedRectangle(cornerRadius: 4))
                }
                .padding(.horizontal, 8)
                .padding(.vertical, 5)
                .background(Color(nsColor: .controlBackgroundColor).opacity(0.65))
                .clipShape(RoundedRectangle(cornerRadius: 6))
            }
            .buttonStyle(.plain)
        }
        .padding(8)
    }

    private var statusColor: Color {
        switch coordinator.mcpServerState {
        case .running: Color(hex: "#34D399")
        case .stopped: Color.secondary
        case .failed: Color(hex: "#F87171")
        }
    }

    private var statusText: String {
        switch coordinator.mcpServerState {
        case .running(let port): L10n.tr("sidebar.mcp_running", Int(port))
        case .stopped: L10n.tr("sidebar.mcp_stopped")
        case .failed: L10n.tr("sidebar.mcp_failed")
        }
    }
}
