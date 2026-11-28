import Foundation
import Testing
@testable import ZDMCPTermCore

@Suite(.serialized)
@MainActor
struct LocalizationTests {
    @Test func englishAndKoreanStringTablesHaveCompleteKeyAndFormatParity() throws {
        let enBundle = L10n.resourceBundle(forLanguageCode: "en")
        let koBundle = L10n.resourceBundle(forLanguageCode: "ko")

        let enURL = try #require(enBundle.url(forResource: "Localizable", withExtension: "strings"))
        let koURL = try #require(koBundle.url(forResource: "Localizable", withExtension: "strings"))

        let enDict = try #require(NSDictionary(contentsOf: enURL) as? [String: String])
        let koDict = try #require(NSDictionary(contentsOf: koURL) as? [String: String])

        #expect(enDict.count >= 200)

        let enKeys = Set(enDict.keys)
        let koKeys = Set(koDict.keys)

        let missingInKo = enKeys.subtracting(koKeys).sorted()
        let extraInKo = koKeys.subtracting(enKeys).sorted()
        #expect(missingInKo.isEmpty, "Keys missing in ko.lproj/Localizable.strings: \(missingInKo)")
        #expect(extraInKo.isEmpty, "Extra keys only in ko.lproj/Localizable.strings: \(extraInKo)")

        for (key, enVal) in enDict {
            #expect(!enVal.isEmpty, "Empty English translation for key: \(key)")
            let koVal = koDict[key] ?? ""
            #expect(!koVal.isEmpty, "Empty Korean translation for key: \(key)")

            let enSpecs = extractFormatSpecifiers(from: enVal)
            let koSpecs = extractFormatSpecifiers(from: koVal)
            #expect(
                enSpecs == koSpecs,
                "Format specifier mismatch for key '\(key)': en=\(enSpecs) vs ko=\(koSpecs)"
            )
        }
    }

    @Test func languageSwitchingResolvesEnglishDefaultAndKoreanLive() {
        let previous = L10n.language
        defer { L10n.setLanguage(previous) }

        let initialRevision = LocalizationObserver.shared.revision

        L10n.setLanguage(.english)
        #expect(L10n.effectiveLanguageCode == "en")
        #expect(MCPSecurityMode.smart.displayName.hasPrefix("Smart"))
        #expect(MCPAccessLevel.autoApprove.displayName == "Always Allow")
        #expect(MCPAccessLevel.readOnly.displayName == "Read-Only")

        var slot = SpecialKeySlot(slot: 1, label: "sudo", value: "TopSecret!123", appendEnter: true)
        #expect(slot.maskedSummary().contains("Key #1"))
        #expect(slot.maskedSummary().contains("+Enter"))
        #expect(!slot.maskedSummary().contains("TopSecret!123"))

        let enTimeout = L10n.tr("router.pre_term.timeout_err", "prod-db", 45)
        #expect(enTimeout.contains("45s"))
        #expect(enTimeout.contains("prod-db"))

        L10n.setLanguage(.korean)
        #expect(L10n.effectiveLanguageCode == "ko")
        #expect(LocalizationObserver.shared.revision > initialRevision)
        #expect(MCPSecurityMode.smart.displayName.hasPrefix("스마트"))
        #expect(MCPAccessLevel.autoApprove.displayName == "항상 허용")
        #expect(MCPAccessLevel.readOnly.displayName == "읽기 전용")

        #expect(slot.maskedSummary().contains("특수키 #1"))
        #expect(slot.maskedSummary().contains("Enter 포함"))
        #expect(!slot.maskedSummary().contains("TopSecret!123"))

        slot.label = ""
        #expect(slot.displayName == "특수키 1")

        // Verify positional argument reordering (%2$d before %1$@ in Korean)
        let koTimeout = L10n.tr("router.pre_term.timeout_err", "prod-db", 45)
        #expect(koTimeout.contains("'prod-db'"))
        #expect(koTimeout.contains("45초"))
    }

    @Test func terminalAppearancePersistsLanguageWithLegacyFallback() throws {
        let legacyJSON = Data("""
        {
          "themeId": "catppuccin-mocha",
          "fontName": "SF Mono",
          "fontSize": 13,
          "backgroundOpacity": 0.96
        }
        """.utf8)

        let decodedLegacy = try JSONDecoder().decode(TerminalAppearance.self, from: legacyJSON)
        #expect(decodedLegacy.language == .system)

        var updated = decodedLegacy
        updated.language = .english
        let encoded = try JSONEncoder().encode(updated)
        let roundTripped = try JSONDecoder().decode(TerminalAppearance.self, from: encoded)
        #expect(roundTripped.language == .english)
    }

    /// Normalizes printf-style specifiers (`%@`, `%d`, `%1$@`, `%2$d`, `%.0f`, etc.) sorted by argument index
    /// so positional reordering in localized strings (`%2$@` ... `%1$d`) is validated against argument types.
    private func extractFormatSpecifiers(from template: String) -> [String] {
        let pattern = #"%(\d+\$)?[-+#0 ]*\d*(?:\.\d+)?(@|d|i|u|f|ld|lu|lld|llu|s|%)"#
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return [] }
        let nsRange = NSRange(template.startIndex..<template.endIndex, in: template)
        let matches = regex.matches(in: template, range: nsRange)

        var indexed: [(Int, String)] = []
        var autoIndex = 0
        for match in matches {
            let typeRange = Range(match.range(at: 2), in: template)!
            let specType = String(template[typeRange])
            if specType == "%" { continue } // literal %%

            if let posRange = Range(match.range(at: 1), in: template) {
                let digits = template[posRange].dropLast() // strip '$'
                let pos = Int(digits) ?? (autoIndex + 1)
                indexed.append((pos, specType))
            } else {
                autoIndex += 1
                indexed.append((autoIndex, specType))
            }
        }
        return indexed.sorted { $0.0 < $1.0 }.map { "\($0.0):\($0.1)" }
    }
}
