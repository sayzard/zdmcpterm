import Foundation

/// Bytes the terminal sends the program by itself rather than as typing: mouse reports, for a program that tracks
/// the mouse (vim, htop, Claude Code's fullscreen renderer), and focus reports. Ghostty hands them to the session
/// through the same write callback as keystrokes, so a live keystroke broadcast tells them apart before it mirrors
/// a write to other sessions. Windows sends them apart from typing to begin with (`SendRaw`).
public enum TerminalGeneratedInput {
    private static let esc: UInt8 = 0x1B
    private static let bracket = UInt8(ascii: "[")

    /// Whether `data` holds nothing but mouse reports (SGR `CSI < b;x;y M` or `m`, URxvt `CSI b;x;y M`,
    /// X10 `CSI M` and three bytes) and focus reports (`CSI I`, `CSI O`). Ghostty writes each report on its own,
    /// so a write that has anything else in it is typing and is mirrored whole.
    public static func isOnlyPointerOrFocusReports(_ data: Data) -> Bool {
        let bytes = [UInt8](data)
        guard !bytes.isEmpty else { return false }
        var index = 0
        while index < bytes.count {
            guard let next = reportEnd(in: bytes, from: index) else { return false }
            index = next
        }
        return true
    }

    /// The index just past the report that starts at `start`, or nil when no report starts there.
    private static func reportEnd(in bytes: [UInt8], from start: Int) -> Int? {
        guard start + 2 < bytes.count, bytes[start] == esc, bytes[start + 1] == bracket else { return nil }
        var index = start + 2
        switch bytes[index] {
        case UInt8(ascii: "I"), UInt8(ascii: "O"):
            return index + 1
        case UInt8(ascii: "M"):
            // X10: button, column and row as single bytes offset by 32.
            guard index + 3 < bytes.count,
                  bytes[(index + 1)...(index + 3)].allSatisfy({ $0 >= 0x20 })
            else { return nil }
            return index + 4
        case UInt8(ascii: "<"):
            index += 1
            guard let end = parameterEnd(in: bytes, from: index),
                  end < bytes.count,
                  bytes[end] == UInt8(ascii: "M") || bytes[end] == UInt8(ascii: "m")
            else { return nil }
            return end + 1
        default:
            guard let end = parameterEnd(in: bytes, from: index),
                  end < bytes.count,
                  bytes[end] == UInt8(ascii: "M")
            else { return nil }
            return end + 1
        }
    }

    /// The index past three `;`-separated decimal numbers starting at `start`, or nil.
    private static func parameterEnd(in bytes: [UInt8], from start: Int) -> Int? {
        var index = start
        for field in 0..<3 {
            let digitsStart = index
            while index < bytes.count, (UInt8(ascii: "0")...UInt8(ascii: "9")).contains(bytes[index]) {
                index += 1
            }
            guard index > digitsStart else { return nil }
            if field < 2 {
                guard index < bytes.count, bytes[index] == UInt8(ascii: ";") else { return nil }
                index += 1
            }
        }
        return index
    }
}
