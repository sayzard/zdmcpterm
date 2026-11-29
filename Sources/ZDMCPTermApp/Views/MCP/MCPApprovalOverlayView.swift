import ZDMCPTermCore
import SwiftUI

struct MCPApprovalOverlayView: View {
    @Bindable var coordinator: AppCoordinator

    var body: some View {
        VStack(alignment: .trailing, spacing: 10) {
            ForEach(coordinator.approvalManager.pendingRequests) { req in
                MCPApprovalCardView(coordinator: coordinator, req: req)
            }
        }
        .frame(maxWidth: 465)
    }
}

private struct MCPApprovalCardView: View {
    @Bindable var coordinator: AppCoordinator
    let req: MCPApprovalRequest

    @State private var selectedMinutes: Int

    init(coordinator: AppCoordinator, req: MCPApprovalRequest) {
        self.coordinator = coordinator
        self.req = req
        let initial = req.requestedDurationMinutes ?? coordinator.store.securityPolicy.temporaryApprovalMinutes
        self._selectedMinutes = State(initialValue: max(1, initial))
    }

    private var supportsTimedGrant: Bool {
        req.isPreApproval || req.targetTerminalId != nil
    }

    private var durationPresets: [Int] {
        ApprovalDurationFormatter.buildPresets(
            requestedMinutes: req.requestedDurationMinutes,
            defaultMinutes: coordinator.store.securityPolicy.temporaryApprovalMinutes
        )
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: req.isPreApproval ? "checkmark.shield.fill" : "exclamationmark.shield.fill")
                    .font(.title3)
                    .foregroundStyle(.orange)
                VStack(alignment: .leading, spacing: 1) {
                    Text(req.isPreApproval ? L10n.tr("approval.mcp.pre_title") : L10n.tr("approval.mcp.exec_title"))
                        .font(.headline)
                    Text(L10n.tr("approval.mcp.tool_label", req.toolName))
                        .font(.caption2.monospaced())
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
                        .background(Color.orange.opacity(0.16))
                        .foregroundStyle(.orange)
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
                Text(L10n.tr("approval.target_label"))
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

            Text(req.commandPreview)
                .font(.system(.callout, design: .monospaced))
                .textSelection(.enabled)
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Color(nsColor: .textBackgroundColor))
                .clipShape(RoundedRectangle(cornerRadius: 6))

            VStack(alignment: .leading, spacing: 3) {
                ForEach(req.reasons, id: \.self) { reason in
                    Label(reason, systemImage: "info.circle")
                        .font(.caption2)
                        .foregroundStyle(.orange)
                }
            }

            if supportsTimedGrant {
                ApprovalDurationSelector(
                    label: L10n.tr("approval.duration_label"),
                    presets: durationPresets,
                    selectedMinutes: $selectedMinutes
                )
            }

            HStack(spacing: 6) {
                Button(L10n.tr("approval.reject"), role: .destructive) {
                    coordinator.rejectApproval(req)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)

                Spacer()

                if req.isPreApproval {
                    Button(L10n.tr("approval.always_allow")) {
                        coordinator.resolveApprovalAlways(req)
                    }
                    .buttonStyle(.bordered)
                    .tint(Color(hex: "#34D399"))
                    .controlSize(.small)
                    .help(L10n.tr("approval.always_allow.help"))

                    Button(L10n.tr("approval.allow_once")) {
                        coordinator.resolveApprovalOnce(req)
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)

                    Button(L10n.tr("approval.allow_for_duration", ApprovalDurationFormatter.shortLabel(selectedMinutes))) {
                        coordinator.resolveApprovalTemporarily(req, minutes: selectedMinutes)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(.orange)
                    .controlSize(.small)
                    .help(L10n.tr("approval.allow_for_duration.help"))
                } else {
                    if req.targetTerminalId != nil {
                        Button(L10n.tr("approval.always_allow")) {
                            coordinator.resolveApprovalAlways(req)
                        }
                        .buttonStyle(.bordered)
                        .tint(Color(hex: "#34D399"))
                        .controlSize(.small)
                        .help(L10n.tr("approval.always_allow.help"))

                        Button(L10n.tr("approval.allow_for_duration", ApprovalDurationFormatter.shortLabel(selectedMinutes))) {
                            coordinator.resolveApprovalTemporarily(req, minutes: selectedMinutes)
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                        .help(L10n.tr("approval.allow_for_duration.help"))
                    }

                    Button(L10n.tr("approval.allow_once")) {
                        coordinator.resolveApprovalOnce(req)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(.orange)
                    .controlSize(.small)
                }
            }
        }
        .padding(14)
        .background(ApprovalCardMouseShield())
        .background(.regularMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 12))
        .overlay(
            RoundedRectangle(cornerRadius: 12)
                .stroke(Color.orange.opacity(0.75), lineWidth: 1.5)
        )
        .shadow(color: .black.opacity(0.28), radius: 14, y: 6)
    }
}
