import AppKit
import SwiftUI
import UniformTypeIdentifiers
import ZDMCPTermCore

struct WorkspaceBackupSheet: View {
    enum Tab: String, CaseIterable, Identifiable {
        case exportList
        case importList

        var id: String { rawValue }
    }

    @Bindable var coordinator: AppCoordinator
    let initialTab: Tab
    let preselectedGroupNames: Set<String>?

    @Environment(\.dismiss) private var dismiss

    @State private var activeTab: Tab
    @State private var selectedGroupIds: Set<UUID> = []
    @State private var snapshotName: String = ""
    @State private var snapshots: [WorkspaceSnapshotSummary] = []

    @State private var importMode: WorkspaceImportMode = .mergeUpdate
    @State private var pendingFileURL: URL?
    @State private var pendingFileBundle: WorkspaceInventoryBundle?

    private struct PendingImportConfirmation {
        let sourceName: String
        let bundle: WorkspaceInventoryBundle
    }

    @State private var successBanner: String?
    @State private var errorMessage: String?
    @State private var isConfirmingReset: Bool = false
    @State private var confirmingImport: PendingImportConfirmation?

    init(
        coordinator: AppCoordinator,
        initialTab: Tab = .exportList,
        preselectedGroupNames: Set<String>? = nil
    ) {
        self.coordinator = coordinator
        self.initialTab = initialTab
        self.preselectedGroupNames = preselectedGroupNames
        self._activeTab = State(initialValue: initialTab)
    }

    private var selectedGroups: [TerminalGroup] {
        coordinator.store.groups.filter { selectedGroupIds.contains($0.id) }
    }

    private var selectedTerminalCount: Int {
        selectedGroups.reduce(0) { acc, grp in
            acc + coordinator.store.profiles(in: grp.id).count
        }
    }

    private var selectedGroupNameSet: Set<String> {
        Set(selectedGroups.map(\.name))
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L10n.tr("backup.title"))
                        .font(.headline)
                    Text(L10n.tr("backup.subtitle"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                SheetCloseButton { dismiss() }
            }
            .padding(16)

            Divider()

            HStack {
                Picker("", selection: $activeTab) {
                    Text(L10n.tr("backup.tab.export")).tag(Tab.exportList)
                    Text(L10n.tr("backup.tab.import")).tag(Tab.importList)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(maxWidth: 320)
                .onChange(of: activeTab) { _, newValue in
                    errorMessage = nil
                    if newValue == .importList {
                        refreshSnapshots()
                    }
                }
            }
            .padding(.horizontal, 16)
            .padding(.top, 12)
            .padding(.bottom, 6)

            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    if activeTab == .exportList {
                        exportContent
                    } else {
                        importContent
                    }
                }
                .padding(16)
            }

            Divider()

            HStack(spacing: 10) {
                Button(L10n.tr("backup.reset_button"), role: .destructive) {
                    isConfirmingReset = true
                }
                .controlSize(.small)

                if let errorMessage {
                    Label(errorMessage, systemImage: "exclamationmark.triangle.fill")
                        .font(.caption)
                        .foregroundStyle(.red)
                        .lineLimit(2)
                } else if let successBanner {
                    Label(successBanner, systemImage: "checkmark.circle.fill")
                        .font(.caption)
                        .foregroundStyle(Color(hex: "#34D399"))
                        .lineLimit(1)
                }

                Spacer()

                Button(L10n.tr("common.done")) {
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
            .padding(14)
        }
        .frame(width: 620, height: 590)
        .onAppear {
            initializeState()
        }
        .alert(L10n.tr("backup.reset.confirm_title"), isPresented: $isConfirmingReset) {
            Button(L10n.tr("common.cancel"), role: .cancel) {}
            Button(L10n.tr("backup.reset.confirm_action"), role: .destructive) {
                performResetAction()
            }
        } message: {
            Text(L10n.tr("backup.reset.confirm_message", coordinator.store.groups.count, coordinator.store.profiles.count))
        }
        .alert(
            L10n.tr("backup.import.confirm_title"),
            isPresented: Binding(
                get: { confirmingImport != nil },
                set: { if !$0 { confirmingImport = nil } }
            ),
            presenting: confirmingImport
        ) { item in
            Button(L10n.tr("common.cancel"), role: .cancel) {
                confirmingImport = nil
            }
            Button(
                L10n.tr("backup.import.confirm_action"),
                role: importMode == .replace ? .destructive : nil
            ) {
                confirmingImport = nil
                applyImportedBundle(item.bundle, sourceName: item.sourceName)
            }
        } message: { item in
            if importMode == .replace {
                Text(
                    L10n.tr(
                        "backup.import.confirm_message_replace",
                        item.sourceName,
                        item.bundle.groups.count,
                        item.bundle.totalTerminalCount
                    )
                )
            } else {
                Text(
                    L10n.tr(
                        "backup.import.confirm_message_merge",
                        item.sourceName,
                        item.bundle.groups.count,
                        item.bundle.totalTerminalCount,
                        importMode.displayName
                    )
                )
            }
        }
    }

