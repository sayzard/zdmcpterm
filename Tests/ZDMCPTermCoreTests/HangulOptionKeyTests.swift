import Testing
@testable import ZDMCPTermCore

@Suite("HangulOptionKey")
struct HangulOptionKeyTests {
    @Test(arguments: [("ㅡ", "m", "m"), ("ㅂ", "q", "q"), ("ㅣ", "l", "l"), ("ㅓ", "J", "j")] as [(String, String, Character)])
    func optionWithAHangulLetterIsAlt(plain: String, withOption: String, letter: Character) {
        #expect(HangulOptionKey.altLetter(plain: plain, withOption: withOption) == letter)
    }

    @Test func otherKeysOfTheKoreanLayoutKeepWhatOptionTypes() {
        #expect(HangulOptionKey.altLetter(plain: "₩", withOption: "`") == nil)
        #expect(HangulOptionKey.altLetter(plain: "1", withOption: "1") == nil)
        #expect(HangulOptionKey.altLetter(plain: ".", withOption: ".") == nil)
        #expect(HangulOptionKey.altLetter(plain: "\r", withOption: "\r") == nil)
    }

    @Test func otherLayoutsKeepWhatOptionTypes() {
        #expect(HangulOptionKey.altLetter(plain: "m", withOption: "µ") == nil)
        #expect(HangulOptionKey.altLetter(plain: "l", withOption: "@") == nil)
        #expect(HangulOptionKey.altLetter(plain: "e", withOption: "") == nil)
        #expect(HangulOptionKey.altLetter(plain: nil, withOption: nil) == nil)
    }
}
