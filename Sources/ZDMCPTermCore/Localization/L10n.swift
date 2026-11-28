import Foundation
import Observation

public enum AppLanguage: String, Codable, Sendable, CaseIterable, Identifiable {
    case system
    case english = "en"
    case korean = "ko"

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .system:
            return L10n.tr("language.system")
        case .english:
            return "English"
        case .korean:
            return "한국어"
        }
    }
}

@MainActor
@Observable
public final class LocalizationObserver {
    public static let shared = LocalizationObserver()
    public private(set) var revision: Int = 0

    private init() {}

    public func notifyChanged() {
        revision &+= 1
    }
}

/// Thread-safe localization resolver backed by standard `en.lproj` (default) and `ko.lproj`
/// `Localizable.strings` resource bundles, with live SwiftUI `@Observable` reactivity.
public enum L10n {
    public static let supportedCodes = ["en", "ko"]

    private final class State: @unchecked Sendable {
        let lock = NSLock()
        var configuredLanguage: AppLanguage = .system
        let rootBundle: Bundle
        let enBundle: Bundle
        let koBundle: Bundle

        init() {
            let resolvedRoot = Self.resolveResourceBundle()
            self.rootBundle = resolvedRoot
            self.enBundle = resolvedRoot.path(forResource: "en", ofType: "lproj")
                .flatMap(Bundle.init(path:)) ?? resolvedRoot
            self.koBundle = resolvedRoot.path(forResource: "ko", ofType: "lproj")
                .flatMap(Bundle.init(path:)) ?? self.enBundle
        }

        private static func resolveResourceBundle() -> Bundle {
            let bundleName = "zdmcpterm_ZDMCPTermCore.bundle"
            // 1. Packaged macOS .app bundle -> Contents/Resources/zdmcpterm_ZDMCPTermCore.bundle
            if let resourceURL = Bundle.main.resourceURL?.appendingPathComponent(bundleName),
               let bundle = Bundle(url: resourceURL)
            {
                return bundle
            }
            // 2. Adjacent to executable / root of bundle
            let rootURL = Bundle.main.bundleURL.appendingPathComponent(bundleName)
            if let bundle = Bundle(url: rootURL) {
                return bundle
            }
            // 3. SwiftPM build / `swift test` generated module bundle
            return Bundle.module
        }
    }

    private static let state = State()

    public static var language: AppLanguage {
        state.lock.lock()
        defer { state.lock.unlock() }
        return state.configuredLanguage
    }

    public static func setLanguage(_ newLanguage: AppLanguage) {
        state.lock.lock()
        let changed = state.configuredLanguage != newLanguage
        state.configuredLanguage = newLanguage
        state.lock.unlock()

        guard changed else { return }
        if Thread.isMainThread {
            MainActor.assumeIsolated {
                LocalizationObserver.shared.notifyChanged()
            }
        } else {
            Task { @MainActor in
                LocalizationObserver.shared.notifyChanged()
            }
        }
    }

    /// Resolves `"en"` (default fallback) or `"ko"` from explicit user preference or system locale.
    public static var effectiveLanguageCode: String {
        state.lock.lock()
        let configured = state.configuredLanguage
        state.lock.unlock()

        switch configured {
        case .english:
            return "en"
        case .korean:
            return "ko"
        case .system:
            let preferred = Bundle.preferredLocalizations(
                from: supportedCodes,
                forPreferences: Locale.preferredLanguages
            )
            if let first = preferred.first, first.lowercased().hasPrefix("ko") {
                return "ko"
            }
            return "en"
        }
    }

    public static var effectiveLocale: Locale {
        Locale(identifier: effectiveLanguageCode)
    }

    public static func resourceBundle(forLanguageCode code: String) -> Bundle {
        code.lowercased().hasPrefix("ko") ? state.koBundle : state.enBundle
    }

    /// Translates `key` using the active language (`en` default, `ko` supported), falling back to `en`.
    public static func tr(_ key: String, _ args: CVarArg...) -> String {
        if Thread.isMainThread {
            MainActor.assumeIsolated {
                _ = LocalizationObserver.shared.revision
            }
        }

        let code = effectiveLanguageCode
        let primaryBundle = code == "ko" ? state.koBundle : state.enBundle
        let sentinel = "\u{0000}__MISSING__\u{0000}"
        var template = primaryBundle.localizedString(forKey: key, value: sentinel, table: "Localizable")
        if template == sentinel {
            template = state.enBundle.localizedString(forKey: key, value: key, table: "Localizable")
        }

        guard !args.isEmpty else {
            return template
        }
        return String(format: template, locale: Locale(identifier: code), arguments: args)
    }
}
