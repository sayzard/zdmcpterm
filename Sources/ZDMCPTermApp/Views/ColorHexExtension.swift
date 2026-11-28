import ZDMCPTermCore
import SwiftUI

extension Color {
    init(hex: String) {
        let cleaned = hex.trimmingCharacters(in: CharacterSet.alphanumerics.inverted)
        var int: UInt64 = 0
        Scanner(string: cleaned).scanHexInt64(&int)
        let r, g, b: Double
        if cleaned.count == 6 {
            r = Double((int >> 16) & 0xFF) / 255.0
            g = Double((int >> 8) & 0xFF) / 255.0
            b = Double(int & 0xFF) / 255.0
        } else {
            r = 0.37; g = 0.62; b = 1.0
        }
        self.init(.sRGB, red: r, green: g, blue: b, opacity: 1.0)
    }
}

extension TerminalSessionStatus {
    var indicatorColor: Color {
        switch self {
        case .running, .connecting: Color(hex: "#34D399")
        case .awaitingApproval: Color(hex: "#F59E0B")
        case .disconnected(let code):
            (code == nil || code == 0) ? Color.secondary.opacity(0.6) : Color(hex: "#F87171")
        case .idle: Color.secondary.opacity(0.4)
        }
    }

    var localizedLabel: String {
        switch self {
        case .idle: return L10n.tr("status.idle")
        case .connecting: return L10n.tr("status.connecting")
        case .running: return L10n.tr("status.running")
        case .awaitingApproval: return L10n.tr("status.awaiting_approval")
        case .disconnected(let code):
            if let code, code != 0 {
                return L10n.tr("status.disconnected_code", code)
            }
            return L10n.tr("status.disconnected")
        }
    }
}
