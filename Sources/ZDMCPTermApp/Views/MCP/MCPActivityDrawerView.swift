import ZDMCPTermCore
import SwiftUI

struct MCPActivityDrawerView: View {
    @Bindable var coordinator: AppCoordinator

    private static let timeFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        return f
    }()

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Label(L10n.tr("activity.title"), systemImage: "waveform.path.ecg")
                    .font(.callout.weight(.semibold))
                Spacer()
                Button(L10n.tr("common.clear")) {
                    coordinator.approvalManager.clearActivityLog()
                }
                .controlSize(.mini)
                .disabled(coordinator.approvalManager.activityLog.isEmpty)

                Button {
                    coordinator.isShowingActivityDrawer = false
                } label: {
                    Image(systemName: "xmark")
                        .font(.caption)
                }
                .buttonStyle(.plain)
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 10)

            Divider()

            if coordinator.approvalManager.activityLog.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "tray")
                        .font(.title2)
                        .foregroundStyle(.secondary)
                    Text(L10n.tr("activity.empty"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Button(L10n.tr("activity.open_settings")) {
                        coordinator.isShowingMCPSettings = true
                    }
                    .controlSize(.small)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView {
                    LazyVStack(spacing: 6) {
                        ForEach(coordinator.approvalManager.activityLog) { entry in
                            entryCard(entry)
                        }
                    }
                    .padding(10)
                }
            }
        }
        .background(Color(nsColor: .controlBackgroundColor).opacity(0.5))
    }

    private func entryCard(_ entry: MCPActivityEntry) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 6) {
                Circle()
                    .fill(outcomeColor(entry.outcome))
                    .frame(width: 7, height: 7)
                Text(entry.toolName)
                    .font(.caption.monospaced().weight(.semibold))
                Spacer()
                Text(Self.timeFormatter.string(from: entry.timestamp))
                    .font(.caption2.monospacedDigit())
                    .foregroundStyle(.tertiary)
            }

            Text(entry.targetDescription)
                .font(.caption2.weight(.medium))
                .foregroundStyle(.secondary)

            if let cmd = entry.commandPreview, !cmd.isEmpty {
                Text(cmd)
                    .font(.system(size: 11, design: .monospaced))
                    .lineLimit(2)
                    .padding(5)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Color(nsColor: .textBackgroundColor).opacity(0.8))
                    .clipShape(RoundedRectangle(cornerRadius: 4))
            }

            Text(entry.detail)
                .font(.caption2)
                .foregroundStyle(.secondary)
        }
        .padding(8)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).stroke(Color.primary.opacity(0.08), lineWidth: 1))
    }

    private func outcomeColor(_ outcome: MCPActivityOutcome) -> Color {
        switch outcome {
        case .succeeded, .approved: Color(hex: "#34D399")
        case .pendingApproval: Color(hex: "#F59E0B")
        case .rejected, .blocked, .failed: Color(hex: "#F87171")
        }
    }
}
