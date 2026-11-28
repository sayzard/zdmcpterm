import Foundation
import Testing
@testable import ZDMCPTermCore

struct OutputRingBufferTests {
    @Test func stripsANSIEscapesAndNormalizesLineEndings() {
        let raw = "\u{1B}[32mHello\u{1B}[0m \u{1B}]0;WindowTitle\u{07}World\r\nLine2\u{1B}[1;31m!\u{1B}[0m\r\n"
        let stripped = ANSIStripper.strip(raw)
        #expect(stripped == "Hello World\nLine2!\n")
    }

    @Test func monotonicSequenceReadsAndTruncation() {
        let buffer = OutputRingBuffer(maxBytes: 4096)
        let seq1 = buffer.append(Data("first\n".utf8))
        let seq2 = buffer.append(Data("second\n".utf8))
        #expect(seq2 > seq1)

        let delta = buffer.read(sinceSeq: seq1)
        #expect(delta.text == "second\n")
        #expect(delta.nextSeq == seq2)
        #expect(delta.truncated == false)

        // Overflow ring buffer
        let filler = Data(repeating: UInt8(ascii: "A"), count: 2048)
        _ = buffer.append(filler)
        _ = buffer.append(filler)
        _ = buffer.append(filler)

        let afterOverflow = buffer.read(sinceSeq: seq1)
        #expect(afterOverflow.truncated == true)
    }
}
