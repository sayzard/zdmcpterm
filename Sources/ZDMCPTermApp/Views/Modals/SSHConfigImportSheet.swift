import ZDMCPTermCore
import SwiftUI

struct SSHConfigImportSheet: View {
    @Bindable var coordinator: AppCoordinator
    @Environment(\.dismiss) private var dismiss

    @State private var entries: [SSHConfigHostEntry] = []
    @State private var selectedAliases: Set<String> = []
    @State private var targetGroupId: UUID = UUID()
    @State private var createNewGroup: Bool = false
    @State private var newGroupName: String = "SSH Config"
    @State private var searchText: String = ""
    @State private var errorMessage: String?

    private var filteredEntries: [SSHConfigHostEntry] {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !q.isEmpty else { return entries }
        return entries.filter {
            $0.alias.lowercased().contains(q) || $0.summary.lowercased().contains(q)
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L10n.tr("ssh_import.title"))
                        .font(.headline)
                    Text(L10n.tr("ssh_import.subtitle"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                SheetCloseButton { dismiss() }
            }
            .padding(16)

            Divider()

            VStack(spacing: 10) {
                HStack(spacing: 10) {
                    StyledTextBox(
                        placeholder: L10n.tr("ssh_import.search_placeholder"),
                        text: $searchText,
                        showClearButton: true
                    )

                    Button(L10n.tr("ssh_import.select_all")) {
                        selectedAliases = Set(filteredEntries.map(\.alias))
                    }
                    .controlSize(.small)

                    Button(L10n.tr("ssh_import.deselect_all")) {
                        selectedAliases.removeAll()
                    }
                    .controlSize(.small)
                }

                if entries.isEmpty {
                    VStack(spacing: 8) {
                        Image(systemName: "doc.text.magnifyingglass")
                            .font(.largeTitle)
                            .foregroundStyle(.secondary)
                        Text(L10n.tr("ssh_import.empty"))
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    List(filteredEntries) { entry in
                        HStack(spacing: 10) {
                            Toggle("", isOn: Binding(
                                get: { selectedAliases.contains(entry.alias) },
                                set: { checked in
                                    if checked { selectedAliases.insert(entry.alias) }
                                    else { selectedAliases.remove(entry.alias) }
                                }
                            ))
                            .labelsHidden()

                            VStack(alignment: .leading, spacing: 2) {
                                HStack(spacing: 6) {
                                    Text(entry.alias)
                                        .font(.callout.weight(.semibold))
                                    if coordinator.store.profile(named: entry.alias) != nil {
                                        Text(L10n.tr("ssh_import.name_collision"))
                                            .font(.caption2)
                                            .foregroundStyle(.orange)
                                    }
                                }
                                Text(entry.summary)
                                    .font(.caption.monospaced())
                                    .foregroundStyle(.secondary)
                            }
                            Spacer()
                            if let jump = entry.proxyJump {
                                Text("via \(jump)")
                                    .font(.caption2)
                                    .padding(.horizontal, 6)
                                    .padding(.vertical, 2)
                                    .background(Color.secondary.opacity(0.15))
                                    .clipShape(Capsule())
                            }
                        }
                    }
                    .clipShape(RoundedRectangle(cornerRadius: 8))
                }

                HStack(spacing: 12) {
                    Toggle(L10n.tr("ssh_import.create_group"), isOn: $createNewGroup)
                    if createNewGroup {
                        StyledTextBox(
                            placeholder: L10n.tr("ssh_import.new_group_placeholder"),
                            text: $newGroupName
                        )
                        .frame(maxWidth: 240)
                    } else {
                        Picker(L10n.tr("ssh_import.target_group"), selection: $targetGroupId) {
                            ForEach(coordinator.store.groups) { group in
                                Text(group.name).tag(group.id)
                            }
                        }
                        .frame(maxWidth: 240)
                    }
                    Spacer()
                }

                if let errorMessage {
                    Text(errorMessage)
                        .font(.caption)
                        .foregroundStyle(.red)
                }
            }
            .padding(16)

            Divider()

            HStack {
                Text(L10n.tr("ssh_import.selected_count", selectedAliases.count))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                Button(L10n.tr("common.cancel")) { dismiss() }
                Button(L10n.tr("ssh_import.import")) {
                    performImport()
                }
                .buttonStyle(.borderedProminent)
                .disabled(selectedAliases.isEmpty)
            }
            .padding(14)
        }
        .frame(width: 580, height: 480)
        .onAppear {
            entries = SSHConfigParser.parseDefaultConfig()
            selectedAliases = Set(entries.map(\.alias))
            targetGroupId = coordinator.store.group(named: "SSH")?.id ?? coordinator.store.groups.first?.id ?? UUID()
        }
    }

    private func performImport() {
        do {
            let groupId: UUID
            if createNewGroup {
                let g = try coordinator.store.findOrCreateGroup(named: newGroupName, iconName: "server.rack", accentColor: "#5E9EFF")
                groupId = g.id
            } else {
                groupId = targetGroupId
            }

            let chosen = entries.filter { selectedAliases.contains($0.alias) }
            _ = try coordinator.store.importSSHHosts(chosen, intoGroupId: groupId)
            dismiss()
        } catch {
            errorMessage = error.localizedDescription
        }
    }
}
