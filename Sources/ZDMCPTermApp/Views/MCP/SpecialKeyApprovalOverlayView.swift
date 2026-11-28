import ZDMCPTermCore
import SwiftUI

/// Dedicated floating approval overlay for ephemeral special keys (slots 1..3).
/// Intentionally separate in both state and visual styling from general MCP command approvals.
struct SpecialKeyApprovalOverlayView: View {
    @Bindable var coordinator: AppCoordinator

    var body: some View {
        VStack(alignment: .trailing, spacing: 10) {
            ForEach(coordinator.specialKeyApprovalManager.pendingRequests) { req in
                SpecialKeyApprovalCardView(coordinator: coordinator, req: req)
            }
        }
        .frame(maxWidth: 460)
    }
}

private struct SpecialKeyApprovalCardView: View {
    @Bindable var coordinator: AppCoordinator
    let req: SpecialKeyApprovalRequest

    @State private var selectedMinutes: Int

    private let basePresets: [Int] = [10, 30, 60, 120, 240]

    init(coordinator: AppCoordinator, req: SpecialKeyApprovalRequest) {
        self.coordinator = coordinator
        self.req = req
        let initial = req.requestedDurationMinutes ?? coordinator.specialKeyApprovalManager.defaultGrantMinutes
        self._selectedMinutes = State(initialValue: max(1, initial))
    }

    private var durationPresets: [Int] {
        var set = Set(basePresets)
        if let requested = req.requestedDurationMinutes {
            set.insert(max(1, requested))
        }
        return set.sorted()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: "key.viewfinder")
                    .font(.title3)
                    .foregroundStyle(.indigo)
                VStack(alignment: .leading, spacing: 1) {
                    Text(req.isPreApproval ? L10n.tr("approval.key.pre_title") : L10n.tr("approval.key.exec_title"))
                        .font(.headline)
                    Text(
                        req.isPreApproval
                            ? L10n.tr("approval.key.pre_subtitle", req.slot, req.keyLabel)
                            : L10n.tr("approval.key.exec_subtitle", req.slot, req.keyLabel)
                    )
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                }
                Spacer()
                TimelineView(.periodic(from: .now, by: 1)) { context in
                    let elapsed = Int(context.date.timeIntervalSince(req.createdAt))
                    let remaining = max(0, req.timeoutSeconds - elapsed)
                    Text(L10n.tr("common.seconds_short", remaining))
                        .font(.caption2.monospacedDigit().weight(.medium))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.indigo.opacity(0.16))
                        .foregroundStyle(.indigo)
                        .clipShape(Capsule())
                }
                if req.isPreApproval {
                    Text(L10n.tr("approval.badge.pre_approval"))
                        .font(.caption2.bold())
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.accentColor.opacity(0.2))
                        .foregroundStyle(Color.accentColor)
                        .clipShape(Capsule())
                }
                Text(L10n.tr("approval.key.badge", req.slot))
                    .font(.caption2.bold())
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2)
                    .background(Color.indigo.opacity(0.2))
                    .foregroundStyle(.indigo)
                    .clipShape(Capsule())
                if req.targetKind == .ssh {
                    Text(L10n.tr("approval.badge.ssh"))
                        .font(.caption2.bold())
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.red.opacity(0.2))
                        .foregroundStyle(.red)
                        .clipShape(Capsule())
                }
            }

            HStack(spacing: 6) {
                Text(L10n.tr("approval.key.target_label"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Text(req.targetName)
                    .font(.caption.weight(.semibold))
                if let group = req.targetGroup {
                    Text("(\(group))")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }

            Text(req.maskedPreview)
                .font(.system(.callout, design: .monospaced))
                .textSelection(.enabled)
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Color(nsColor: .textBackgroundColor))
                .clipShape(RoundedRectangle(cornerRadius: 6))

            VStack(alignment: .leading, spacing: 3) {
                ForEach(req.reasons, id: \.self) { reason in
                    Label(reason, systemImage: "lock.shield")
                        .font(.caption2)
                        .foregroundStyle(.indigo)
                }
            }

            HStack(spacing: 5) {
                Text(L10n.tr("approval.key.duration_label"))
                    .font(.caption2.weight(.semibold))
                    .foregroundStyle(.secondary)
                ForEach(durationPresets, id: \.self) { mins in
                    Button(shortDurationLabel(mins)) {
                        selectedMinutes = mins
                    }
                    .buttonStyle(.plain)
                    .font(.caption2.weight(selectedMinutes == mins ? .semibold : .regular))
                    .padding(.horizontal, 7)
                    .padding(.vertical, 3)
                    .background(
                        RoundedRectangle(cornerRadius: 5)
                            .fill(selectedMinutes == mins ? Color.indigo.opacity(0.22) : Color.secondary.opacity(0.1))
                    )
                    .foregroundStyle(selectedMinutes == mins ? Color.indigo : .secondary)
                }
                Spacer()
            }

            HStack(spacing: 6) {
                Button(L10n.tr("approval.reject"), role: .destructive) {
                    coordinator.rejectSpecialKeyApproval(req)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)

                Spacer()

                Button(L10n.tr("approval.key.until_quit")) {
                    coordinator.resolveSpecialKeyApprovalUntilExit(req)
                }
                .buttonStyle(.bordered)
                .tint(Color(hex: "#34D399"))
                .controlSize(.small)
                .help(L10n.tr("approval.key.until_quit.help", req.slot))

                Button(L10n.tr("approval.key.once")) {
                    coordinator.resolveSpecialKeyApprovalOnce(req)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .help(L10n.tr("approval.key.once.help", req.slot))

                Button(L10n.tr("approval.allow_for_duration", shortDurationLabel(selectedMinutes))) {
                    coordinator.specialKeyApprovalManager.defaultGrantMinutes = selectedMinutes
                    coordinator.resolveSpecialKeyApprovalForDuration(req, minutes: selectedMinutes)
                }
                .buttonStyle(.borderedProminent)
                .tint(.indigo)
                .controlSize(.small)
                .help(L10n.tr("approval.key.allow_duration.help", req.slot))
            }
        }
        .padding(14)
        .background(.regularMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 12))
        .overlay(
            RoundedRectangle(cornerRadius: 12)
                .stroke(Color.indigo.opacity(0.75), lineWidth: 1.5)
        )
        .shadow(color: .black.opacity(0.28), radius: 14, y: 6)
    }

    private func shortDurationLabel(_ minutes: Int) -> String {
        if minutes >= 60 && minutes % 60 == 0 {
            return L10n.tr("common.hours_short", minutes / 60)
        }
        return L10n.tr("common.minutes_short", minutes)
    }
}
