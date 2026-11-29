import AppKit
import SwiftUI
import ZDMCPTermCore

enum ApprovalDurationFormatter {
    static let standardPresets: [Int] = [10, 30, 60, 120, 240, 480]

    static func buildPresets(
        requestedMinutes: Int?,
        defaultMinutes: Int
    ) -> [Int] {
        var set = Set(standardPresets)
        if let requested = requestedMinutes {
            set.insert(max(1, requested))
        }
        set.insert(max(1, defaultMinutes))
        return set.sorted()
    }

    static func shortLabel(_ minutes: Int) -> String {
        if minutes >= 60 && minutes % 60 == 0 {
            return L10n.tr("common.hours_short", minutes / 60)
        }
        return L10n.tr("common.minutes_short", minutes)
    }
}

/// Native AppKit-backed segmented duration selector (`NSSegmentedControl`) so every preset option
/// is unmistakably interactive and immune to hit-test interception by the underlying Metal terminal view.
struct ApprovalDurationSelector: View {
    let label: String
    let presets: [Int]
    @Binding var selectedMinutes: Int
    var onSelect: ((Int) -> Void)? = nil

    var body: some View {
        HStack(spacing: 8) {
            Text(label)
                .font(.caption2.weight(.semibold))
                .foregroundStyle(.secondary)
                .fixedSize()

            Picker("", selection: Binding(
                get: { selectedMinutes },
                set: { newValue in
                    selectedMinutes = newValue
                    onSelect?(newValue)
                }
            )) {
                ForEach(presets, id: \.self) { mins in
                    Text(ApprovalDurationFormatter.shortLabel(mins))
                        .tag(mins)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .controlSize(.small)
        }
    }
}

/// AppKit mouse-event shield placed behind floating approval cards so clicks on the card
/// respond immediately (`acceptsFirstMouse`) and never leak through to `GhosttyTerminal.TerminalView`.
struct ApprovalCardMouseShield: NSViewRepresentable {
    func makeNSView(context: Context) -> ShieldNSView {
        ShieldNSView()
    }

    func updateNSView(_ nsView: ShieldNSView, context: Context) {}

    final class ShieldNSView: NSView {
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool {
            true
        }

        override func mouseDown(with event: NSEvent) {}
        override func mouseUp(with event: NSEvent) {}
        override func rightMouseDown(with event: NSEvent) {}
    }
}
