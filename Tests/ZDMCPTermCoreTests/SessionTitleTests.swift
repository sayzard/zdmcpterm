import Foundation
import Testing
@testable import ZDMCPTermCore

struct SessionTitleTests {
    @Test func defaultTitleAddsIndexFromSecondSession() {
        #expect(LiveSessionSummary.defaultTitle(profileName: "prod-api", sessionIndex: 1) == "prod-api")
        #expect(LiveSessionSummary.defaultTitle(profileName: "prod-api", sessionIndex: 2) == "prod-api #2")
    }

    @Test func normalizedCustomTitleCleansInputAndFallsBackToDefault() {
        let defaultTitle = "prod-api #2"

        #expect(LiveSessionSummary.normalizedCustomTitle("  build box  ", defaultTitle: defaultTitle) == "build box")
        #expect(LiveSessionSummary.normalizedCustomTitle("line1\nline2\tend", defaultTitle: defaultTitle) == "line1 line2 end")

        // Blank input, nil, and the default title all mean "use the default title"
        #expect(LiveSessionSummary.normalizedCustomTitle("", defaultTitle: defaultTitle) == nil)
        #expect(LiveSessionSummary.normalizedCustomTitle("   \n ", defaultTitle: defaultTitle) == nil)
        #expect(LiveSessionSummary.normalizedCustomTitle(nil, defaultTitle: defaultTitle) == nil)
        #expect(LiveSessionSummary.normalizedCustomTitle(" prod-api #2 ", defaultTitle: defaultTitle) == nil)

        let long = String(repeating: "a", count: LiveSessionSummary.maxCustomTitleLength + 20)
        #expect(LiveSessionSummary.normalizedCustomTitle(long, defaultTitle: defaultTitle)?.count == LiveSessionSummary.maxCustomTitleLength)
    }

    @Test func summaryTitlePrefersCustomTitle() {
        let plain = LiveSessionSummary(id: UUID(), profileId: UUID(), sessionIndex: 3, status: .running, cols: 80, rows: 24, isOpenInTab: true)
        #expect(plain.title(profileName: "db") == "db #3")

        let renamed = LiveSessionSummary(id: UUID(), profileId: UUID(), sessionIndex: 3, status: .running, cols: 80, rows: 24, isOpenInTab: true, customTitle: "migrations")
        #expect(renamed.title(profileName: "db") == "migrations")
    }
}
