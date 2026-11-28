import AppKit
import ZDMCPTermCore
import SwiftUI

/// Clearly bordered, left-aligned macOS text box with visible faded placeholder and focus ring.
struct StyledTextBox: View {
    let placeholder: String
    @Binding var text: String
    var isMonospaced: Bool = false
    var showClearButton: Bool = false
    var onSubmit: (() -> Void)? = nil

    @FocusState private var isFocused: Bool

    var body: some View {
        HStack(spacing: 6) {
            TextField(
                "",
                text: $text,
                prompt: Text(placeholder).foregroundStyle(Color.secondary.opacity(0.7))
            )
            .textFieldStyle(.plain)
            .font(isMonospaced ? .system(.callout, design: .monospaced) : .callout)
            .multilineTextAlignment(.leading)
            .focused($isFocused)
            .onSubmit {
                onSubmit?()
            }

            if showClearButton && !text.isEmpty {
                Button {
                    text = ""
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
                .stroke(
                    isFocused ? Color.accentColor : Color.primary.opacity(0.22),
                    lineWidth: isFocused ? 1.5 : 1
                )
        )
        .shadow(color: isFocused ? Color.accentColor.opacity(0.22) : .clear, radius: 3)
        .contentShape(Rectangle())
        .onTapGesture {
            isFocused = true
        }
    }
}

/// Label-over-input form field so the label and input box are unmistakably separated.
struct LabeledTextBox: View {
    let title: String
    var optionalTag: Bool = false
    let placeholder: String
    @Binding var text: String
    var isMonospaced: Bool = false
    var helperText: String? = nil

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 5) {
                Text(title)
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.primary.opacity(0.9))
                if optionalTag {
                    Text(L10n.tr("common.optional"))
                        .font(.system(size: 10, weight: .medium))
                        .padding(.horizontal, 5)
                        .padding(.vertical, 1)
                        .background(Color.secondary.opacity(0.16))
                        .foregroundStyle(.secondary)
                        .clipShape(RoundedRectangle(cornerRadius: 4))
                }
            }

            StyledTextBox(
                placeholder: placeholder,
                text: $text,
                isMonospaced: isMonospaced,
                showClearButton: true
            )

            if let helperText {
                Text(helperText)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
    }
}

/// Multi-line bordered text area with visible placeholder when empty.
struct StyledTextArea: View {
    let placeholder: String
    @Binding var text: String
    var height: CGFloat = 62

    @FocusState private var isFocused: Bool

    var body: some View {
        ZStack(alignment: .topLeading) {
            TextEditor(text: $text)
                .font(.system(.caption, design: .monospaced))
                .scrollContentBackground(.hidden)
                .focused($isFocused)
                .padding(.horizontal, 6)
                .padding(.vertical, 5)

            if text.isEmpty {
                Text(placeholder)
                    .font(.system(.caption, design: .monospaced))
                    .foregroundStyle(Color.secondary.opacity(0.65))
                    .padding(.horizontal, 11)
                    .padding(.vertical, 8)
                    .allowsHitTesting(false)
            }
        }
        .frame(height: height)
        .background(
            RoundedRectangle(cornerRadius: 7)
                .fill(Color(nsColor: .textBackgroundColor))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 7)
                .stroke(
                    isFocused ? Color.accentColor : Color.primary.opacity(0.22),
                    lineWidth: isFocused ? 1.5 : 1
                )
        )
    }
}

/// Card container for clean, well-spaced macOS modal forms.
struct FormCardSection<Content: View>: View {
    let title: String
    @ViewBuilder let content: () -> Content

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(title)
                .font(.caption.weight(.bold))
                .foregroundStyle(.secondary)
                .padding(.leading, 4)

            VStack(alignment: .leading, spacing: 12) {
                content()
            }
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(
                RoundedRectangle(cornerRadius: 10)
                    .fill(Color(nsColor: .controlBackgroundColor).opacity(0.55))
            )
            .overlay(
                RoundedRectangle(cornerRadius: 10)
                    .stroke(Color.primary.opacity(0.1), lineWidth: 1)
            )
        }
    }
}

/// Clean macOS top-right circular '×' close button for modal sheets.
struct SheetCloseButton: View {
    let action: () -> Void
    @State private var isHovering = false

    var body: some View {
        Button(action: action) {
            Image(systemName: "xmark")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(isHovering ? .primary : .secondary)
                .frame(width: 24, height: 24)
                .background(
                    Circle()
                        .fill(isHovering ? Color.primary.opacity(0.12) : Color.primary.opacity(0.06))
                )
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .keyboardShortcut(.cancelAction)
        .onHover { isHovering = $0 }
        .help(L10n.tr("common.close"))
        .accessibilityLabel(L10n.tr("common.close_short"))
    }
}
