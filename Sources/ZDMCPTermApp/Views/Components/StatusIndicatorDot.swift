import ZDMCPTermCore
import SwiftUI

/// Live connection LED indicator:
/// - `.connecting`: blinks green while SSH handshake / authentication is in progress
/// - `.running`: steady solid green once connected
/// - `.awaitingApproval`: blinks amber while awaiting MCP confirmation
/// - `.idle` / `.disconnected`: steady gray or red
struct StatusIndicatorDot: View {
    let status: TerminalSessionStatus
    var size: CGFloat = 8

    @State private var isDimmed = false

    private var shouldBlink: Bool {
        switch status {
        case .connecting, .awaitingApproval: true
        case .running, .idle, .disconnected: false
        }
    }

    private var blinkDuration: Double {
        status == .connecting ? 0.65 : 0.45
    }

    var body: some View {
        ZStack {
            if shouldBlink {
                Circle()
                    .fill(status.indicatorColor.opacity(isDimmed ? 0.08 : 0.55))
                    .frame(width: size + 5, height: size + 5)
                    .scaleEffect(isDimmed ? 0.80 : 1.18)
            } else if status == .running {
                Circle()
                    .fill(status.indicatorColor.opacity(0.28))
                    .frame(width: size + 4, height: size + 4)
            }

            Circle()
                .fill(status.indicatorColor)
                .frame(width: size, height: size)
                .opacity(shouldBlink ? (isDimmed ? 0.22 : 1.0) : 1.0)
        }
        .frame(width: size + 5, height: size + 5)
        .contentShape(Circle())
        .help(statusHelpText)
        .onAppear {
            syncAnimation()
        }
        .onChange(of: status) { _, _ in
            syncAnimation()
        }
    }

    private var statusHelpText: String {
        switch status {
        case .running:
            return L10n.tr("led.running")
        case .connecting:
            return L10n.tr("led.connecting")
        case .awaitingApproval:
            return L10n.tr("led.awaiting_approval")
        case .disconnected(let exitCode):
            if let exitCode {
                return L10n.tr("led.disconnected_code", exitCode)
            }
            return L10n.tr("led.disconnected")
        case .idle:
            return L10n.tr("led.idle")
        }
    }

    private func syncAnimation() {
        if shouldBlink {
            isDimmed = false
            withAnimation(.easeInOut(duration: blinkDuration).repeatForever(autoreverses: true)) {
                isDimmed = true
            }
        } else {
            withAnimation(.easeOut(duration: 0.15)) {
                isDimmed = false
            }
        }
    }
}

/// Distinct rounded-square indicator for MCP authorization state so it is never confused
/// with the circular terminal connection LED (`StatusIndicatorDot`).
struct MCPAccessSquareBadge: View {
    enum State {
        case autoApprove
        case temporaryApproved(expiresAt: Date)
        case alwaysAsk
        case readOnly
    }

    let state: State
    var size: CGFloat = 13

    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 3)
                .fill(tintColor.opacity(0.22))
            RoundedRectangle(cornerRadius: 3)
                .stroke(tintColor.opacity(0.85), lineWidth: 1)
            Image(systemName: iconName)
                .font(.system(size: max(6.5, size * 0.54), weight: .bold))
                .foregroundStyle(tintColor)
        }
        .frame(width: size, height: size)
        .contentShape(Rectangle())
        .help(tooltipText)
    }

    private var tintColor: Color {
        switch state {
        case .autoApprove, .temporaryApproved:
            return Color(hex: "#34D399")
        case .alwaysAsk:
            return .orange
        case .readOnly:
            return Color(hex: "#F87171")
        }
    }

    private var iconName: String {
        switch state {
        case .autoApprove:
            return "checkmark"
        case .temporaryApproved:
            return "clock"
        case .alwaysAsk:
            return "exclamationmark"
        case .readOnly:
            return "lock.fill"
        }
    }

    private var tooltipText: String {
        switch state {
        case .autoApprove:
            return L10n.tr("badge.mcp.auto_approve")
        case .temporaryApproved(let expiresAt):
            let remainingSec = max(0, Int(ceil(expiresAt.timeIntervalSinceNow)))
            let remainingText = remainingSec >= 60
                ? L10n.tr("common.minutes_short", Int(ceil(Double(remainingSec) / 60.0)))
                : L10n.tr("common.seconds_short", remainingSec)
            return L10n.tr("badge.mcp.temporary", remainingText)
        case .alwaysAsk:
            return L10n.tr("badge.mcp.always_ask")
        case .readOnly:
            return L10n.tr("badge.mcp.read_only")
        }
    }
}
