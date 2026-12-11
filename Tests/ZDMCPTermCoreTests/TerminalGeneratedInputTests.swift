import Foundation
import Testing
@testable import ZDMCPTermCore

struct TerminalGeneratedInputTests {
    private func reports(_ text: String) -> Bool {
        TerminalGeneratedInput.isOnlyPointerOrFocusReports(Data(text.utf8))
    }

    @Test func recognizesMouseAndFocusReports() {
        #expect(reports("\u{1B}[<0;12;5M"))       // SGR press
        #expect(reports("\u{1B}[<0;12;5m"))       // SGR release
        #expect(reports("\u{1B}[<35;120;40M"))    // SGR motion, any-event tracking
        #expect(reports("\u{1B}[<64;1;1M\u{1B}[<64;1;1M")) // two wheel notches in one write
        #expect(reports("\u{1B}[32;12;5M"))       // URxvt
        #expect(reports("\u{1B}[M !!"))           // X10 press at the top-left cell
        #expect(reports("\u{1B}[I"))
        #expect(reports("\u{1B}[O"))
    }

    @Test func leavesTypingAlone() {
        #expect(!reports(""))
        #expect(!reports("a"))
        #expect(!reports("ls\r"))
        #expect(!reports("\u{1B}"))               // Esc
        #expect(!reports("\u{1B}[A"))             // arrow key
        #expect(!reports("\u{1B}[1;5C"))          // Ctrl+Right
        #expect(!reports("\u{1B}[200~text\u{1B}[201~")) // bracketed paste
        #expect(!reports("\u{1B}[<0;12;5Mx"))     // a report and typing
        #expect(!reports("\u{1B}[<0;12M"))        // cut short
        #expect(!reports("\u{1B}[M !"))
    }
}
