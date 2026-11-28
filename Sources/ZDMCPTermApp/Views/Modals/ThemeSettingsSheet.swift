import GhosttyTheme
import ZDMCPTermCore
import SwiftUI

struct ThemeSettingsSheet: View {
    @Bindable var coordinator: AppCoordinator
    @Environment(\.dismiss) private var dismiss

    @State private var searchText: String = ""
    @State private var fontFamily: String = "SF Mono"
    @State private var fontSize: Double = 13.0
    @State private var selectedThemeName: String = "Catppuccin Mocha"
    @State private var selectedLanguage: AppLanguage = .system

    private var filteredThemes: [GhosttyThemeDefinition] {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !q.isEmpty else { return GhosttyThemeCatalog.allThemes }
        return GhosttyThemeCatalog.search(q)
    }

    private let popularThemes = [
        "Catppuccin Mocha",
        "TokyoNight",
        "Dracula",
        "Nord",
        "Gruvbox Dark",
        "Atom One Dark",
        "Catppuccin Latte",
        "Solarized Dark Higher Contrast",
    ]

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L10n.tr("theme.title"))
                        .font(.headline)
                    Text(L10n.tr("theme.subtitle", GhosttyThemeCatalog.allThemes.count))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button(L10n.tr("common.done")) { dismiss() }
                    .keyboardShortcut(.defaultAction)
            }
            .padding(16)

            Divider()

            VStack(alignment: .leading, spacing: 12) {
                HStack {
                    Label(L10n.tr("language.title"), systemImage: "globe")
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(.secondary)
                    Spacer()
                    Picker("", selection: $selectedLanguage) {
                        ForEach(AppLanguage.allCases) { lang in
                            Text(lang.displayName).tag(lang)
                        }
                    }
                    .labelsHidden()
                    .pickerStyle(.segmented)
                    .frame(width: 290)
                    .onChange(of: selectedLanguage) { _, newValue in
                        coordinator.updateLanguage(newValue)
                    }
                }

                Divider()

                HStack(spacing: 12) {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(L10n.tr("theme.font_family"))
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(.secondary)
                        StyledTextBox(
                            placeholder: L10n.tr("theme.font_family.placeholder"),
                            text: $fontFamily,
                            isMonospaced: true,
                            onSubmit: { apply() }
                        )
                    }

                    VStack(alignment: .leading, spacing: 4) {
                        Text(L10n.tr("theme.font_size", Int(fontSize)))
                            .font(.caption.monospacedDigit())
                            .foregroundStyle(.secondary)
                        Slider(value: $fontSize, in: 9...28, step: 1) { _ in
                            apply()
                        }
                        .frame(width: 170)
                    }

                    Button(L10n.tr("theme.apply_font")) {
                        apply()
                    }
                    .controlSize(.small)
                    .padding(.top, 16)
                }

                // Quick favorites
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        ForEach(popularThemes, id: \.self) { name in
                            if let def = GhosttyThemeCatalog.theme(named: name) {
                                Button {
                                    selectedThemeName = def.name
                                    apply()
                                } label: {
                                    HStack(spacing: 5) {
                                        Circle()
                                            .fill(Color(hex: def.background))
                                            .overlay(Circle().stroke(Color(hex: def.foreground).opacity(0.6), lineWidth: 1))
                                            .frame(width: 12, height: 12)
                                        Text(def.name)
                                            .font(.caption2.weight(.medium))
                                    }
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 4)
                                    .background(selectedThemeName == def.name ? Color.accentColor.opacity(0.2) : Color.secondary.opacity(0.12))
                                    .clipShape(Capsule())
                                }
                                .buttonStyle(.plain)
                            }
                        }
                    }
                }

                StyledTextBox(
                    placeholder: L10n.tr("theme.search_placeholder"),
                    text: $searchText,
                    showClearButton: true
                )

                List(filteredThemes) { theme in
                    HStack(spacing: 10) {
                        // Mini color preview
                        HStack(spacing: 2) {
                            RoundedRectangle(cornerRadius: 3)
                                .fill(Color(hex: theme.background))
                                .frame(width: 24, height: 18)
                                .overlay(
                                    Text("Aa")
                                        .font(.system(size: 9, weight: .bold, design: .monospaced))
                                        .foregroundStyle(Color(hex: theme.foreground))
                                )
                                .overlay(RoundedRectangle(cornerRadius: 3).stroke(Color.primary.opacity(0.15), lineWidth: 0.5))

                            ForEach([1, 2, 4, 5], id: \.self) { idx in
                                if let hex = theme.palette[idx] {
                                    RoundedRectangle(cornerRadius: 2)
                                        .fill(Color(hex: hex))
                                        .frame(width: 8, height: 18)
                                }
                            }
                        }

                        Text(theme.name)
                            .font(.callout.weight(selectedThemeName == theme.name ? .semibold : .regular))

                        Spacer()

                        if selectedThemeName == theme.name {
                            Image(systemName: "checkmark.circle.fill")
                                .foregroundStyle(Color.accentColor)
                        }
                    }
                    .contentShape(Rectangle())
                    .onTapGesture {
                        selectedThemeName = theme.name
                        apply()
                    }
                }
                .clipShape(RoundedRectangle(cornerRadius: 8))
            }
            .padding(16)
        }
        .frame(width: 560, height: 560)
        .onAppear {
            fontFamily = coordinator.store.appearance.fontFamily
            fontSize = coordinator.store.appearance.fontSize
            selectedThemeName = coordinator.store.appearance.themeName
            selectedLanguage = coordinator.store.appearance.language
        }
    }

    private func apply() {
        var next = coordinator.store.appearance
        next.themeName = selectedThemeName
        next.fontFamily = fontFamily
        next.fontSize = fontSize
        next.language = selectedLanguage
        coordinator.updateAppearance(next)
    }
}
