import ZDMCPTermCore
import SwiftUI

struct SpecialKeysSheet: View {
    @Bindable var coordinator: AppCoordinator
    @Environment(\.dismiss) private var dismiss

    @State private var labels: [Int: String] = [1: "", 2: "", 3: ""]
    @State private var values: [Int: String] = [1: "", 2: "", 3: ""]
    @State private var appendEnters: [Int: Bool] = [1: false, 2: false, 3: false]
    @State private var revealedSlots: Set<Int> = []
    @State private var statusBanner: String?

    private let quickGrantMinutes: [Int] = [10, 30, 60, 120, 240, 480]

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L10n.tr("special_keys.title"))
                        .font(.headline)
                    Text(L10n.tr("special_keys.subtitle"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                SheetCloseButton { dismiss() }
            }
            .padding(16)

            Divider()

            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    VStack(alignment: .leading, spacing: 5) {
                        HStack(spacing: 8) {
                            Image(systemName: "memorychip")
                                .font(.callout)
                                .foregroundStyle(.orange)
                            Text(L10n.tr("special_keys.notice.ephemeral"))
                                .font(.caption.weight(.medium))
                        }
                        HStack(spacing: 8) {
                            Image(systemName: "lock.shield")
                                .font(.callout)
                                .foregroundStyle(.indigo)
                            Text(L10n.tr("special_keys.notice.separated"))
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                    .padding(10)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Color.indigo.opacity(0.08))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8)
                            .stroke(Color.indigo.opacity(0.28), lineWidth: 1)
                    )
                    .clipShape(RoundedRectangle(cornerRadius: 8))

                    ForEach(SpecialKeyStore.validSlots, id: \.self) { slot in
                        slotCard(slot)
                    }
                }
                .padding(16)
            }

            Divider()

            HStack(spacing: 10) {
                Button(L10n.tr("common.clear_all"), role: .destructive) {
                    for slot in SpecialKeyStore.validSlots {
                        labels[slot] = ""
                        values[slot] = ""
                        appendEnters[slot] = false
                    }
                    coordinator.specialKeyStore.clearAll()
                    statusBanner = L10n.tr("special_keys.cleared_all_banner")
                }
                .controlSize(.small)

                Button(L10n.tr("special_keys.revoke_all_grants")) {
                    coordinator.specialKeyStore.revokeAllMCPGrants()
                    statusBanner = L10n.tr("special_keys.revoked_all_banner")
                }
                .controlSize(.small)
                .disabled(coordinator.specialKeyStore.mcpGrants.isEmpty)

                if let statusBanner {
                    Text(statusBanner)
                        .font(.caption)
                        .foregroundStyle(Color(hex: "#34D399"))
                        .lineLimit(1)
                }

                Spacer()

                Button(L10n.tr("common.cancel")) { dismiss() }
                Button(L10n.tr("common.save")) {
                    saveAll()
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
            .padding(14)
        }
        .frame(width: 650, height: 690)
        .onAppear {
            loadFromStore()
        }
    }

    private func slotCard(_ slot: Int) -> some View {
        let currentValue = values[slot] ?? ""
        let isHighlighted = coordinator.focusedSpecialKeySlot == slot
        let isRevealed = revealedSlots.contains(slot)
        let activeGrant = coordinator.specialKeyStore.activeGrant(forSlot: slot)

        return VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                HStack(spacing: 5) {
                    Image(systemName: "key.fill")
                        .font(.caption)
                    Text(L10n.tr("special_keys.slot_title", slot))
                        .font(.callout.weight(.semibold))
                }
                .foregroundStyle(currentValue.isEmpty ? .secondary : Color.accentColor)

                Text("⌘⌥\(slot)")
                    .font(.system(size: 10, weight: .medium, design: .monospaced))
                    .padding(.horizontal, 5)
                    .padding(.vertical, 2)
                    .background(Color.secondary.opacity(0.14))
                    .foregroundStyle(.secondary)
                    .clipShape(RoundedRectangle(cornerRadius: 4))

                if currentValue.isEmpty {
                    Text(L10n.tr("special_keys.unconfigured"))
                        .font(.caption2)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.secondary.opacity(0.12))
                        .foregroundStyle(.secondary)
                        .clipShape(Capsule())
                } else {
                    Text(L10n.tr("special_keys.configured_chars", currentValue.count))
                        .font(.caption2.monospacedDigit())
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color(hex: "#34D399").opacity(0.16))
                        .foregroundStyle(Color(hex: "#34D399"))
                        .clipShape(Capsule())
                }

                Spacer()

                if let activeGrant {
                    TimelineView(.periodic(from: .now, by: 5)) { context in
                        if activeGrant.isActive(at: context.date) {
                            HStack(spacing: 5) {
                                RoundedRectangle(cornerRadius: 1.5)
                                    .fill(Color(hex: "#34D399"))
                                    .frame(width: 6, height: 6)
                                Text(L10n.tr("special_keys.grant_active", activeGrant.statusDescription(at: context.date)))
                                    .font(.caption2.weight(.medium))
                                    .foregroundStyle(Color(hex: "#34D399"))
                            }
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3)
                            .background(Color(hex: "#34D399").opacity(0.12))
                            .clipShape(Capsule())
                        }
                    }
                } else {
                    Text(L10n.tr("special_keys.grant_ask"))
                        .font(.caption2)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 3)
                        .background(Color.indigo.opacity(0.12))
                        .foregroundStyle(.indigo)
                        .clipShape(Capsule())
                }

                if !currentValue.isEmpty || !(labels[slot] ?? "").isEmpty {
                    Button(L10n.tr("common.clear")) {
                        labels[slot] = ""
                        values[slot] = ""
                        appendEnters[slot] = false
                        coordinator.specialKeyStore.clear(slot: slot)
                        statusBanner = L10n.tr("special_keys.cleared_slot_banner", slot)
                    }
                    .buttonStyle(.borderless)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                }
            }

            HStack(spacing: 10) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(L10n.tr("special_keys.alias"))
                        .font(.caption2.weight(.semibold))
                        .foregroundStyle(.secondary)
                    StyledTextBox(
                        placeholder: slotPlaceholderLabel(slot),
                        text: bindingForLabel(slot),
                        showClearButton: true
                    )
                }
                .frame(width: 190)

                VStack(alignment: .leading, spacing: 4) {
                    HStack {
                        Text(L10n.tr("special_keys.secret_label"))
                            .font(.caption2.weight(.semibold))
                            .foregroundStyle(.secondary)
                        Spacer()
                        Button {
                            if isRevealed {
                                revealedSlots.remove(slot)
                            } else {
                                revealedSlots.insert(slot)
                            }
                        } label: {
                            Label(isRevealed ? L10n.tr("special_keys.hide") : L10n.tr("special_keys.show"), systemImage: isRevealed ? "eye.slash" : "eye")
                                .font(.caption2)
                        }
                        .buttonStyle(.plain)
                        .foregroundStyle(.secondary)
                    }

                    secretInputField(slot: slot, isRevealed: isRevealed)
                }
            }

            // Independent per-key MCP authorization bar
            HStack(spacing: 6) {
                Text(L10n.tr("special_keys.mcp_grant_bar"))
                    .font(.caption2.weight(.semibold))
                    .foregroundStyle(.secondary)

                ForEach(quickGrantMinutes, id: \.self) { mins in
                    let durLabel = shortDurationLabel(mins)
                    Button(durLabel) {
                        saveSlot(slot)
                        coordinator.specialKeyStore.grantMCPAccess(forSlot: slot, minutes: mins)
                        statusBanner = L10n.tr("special_keys.granted_banner", slot, durLabel)
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.mini)
                    .disabled(currentValue.isEmpty)
                }

                Button(L10n.tr("special_keys.until_quit")) {
                    saveSlot(slot)
                    coordinator.specialKeyStore.grantMCPAccessUntilExit(forSlot: slot)
                    statusBanner = L10n.tr("special_keys.granted_until_quit_banner", slot)
                }
                .buttonStyle(.bordered)
                .controlSize(.mini)
                .disabled(currentValue.isEmpty)

                if activeGrant != nil {
                    Button(L10n.tr("special_keys.revoke_grant")) {
                        coordinator.specialKeyStore.revokeMCPGrant(forSlot: slot)
                        statusBanner = L10n.tr("special_keys.revoked_slot_banner", slot)
                    }
                    .buttonStyle(.bordered)
                    .tint(.orange)
                    .controlSize(.mini)
                }

                Spacer()
            }

            HStack {
                Toggle(L10n.tr("special_keys.append_enter"), isOn: bindingForAppendEnter(slot))
                    .toggleStyle(.checkbox)
                    .font(.caption)

                Spacer()

                Button {
                    saveSlot(slot)
                    coordinator.triggerSpecialKey(slot: slot)
                } label: {
                    Label(L10n.tr("special_keys.send_now"), systemImage: "paperplane")
                        .font(.caption)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .disabled(currentValue.isEmpty || coordinator.focusedSessionId == nil)
            }
        }
        .padding(14)
        .background(
            RoundedRectangle(cornerRadius: 10)
                .fill(Color(nsColor: .controlBackgroundColor).opacity(0.6))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 10)
                .stroke(
                    isHighlighted ? Color.accentColor.opacity(0.85) : Color.primary.opacity(0.1),
                    lineWidth: isHighlighted ? 1.5 : 1
                )
        )
    }

    private func secretInputField(slot: Int, isRevealed: Bool) -> some View {
        HStack(spacing: 6) {
            if isRevealed {
                TextField(
                    "",
                    text: bindingForValue(slot),
                    prompt: Text(L10n.tr("special_keys.secret_placeholder")).foregroundStyle(Color.secondary.opacity(0.7))
                )
                .textFieldStyle(.plain)
                .font(.system(.callout, design: .monospaced))
            } else {
                SecureField(
                    "",
                    text: bindingForValue(slot),
                    prompt: Text(L10n.tr("special_keys.secret_placeholder")).foregroundStyle(Color.secondary.opacity(0.7))
                )
                .textFieldStyle(.plain)
                .font(.system(.callout, design: .monospaced))
            }

            if !(values[slot] ?? "").isEmpty {
                Button {
                    values[slot] = ""
                } label: {
                    Image(systemName: "xmark.circle.fill")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(
            RoundedRectangle(cornerRadius: 7)
                .fill(Color(nsColor: .textBackgroundColor))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 7)
                .stroke(Color.primary.opacity(0.22), lineWidth: 1)
        )
    }

    private func shortDurationLabel(_ minutes: Int) -> String {
        if minutes >= 60 && minutes % 60 == 0 {
            return L10n.tr("common.hours_short", minutes / 60)
        }
        return L10n.tr("common.minutes_short", minutes)
    }

    private func slotPlaceholderLabel(_ slot: Int) -> String {
        switch slot {
        case 1: return L10n.tr("special_keys.alias_placeholder_1")
        case 2: return L10n.tr("special_keys.alias_placeholder_2")
        default: return L10n.tr("special_keys.alias_placeholder_3")
        }
    }

    private func bindingForLabel(_ slot: Int) -> Binding<String> {
        Binding(
            get: { labels[slot] ?? "" },
            set: { labels[slot] = $0 }
        )
    }

    private func bindingForValue(_ slot: Int) -> Binding<String> {
        Binding(
            get: { values[slot] ?? "" },
            set: { values[slot] = $0 }
        )
    }

    private func bindingForAppendEnter(_ slot: Int) -> Binding<Bool> {
        Binding(
            get: { appendEnters[slot] ?? false },
            set: { appendEnters[slot] = $0 }
        )
    }

    private func loadFromStore() {
        for slot in coordinator.specialKeyStore.slots {
            labels[slot.slot] = slot.label
            values[slot.slot] = slot.value
            appendEnters[slot.slot] = slot.appendEnter
        }
    }

    private func saveSlot(_ slot: Int) {
        coordinator.specialKeyStore.update(
            slot: slot,
            label: labels[slot] ?? "",
            value: values[slot] ?? "",
            appendEnter: appendEnters[slot] ?? false
        )
    }

    private func saveAll() {
        for slot in SpecialKeyStore.validSlots {
            saveSlot(slot)
        }
    }
}
