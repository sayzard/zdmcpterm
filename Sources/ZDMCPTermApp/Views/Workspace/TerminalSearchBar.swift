import AppKit
import SwiftUI
import ZDMCPTermCore

/// Find bar over one terminal pane. Ghostty searches the screen and scrollback and highlights
/// the matches; this bar edits the needle, moves between matches, and shows the count.
struct TerminalSearchBar: View {
    let controller: GhosttySessionController

    @FocusState private var isFieldFocused: Bool

    private var needle: Binding<String> {
        Binding(
            get: { controller.searchNeedle },
            set: { controller.updateSearchNeedle($0) }
        )
    }

    private var matchLabel: String? {
        guard !controller.searchNeedle.isEmpty, let total = controller.searchMatchCount else { return nil }
        if total == 0 {
            return L10n.tr("search.no_results")
        }
        if let index = controller.searchSelectedIndex {
            return "\(index + 1)/\(total)"
        }
        return "-/\(total)"
    }

    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass")
                .font(.caption)
                .foregroundStyle(.secondary)

            TextField(
                "",
                text: needle,
                prompt: Text(L10n.tr("search.placeholder")).foregroundStyle(Color.secondary.opacity(0.7))
            )
            .textFieldStyle(.plain)
            .font(.callout)
            .frame(width: 180)
            .focused($isFieldFocused)
            .onSubmit {
                // Return finds the next match and Shift-Return the previous one.
                if NSEvent.modifierFlags.contains(.shift) {
                    controller.findPrevious()
                } else {
                    controller.findNext()
                }
                isFieldFocused = true
            }
            .onKeyPress(.escape) {
                controller.dismissSearch()
                return .handled
            }
            .onExitCommand {
                controller.dismissSearch()
            }

            if let matchLabel {
                Text(matchLabel)
                    .font(.caption.monospacedDigit())
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

            Divider()
                .frame(height: 14)

            barButton("chevron.up", helpKey: "search.previous.help") {
                controller.findPrevious()
            }
            .disabled(controller.searchNeedle.isEmpty)

            barButton("chevron.down", helpKey: "search.next.help") {
                controller.findNext()
            }
            .disabled(controller.searchNeedle.isEmpty)

            barButton("xmark", helpKey: "search.close.help") {
                controller.dismissSearch()
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(.regularMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 8))
        .overlay(
            RoundedRectangle(cornerRadius: 8)
                .stroke(Color.primary.opacity(0.16), lineWidth: 1)
        )
        .shadow(color: .black.opacity(0.25), radius: 8, y: 3)
        .onAppear {
            DispatchQueue.main.async {
                isFieldFocused = true
            }
        }
        .onChange(of: controller.searchFocusRequest) {
            isFieldFocused = true
        }
    }

    private func barButton(_ systemImage: String, helpKey: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: systemImage)
                .font(.caption.weight(.semibold))
                .frame(width: 20, height: 20)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .foregroundStyle(.secondary)
        .help(L10n.tr(helpKey))
    }
}
