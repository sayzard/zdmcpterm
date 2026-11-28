import Foundation

public enum ANSIStripper {
    /// Strips ANSI CSI, OSC, DCS/APC/PM, and two-byte ESC sequences and normalizes CRLF -> LF.
    public static func strip(_ input: String) -> String {
        guard !input.isEmpty else { return "" }

        var output = String()
        output.reserveCapacity(input.count)

        let scalars = Array(input.unicodeScalars)
        var i = 0
        let count = scalars.count

        while i < count {
            let s = scalars[i]
            if s.value == 0x1B { // ESC
                i += 1
                guard i < count else { break }
                let next = scalars[i]
                switch next.value {
                case 0x5B: // '[' CSI sequence: ESC [ params intermediates final(0x40..0x7E)
                    i += 1
                    while i < count {
                        let v = scalars[i].value
                        i += 1
                        if v >= 0x40 && v <= 0x7E { break }
                    }
                case 0x5D: // ']' OSC sequence: terminated by BEL(0x07) or ST(ESC \)
                    i += 1
                    while i < count {
                        if scalars[i].value == 0x07 {
                            i += 1
                            break
                        }
                        if scalars[i].value == 0x1B && i + 1 < count && scalars[i + 1].value == 0x5C {
                            i += 2
                            break
                        }
                        i += 1
                    }
                case 0x50, 0x58, 0x5E, 0x5F: // DCS, SOS, PM, APC -> terminated by ST (ESC \)
                    i += 1
                    while i < count {
                        if scalars[i].value == 0x1B && i + 1 < count && scalars[i + 1].value == 0x5C {
                            i += 2
                            break
                        }
                        i += 1
                    }
                case 0x28, 0x29, 0x2A, 0x2B: // Charset designation ESC ( X
                    i += 2
                default:
                    i += 1
                }
            } else if s.value == 0x0D { // CR
                if i + 1 < count && scalars[i + 1].value == 0x0A {
                    output.append("\n")
                    i += 2
                } else {
                    // Standalone CR (e.g. progress bar overwrite): emit newline or skip if at start
                    i += 1
                }
            } else if s.value == 0x07 || s.value == 0x08 || s.value == 0x00 {
                // BEL, BS, NUL
                if s.value == 0x08, !output.isEmpty, output.last != "\n" {
                    output.removeLast()
                }
                i += 1
            } else {
                output.unicodeScalars.append(s)
                i += 1
            }
        }

        return output
    }
}