    // MARK: - Export Tab

    private var exportContent: some View {
        VStack(alignment: .leading, spacing: 14) {
            FormCardSection(title: L10n.tr("backup.export.groups_section")) {
                HStack {
                    Text(L10n.tr("backup.export.selected_summary", selectedGroups.count, selectedTerminalCount))
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button(L10n.tr("ssh_import.select_all")) {
                        selectedGroupIds = Set(coordinator.store.groups.map(\.id))
                    }
                    .controlSize(.small)
                    Button(L10n.tr("ssh_import.deselect_all")) {
                        selectedGroupIds.removeAll()
                    }
                    .controlSize(.small)
                }

                VStack(spacing: 5) {
                    ForEach(coordinator.store.groups) { group in
                        let termCount = coordinator.store.profiles(in: group.id).count
                        let isChecked = selectedGroupIds.contains(group.id)
                        HStack(spacing: 8) {
                            Toggle("", isOn: Binding(
                                get: { isChecked },
                                set: { checked in
                                    if checked {
                                        selectedGroupIds.insert(group.id)
                                    } else {
                                        selectedGroupIds.remove(group.id)
                                    }
                                }
                            ))
                            .labelsHidden()

                            Image(systemName: group.iconName)
                                .font(.caption)
                                .foregroundStyle(Color(hex: group.accentColor))
                                .frame(width: 16)

                            Text(group.name)
                                .font(.callout.weight(.medium))

                            Spacer()

                            Text(L10n.tr("backup.export.group_terminals_count", termCount))
                                .font(.caption2.monospacedDigit())
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(Color.secondary.opacity(0.14))
                                .foregroundStyle(.secondary)
                                .clipShape(Capsule())
                        }
                        .padding(.horizontal, 8)
                        .padding(.vertical, 5)
                        .background(
                            RoundedRectangle(cornerRadius: 6)
                                .fill(isChecked ? Color.accentColor.opacity(0.08) : Color.clear)
                        )
                    }
                }
            }

            FormCardSection(title: L10n.tr("backup.export.snapshot_section")) {
                HStack(spacing: 10) {
                    StyledTextBox(
                        placeholder: L10n.tr("backup.export.snapshot_placeholder"),
                        text: $snapshotName,
                        showClearButton: true,
                        onSubmit: { saveSnapshotAction() }
                    )

                    Button(L10n.tr("backup.export.save_snapshot")) {
                        saveSnapshotAction()
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(selectedGroups.isEmpty || snapshotName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }

            FormCardSection(title: L10n.tr("backup.export.file_section")) {
                HStack(spacing: 10) {
                    Button {
                        exportToFilePanel()
                    } label: {
                        Label(L10n.tr("backup.export.save_file"), systemImage: "square.and.arrow.up")
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(selectedGroups.isEmpty)

                    Button {
                        copyExportJSONToClipboard()
                    } label: {
                        Label(L10n.tr("backup.export.copy_json"), systemImage: "doc.on.doc")
                    }
                    .buttonStyle(.bordered)
                    .disabled(selectedGroups.isEmpty)

                    Spacer()
                }
            }
        }
    }

    // MARK: - Import Tab

    private var importContent: some View {
        VStack(alignment: .leading, spacing: 14) {
            FormCardSection(title: L10n.tr("backup.mode.label")) {
                Picker("", selection: $importMode) {
                    ForEach(WorkspaceImportMode.allCases) { mode in
                        Text(mode.displayName).tag(mode)
                    }
                }
                .labelsHidden()
                .frame(maxWidth: .infinity, alignment: .leading)

                if importMode == .replace {
                    Label(L10n.tr("backup.mode.replace_warn"), systemImage: "exclamationmark.triangle.fill")
                        .font(.caption)
                        .foregroundStyle(.orange)
                }
            }

            FormCardSection(title: L10n.tr("backup.import.snapshots_section")) {
                HStack {
                    Spacer()
                    Button {
                        let dir = coordinator.store.snapshotsDirectoryURL
                        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
                        NSWorkspace.shared.open(dir)
                    } label: {
                        Label(L10n.tr("backup.import.reveal_folder"), systemImage: "folder")
                            .font(.caption)
                    }
                    .buttonStyle(.borderless)
                }

                if snapshots.isEmpty {
                    Text(L10n.tr("backup.import.snapshots_empty"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .padding(.vertical, 6)
                } else {
                    VStack(spacing: 6) {
                        ForEach(snapshots) { snap in
                            HStack(spacing: 10) {
                                Image(systemName: "archivebox.fill")
                                    .foregroundStyle(Color.accentColor)

                                VStack(alignment: .leading, spacing: 2) {
                                    Text(snap.name)
                                        .font(.callout.weight(.semibold))
                                    Text(
                                        L10n.tr(
                                            "backup.import.snapshot_meta",
                                            snap.groupCount,
                                            snap.terminalCount,
                                            formatTimestamp(snap.updatedAt)
                                        )
                                    )
                                    .font(.caption2)
                                    .foregroundStyle(.secondary)
                                }

                                Spacer()

                                Button(L10n.tr("backup.import.load_button")) {
                                    loadSnapshotAction(snap)
                                }
                                .buttonStyle(.borderedProminent)
                                .controlSize(.small)

                                Button(role: .destructive) {
                                    deleteSnapshotAction(snap)
                                } label: {
                                    Image(systemName: "trash")
                                        .font(.caption)
                                }
                                .buttonStyle(.bordered)
                                .controlSize(.small)
                            }
                            .padding(.horizontal, 10)
                            .padding(.vertical, 7)
                            .background(Color(nsColor: .textBackgroundColor))
                            .clipShape(RoundedRectangle(cornerRadius: 7))
                        }
                    }
                }
            }

            FormCardSection(title: L10n.tr("backup.import.file_section")) {
                HStack(spacing: 10) {
                    Button {
                        chooseImportFilePanel()
                    } label: {
                        Label(L10n.tr("backup.import.choose_file"), systemImage: "doc.badge.plus")
                    }
                    .buttonStyle(.bordered)

                    if let pendingFileURL, let pendingFileBundle {
                        Spacer()
                        Button(L10n.tr("backup.import.apply_file")) {
                            confirmingImport = PendingImportConfirmation(
                                sourceName: pendingFileURL.lastPathComponent,
                                bundle: pendingFileBundle
                            )
                        }
                        .buttonStyle(.borderedProminent)
                    } else {
                        Spacer()
                    }
                }

                if let pendingFileURL, let pendingFileBundle {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(
                            L10n.tr(
                                "backup.import.preview_summary",
                                pendingFileURL.lastPathComponent,
                                pendingFileBundle.groups.count,
                                pendingFileBundle.totalTerminalCount
                            )
                        )
                        .font(.caption.weight(.semibold))

                        let groupSummary = pendingFileBundle.groups
                            .map { "\($0.name) (\($0.terminals.count))" }
                            .joined(separator: " · ")
                        Text(groupSummary)
                            .font(.caption2.monospaced())
                            .foregroundStyle(.secondary)
                            .lineLimit(3)
                    }
                    .padding(10)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Color(nsColor: .textBackgroundColor))
                    .clipShape(RoundedRectangle(cornerRadius: 7))
                }
            }
        }
    }

    // MARK: - Actions

    private func initializeState() {
        if let preselected = preselectedGroupNames, !preselected.isEmpty {
            let lowered = Set(preselected.map { $0.lowercased() })
            selectedGroupIds = Set(
                coordinator.store.groups
                    .filter { lowered.contains($0.name.lowercased()) }
                    .map(\.id)
            )
            if preselected.count == 1, let single = preselected.first {
                snapshotName = "\(single)-\(todayDateStamp())"
            } else {
                snapshotName = "backup-\(todayDateStamp())"
            }
        } else {
            selectedGroupIds = Set(coordinator.store.groups.map(\.id))
            snapshotName = "backup-\(todayDateStamp())"
        }
        refreshSnapshots()
    }

    private func refreshSnapshots() {
        snapshots = coordinator.store.listSnapshots()
    }

    private func saveSnapshotAction() {
        errorMessage = nil
        do {
            let summary = try coordinator.store.saveSnapshot(
                named: snapshotName,
                groupFilter: selectedGroupNameSet
            )
            refreshSnapshots()
            successBanner = L10n.tr("backup.export.saved_snapshot_banner", summary.name)
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func exportToFilePanel() {
        errorMessage = nil
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.json]
        panel.canCreateDirectories = true
        let defaultStem = preselectedGroupNames?.count == 1
            ? "zdmcpterm-\(preselectedGroupNames!.first!)-\(todayDateStamp()).json"
            : "zdmcpterm-terminals-\(todayDateStamp()).json"
        panel.nameFieldStringValue = defaultStem

        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            _ = try coordinator.store.exportInventoryToFile(url: url, groupFilter: selectedGroupNameSet)
            successBanner = L10n.tr("backup.export.saved_file_banner", url.lastPathComponent)
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func copyExportJSONToClipboard() {
        errorMessage = nil
        do {
            let bundle = coordinator.store.exportInventory(groupFilter: selectedGroupNameSet)
            let json = try bundle.encodedJSONString()
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(json, forType: .string)
            successBanner = L10n.tr("backup.export.copied_json_banner", bundle.groups.count, bundle.totalTerminalCount)
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func chooseImportFilePanel() {
        errorMessage = nil
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.json]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        panel.canChooseFiles = true

        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            let data = try Data(contentsOf: url)
            let bundle = try WorkspaceInventoryBundle.decodeFlexible(from: data)
            _ = try WorkspaceStore.validateInventoryBundle(bundle)
            pendingFileURL = url
            pendingFileBundle = bundle
        } catch {
            pendingFileURL = nil
            pendingFileBundle = nil
            errorMessage = error.localizedDescription
        }
    }

    private func loadSnapshotAction(_ summary: WorkspaceSnapshotSummary) {
        errorMessage = nil
        do {
            let loaded = try coordinator.store.loadSnapshotBundle(named: summary.name)
            confirmingImport = PendingImportConfirmation(
                sourceName: summary.name,
                bundle: loaded.bundle
            )
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func deleteSnapshotAction(_ summary: WorkspaceSnapshotSummary) {
        errorMessage = nil
        do {
            try coordinator.store.deleteSnapshot(named: summary.name)
            refreshSnapshots()
            successBanner = L10n.tr("backup.import.deleted_snapshot_banner", summary.name)
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func applyImportedBundle(_ bundle: WorkspaceInventoryBundle, sourceName: String) {
        errorMessage = nil
        do {
            let result = try coordinator.store.importInventory(
                bundle,
                mode: importMode,
                enforceReadOnlyProtection: false
            )
            successBanner = L10n.tr(
                "backup.import.result_banner",
                result.groupsCreated + result.groupsUpdated,
                result.terminalsCreated,
                result.terminalsUpdated
            )
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func performResetAction() {
        errorMessage = nil
        do {
            let backupName = try coordinator.resetTerminalsToDefaults()
            selectedGroupIds = Set(coordinator.store.groups.map(\.id))
            refreshSnapshots()
            if let backupName {
                successBanner = L10n.tr("backup.reset.done_with_backup", backupName)
            } else {
                successBanner = L10n.tr("backup.reset.done_no_backup")
            }
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    private func todayDateStamp() -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd"
        return formatter.string(from: Date())
    }

    private func formatTimestamp(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.dateStyle = .short
        formatter.timeStyle = .short
        return formatter.string(from: date)
    }
}
