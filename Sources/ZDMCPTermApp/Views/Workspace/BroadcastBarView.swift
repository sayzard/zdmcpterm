import ZDMCPTermCore
import SwiftUI

struct BroadcastBarView: View {
    @Bindable var coordinator: AppCoordinator

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 10) {
                Label(L10n.tr("broadcast.title"), systemImage: "antenna.radiowaves.left.and.right")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.orange)

                Picker(L10n.tr("broadcast.target_group"), selection: $coordinator.broadcastTargetGroupId) {
                    ForEach(coordinator.store.groups) { group in
                        Text(group.name).tag(Optional(group.id))
                    }
                }
                .labelsHidden()
                .frame(width: 150)
                .controlSize(.small)

                let selected = coordinator.broadcastSelectedProfiles
                let eligible = coordinator.broadcastEligibleProfiles
                Text(L10n.tr("broadcast.active_targets", selected.count, eligible.count))
                    .font(.caption2.monospacedDigit())
                    .foregroundStyle(.secondary)

                if selected.contains(where: { $0.kind == .ssh }) {
                    Label(L10n.tr("broadcast.includes_ssh"), systemImage: "exclamationmark.shield.fill")
                        .font(.caption2.weight(.medium))
                        .foregroundStyle(.orange)
                }

                Spacer()

                Toggle(L10n.tr("broadcast.live_keystrokes"), isOn: $coordinator.isLiveKeystrokeBroadcastEnabled)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .font(.caption)

                Button {
                    coordinator.isShowingBroadcastBar = false
                    coordinator.isLiveKeystrokeBroadcastEnabled = false
                } label: {
                    Image(systemName: "xmark")
                        .font(.caption)
                }
                .buttonStyle(.plain)
            }

            // Target chips for selective inclusion/exclusion
            if !coordinator.broadcastEligibleProfiles.isEmpty {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        ForEach(coordinator.broadcastEligibleProfiles) { profile in
                            let included = !coordinator.broadcastExcludedProfileIds.contains(profile.id)
                            Button {
                                if included {
                                    coordinator.broadcastExcludedProfileIds.insert(profile.id)
                                } else {
                                    coordinator.broadcastExcludedProfileIds.remove(profile.id)
                                }
                            } label: {
                                HStack(spacing: 4) {
                                    Image(systemName: included ? "checkmark.circle.fill" : "circle")
                                        .font(.caption2)
                                    Text(profile.uniqueName)
                                        .font(.caption2.weight(.medium))
                                    if profile.kind == .ssh {
                                        Text("SSH")
                                            .font(.system(size: 8, weight: .bold, design: .monospaced))
                                            .opacity(0.75)
                                    }
                                }
                                .padding(.horizontal, 8)
                                .padding(.vertical, 3)
                                .background(included ? Color.orange.opacity(0.2) : Color.secondary.opacity(0.12))
                                .foregroundStyle(included ? Color.orange : .secondary)
                                .clipShape(Capsule())
                            }
                            .buttonStyle(.plain)
                        }
                    }
                }
            } else {
                Text(L10n.tr("broadcast.no_active_terminals"))
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }

            // Command input row
            HStack(spacing: 8) {
                StyledTextBox(
                    placeholder: L10n.tr("broadcast.command_placeholder"),
                    text: $coordinator.broadcastCommandText,
                    isMonospaced: true,
                    showClearButton: true,
                    onSubmit: {
                        coordinator.sendGroupBroadcastCommand()
                    }
                )

                Button(L10n.tr("broadcast.send")) {
                    coordinator.sendGroupBroadcastCommand()
                }
                .buttonStyle(.borderedProminent)
                .tint(.orange)
                .controlSize(.small)
                .disabled(
                    coordinator.broadcastSelectedProfiles.isEmpty
                        || coordinator.broadcastCommandText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                )
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 9)
        .background(Color(nsColor: .controlBackgroundColor))
    }
}
