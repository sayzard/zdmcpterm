import ZDMCPTermCore
import SwiftUI

struct GroupEditorSheet: View {
    @Bindable var coordinator: AppCoordinator
    let existingGroup: TerminalGroup?

    @Environment(\.dismiss) private var dismiss

    @State private var name: String = ""
    @State private var iconName: String = "server.rack"
    @State private var accentColor: String = "#5E9EFF"
    @State private var defaultMCPAccess: MCPAccessLevel = .inheritPolicy
    @State private var errorMessage: String?

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(existingGroup == nil ? L10n.tr("group.new_title") : L10n.tr("group.edit_title"))
                    .font(.headline)
                Spacer()
                SheetCloseButton { dismiss() }
            }
            .padding(16)

            Divider()

            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    FormCardSection(title: L10n.tr("group.section.general")) {
                        LabeledTextBox(
                            title: L10n.tr("group.name"),
                            placeholder: L10n.tr("group.name.placeholder"),
                            text: $name
                        )

                        VStack(alignment: .leading, spacing: 6) {
                            Text(L10n.tr("group.icon"))
                                .font(.caption.weight(.semibold))
                                .foregroundStyle(.primary.opacity(0.9))
                            LazyVGrid(columns: Array(repeating: GridItem(.flexible()), count: 5), spacing: 8) {
                                ForEach(TerminalGroup.presetIcons, id: \.self) { icon in
                                    Button {
                                        iconName = icon
                                    } label: {
                                        Image(systemName: icon)
                                            .font(.title3)
                                            .frame(width: 38, height: 34)
                                            .background(iconName == icon ? Color(hex: accentColor).opacity(0.22) : Color.primary.opacity(0.05))
                                            .foregroundStyle(iconName == icon ? Color(hex: accentColor) : .secondary)
                                            .clipShape(RoundedRectangle(cornerRadius: 6))
                                            .overlay(
                                                RoundedRectangle(cornerRadius: 6)
                                                    .stroke(iconName == icon ? Color(hex: accentColor) : Color.clear, lineWidth: 1.5)
                                            )
                                    }
                                    .buttonStyle(.plain)
                                }
                            }
                        }

                        VStack(alignment: .leading, spacing: 6) {
                            Text(L10n.tr("group.accent_color"))
                                .font(.caption.weight(.semibold))
                                .foregroundStyle(.primary.opacity(0.9))
                            HStack(spacing: 10) {
                                ForEach(TerminalGroup.presetColors, id: \.self) { hex in
                                    Button {
                                        accentColor = hex
                                    } label: {
                                        Circle()
                                            .fill(Color(hex: hex))
                                            .frame(width: 22, height: 22)
                                            .overlay(
                                                Circle()
                                                    .stroke(Color.primary, lineWidth: accentColor == hex ? 2.5 : 0)
                                                    .padding(-3)
                                            )
                                    }
                                    .buttonStyle(.plain)
                                }
                            }
                        }
                    }

                    FormCardSection(title: L10n.tr("group.section.mcp")) {
                        HStack {
                            Text(L10n.tr("group.default_mcp_access"))
                                .font(.callout)
                            Spacer()
                            Picker("", selection: $defaultMCPAccess) {
                                ForEach(MCPAccessLevel.allCases) { level in
                                    Text(level.displayName).tag(level)
                                }
                            }
                            .labelsHidden()
                            .frame(width: 220)
                        }
                    }

                    if let errorMessage {
                        Text(errorMessage)
                            .font(.caption)
                            .foregroundStyle(.red)
                    }
                }
                .padding(16)
            }

            Divider()

            HStack {
                Spacer()
                Button(L10n.tr("common.cancel")) { dismiss() }
                Button(existingGroup == nil ? L10n.tr("common.create") : L10n.tr("common.save")) {
                    save()
                }
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
            .padding(14)
        }
        .frame(width: 440, height: 470)
        .onAppear {
            if let existingGroup {
                name = existingGroup.name
                iconName = existingGroup.iconName
                accentColor = existingGroup.accentColor
                defaultMCPAccess = existingGroup.defaultMCPAccess
            }
        }
    }

    private func save() {
        do {
            if var updated = existingGroup {
                updated.name = name
                updated.iconName = iconName
                updated.accentColor = accentColor
                updated.defaultMCPAccess = defaultMCPAccess
                try coordinator.store.updateGroup(updated)
            } else {
                _ = try coordinator.store.createGroup(
                    name: name,
                    iconName: iconName,
                    accentColor: accentColor,
                    defaultMCPAccess: defaultMCPAccess
                )
            }
            dismiss()
        } catch {
            errorMessage = error.localizedDescription
        }
    }
}
