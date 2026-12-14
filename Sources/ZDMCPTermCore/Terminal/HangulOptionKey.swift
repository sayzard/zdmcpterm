import Foundation

/// Picks out the Option chords a Korean layout leaves without a use of their own.
///
/// With 2-Set Korean selected, macOS types the key's Latin letter for Option+letter: Option+M is a bare `m`,
/// which a program cannot tell from typing. (On ABC it is `µ`, which some programs read as Alt+M.) These
/// chords go to the program as Alt. Option with any other key keeps what it types, such as `` ` `` on the ₩ key.
public enum HangulOptionKey {
    /// The lowercase Latin letter to send with Alt, or nil when the key does not type a Hangul letter.
    /// - Parameters:
    ///   - plain: What the key types on the current layout with no modifier.
    ///   - withOption: What it types with only Option.
    public static func altLetter(plain: String?, withOption: String?) -> Character? {
        guard let plain, plain.unicodeScalars.count == 1, let jamo = plain.unicodeScalars.first,
              (0x3131 ... 0x3163).contains(jamo.value),
              let letter = withOption?.lowercased(), letter.count == 1, let character = letter.first,
              ("a" ... "z").contains(character)
        else { return nil }
        return character
    }
}
