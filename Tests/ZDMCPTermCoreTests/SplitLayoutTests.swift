import Foundation
import Testing
@testable import ZDMCPTermCore

struct SplitLayoutTests {
    @Test func splitsResizesAndCollapsesCleanly() {
        let p1 = UUID(), s1 = UUID()
        let p2 = UUID(), s2 = UUID()
        let p3 = UUID(), s3 = UUID()

        let root = SplitNode.leaf(paneId: p1, sessionId: s1)
        let horizontal = root.splitting(paneId: p1, axis: .horizontal, newPaneId: p2, newSessionId: s2)
        #expect(horizontal.paneCount == 2)
        #expect(horizontal.allPaneIds == [p1, p2])
        #expect(horizontal.sessionId(for: p2) == s2)

        let nested = horizontal.splitting(paneId: p2, axis: .vertical, newPaneId: p3, newSessionId: s3)
        #expect(nested.paneCount == 3)
        #expect(nested.allSessionIds == [s1, s2, s3])

        // Clamp ratio boundaries
        let resized = nested.updatingRatio(splitId: nested.id, ratio: 0.99)
        if case .split(_, _, let ratio, _, _) = resized {
            #expect(ratio == 0.85)
        } else {
            Issue.record("Expected root to remain a split node")
        }

        // Removing p2 collapses the right subtree back to leaf(p3)
        let afterRemove = nested.removing(paneId: p2)
        #expect(afterRemove?.allPaneIds == [p1, p3])
        #expect(afterRemove?.neighborPaneId(from: p1, offset: 1) == p3)

        // Removing remaining leaves yields nil
        let afterRemoveP3 = afterRemove?.removing(paneId: p3)
        #expect(afterRemoveP3 == .leaf(paneId: p1, sessionId: s1))
        #expect(afterRemoveP3?.removing(paneId: p1) == nil)
    }
}
