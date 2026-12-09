import Foundation

/// Picks the working directory a shell reports with OSC 7 (`ESC ] 7 ; file://host/path BEL`) out of the
/// bytes a session prints.
///
/// The session reads the reports from its own output, so it does not depend on whether the terminal
/// passes on a report from a host other than this Mac, as every report from an SSH session is. A
/// report can be split across reads; the parser keeps the unfinished part for the next call. The path comes from the remote machine and may be pasted into
/// the terminal, so a path that is not absolute or holds control characters is ignored.
public struct OSC7WorkingDirectoryParser: Sendable {
    /// Longest report kept while waiting for its end; anything longer is dropped.
    static let maximumSequenceLength = 4096

    private static let escape: UInt8 = 0x1B
    private static let bell: UInt8 = 0x07
    private static let stringTerminatorTail: UInt8 = 0x5C // "\" after ESC
    private static let introducer: [UInt8] = [0x1B, 0x5D, 0x37, 0x3B] // ESC ] 7 ;

    private var pending: [UInt8] = []

    public init() {}

    /// Consumes the next bytes the session printed and returns the last directory reported in them.
    public mutating func consume(_ data: Data) -> String? {
        if pending.isEmpty, !data.contains(Self.escape) {
            return nil
        }
        var bytes = pending
        bytes.append(contentsOf: data)
        pending.removeAll(keepingCapacity: true)

        var latest: String?
        var index = 0
        while let start = bytes[index...].firstIndex(of: Self.escape) {
            let available = bytes.count - start
            if available < Self.introducer.count {
                // Might be the start of a report that the next read finishes.
                if Array(bytes[start...]) == Array(Self.introducer.prefix(available)) {
                    pending = Array(bytes[start...])
                }
                return latest
            }
            guard Array(bytes[start..<(start + Self.introducer.count)]) == Self.introducer else {
                index = start + 1
                continue
            }
            let payloadStart = start + Self.introducer.count
            guard let end = Self.terminator(in: bytes, from: payloadStart) else {
                if available <= Self.maximumSequenceLength {
                    pending = Array(bytes[start...])
                }
                return latest
            }
            if end.isComplete, let path = Self.path(fromReport: Array(bytes[payloadStart..<end.payloadEnd])) {
                latest = path
            }
            index = end.next
        }
        return latest
    }

    /// Where a report's payload ends, where scanning resumes, and whether the report was terminated
    /// properly (BEL or `ESC \`) rather than cut off by another escape sequence.
    private struct ReportEnd {
        let payloadEnd: Int
        let next: Int
        let isComplete: Bool
    }

    /// Nil while the report is unfinished.
    private static func terminator(in bytes: [UInt8], from start: Int) -> ReportEnd? {
        var index = start
        while index < bytes.count {
            switch bytes[index] {
            case bell:
                return ReportEnd(payloadEnd: index, next: index + 1, isComplete: true)
            case escape:
                guard index + 1 < bytes.count else { return nil }
                if bytes[index + 1] == stringTerminatorTail {
                    return ReportEnd(payloadEnd: index, next: index + 2, isComplete: true)
                }
                // Another sequence starts here: drop the report and read that one.
                return ReportEnd(payloadEnd: index, next: index, isComplete: false)
            default:
                index += 1
            }
        }
        return nil
    }

    /// The directory in a report's payload: a `file://` URL (percent-encoded), a `kitty-shell-cwd://`
    /// URL (not encoded) or a bare absolute path.
    static func path(fromReport payload: [UInt8]) -> String? {
        guard let text = String(bytes: payload, encoding: .utf8) else { return nil }
        let path: String?
        if text.hasPrefix("/") {
            path = text
        } else if text.lowercased().hasPrefix("kitty-shell-cwd://") {
            let rest = text.dropFirst("kitty-shell-cwd://".count)
            path = rest.firstIndex(of: "/").map { String(rest[$0...]) }
        } else if text.lowercased().hasPrefix("file://") {
            let rest = text.dropFirst("file://".count)
            path = rest.firstIndex(of: "/").flatMap { String(rest[$0...]).removingPercentEncoding }
        } else {
            path = nil
        }
        guard let path, isUsableDirectory(path) else { return nil }
        return path
    }

    /// Whether `path` is absolute and free of control characters, so it can be shown and pasted as is.
    public static func isUsableDirectory(_ path: String) -> Bool {
        path.hasPrefix("/") && path.rangeOfCharacter(from: .controlCharacters) == nil
    }
}
