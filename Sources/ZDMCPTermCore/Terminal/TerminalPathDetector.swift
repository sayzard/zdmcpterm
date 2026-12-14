import Foundation

/// Finds the file or folder that a line of terminal output names at one position.
///
/// Where a path ends cannot be told from the text alone (`My File.txt`, `src/a.ts를`, `a.swift:12: error`), so,
/// like Orca and VS Code, this tries every reading around the position and keeps the longest one that exists.
public enum TerminalPathDetector {
    public struct Match: Equatable, Sendable {
        /// The characters of the line that name the path, without a `:line:column` after it.
        public let range: Range<Int>
        public let url: URL
        public let isDirectory: Bool
    }

    private struct Reading {
        let range: Range<Int>
        let path: String
    }

    /// A path with spaces is followed for this many words, and only across single spaces: a wider gap is a column.
    private static let maxSpaces = 10
    /// Bounds the work on lines that are all punctuation.
    private static let maxEdges = 48
    private static let maxLength = 1024

    private static let extensionlessNames: Set<String> = [
        "Makefile", "makefile", "GNUmakefile", "Dockerfile", "Containerfile", "Justfile", "justfile", "Rakefile",
        "Gemfile", "Podfile", "Procfile", "Brewfile", "LICENSE", "README", "CHANGELOG", "AUTHORS", "NOTICE", "CONTRIBUTING",
    ]

    /// Reads the file system, so call it off the main thread. Relative paths are looked up in each of
    /// `workingDirectories` in order.
    public static func match(
        in line: [Character],
        at offset: Int,
        workingDirectories: [String],
        homeDirectory: String = NSHomeDirectory()
    ) -> Match? {
        for reading in readings(in: line, at: offset) {
            for path in absolutePaths(for: reading.path, workingDirectories: workingDirectories, homeDirectory: homeDirectory) {
                var isDirectory: ObjCBool = false
                if FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory) {
                    let url = URL(fileURLWithPath: path, isDirectory: isDirectory.boolValue).standardizedFileURL
                    return Match(range: reading.range, url: url, isDirectory: isDirectory.boolValue)
                }
            }
        }
        return nil
    }

    /// Everything around `offset` that could be a path, longest first.
    private static func readings(in line: [Character], at offset: Int) -> [Reading] {
        guard line.indices.contains(offset), !line[offset].isWhitespace else { return [] }

        var starts: [Int] = []
        var spaces = 0
        var index = offset
        while index >= 0, offset - index < maxLength, starts.count < maxEdges {
            if line[index].isWhitespace {
                spaces += 1
                if spaces > maxSpaces || index == 0 || line[index - 1].isWhitespace { break }
            } else if isStart(index, in: line) {
                starts.append(index)
            }
            index -= 1
        }

        var ends: [Int] = []
        spaces = 0
        index = offset + 1
        while index <= line.count, index - offset < maxLength, ends.count < maxEdges {
            if !line[index - 1].isWhitespace, isEnd(index, in: line) {
                ends.append(index)
            }
            if index < line.count, line[index].isWhitespace {
                spaces += 1
                if spaces > maxSpaces || index + 1 == line.count || line[index + 1].isWhitespace { break }
            }
            index += 1
        }

        return starts
            .flatMap { start in ends.map { start ..< $0 } }
            .sorted { $0.count > $1.count }
            .compactMap { range in
                let path = String(line[range])
                return canBePath(path) ? Reading(range: range, path: path) : nil
            }
    }

    private static func canBePath(_ text: String) -> Bool {
        guard !text.contains("://"), text.contains(where: { !"./~\\".contains($0) }) else { return false }
        if text.contains("/") { return true }
        // A bare word such as `build` is usually prose even where a folder has that name.
        return text.dropFirst().dropLast().contains(".") || text.hasPrefix(".") || extensionlessNames.contains(text)
    }

    private static func isStart(_ index: Int, in line: [Character]) -> Bool {
        guard index > 0 else { return true }
        let previous = line[index - 1]
        if !isPathCharacter(previous) { return true }
        // Prose glued to a path: `파일src/a.ts`.
        if isCJK(previous), line[index].isASCII { return true }
        // `git diff` prints `a/path` and `b/path`.
        return previous == "/" && index >= 2 && (line[index - 2] == "a" || line[index - 2] == "b")
            && (index == 2 || line[index - 3].isWhitespace)
    }

    private static func isEnd(_ index: Int, in line: [Character]) -> Bool {
        guard index < line.count else { return true }
        let next = line[index]
        if !isPathCharacter(next) { return true }
        // A particle glued to a path: `src/a.ts를`.
        if isCJK(next), line[index - 1].isASCII { return true }
        // The full stop of a sentence.
        return next == "." && (index + 1 == line.count || !isPathCharacter(line[index + 1]))
    }

    /// Other characters can be part of a name too, but a path may also start or end next to them.
    private static func isPathCharacter(_ character: Character) -> Bool {
        character.isLetter || character.isNumber || "_-./~+%$\\".contains(character)
    }

    private static func isCJK(_ character: Character) -> Bool {
        character.isLetter && character.unicodeScalars.contains { (0x1100 ... 0x11FF).contains($0.value) || $0.value >= 0x2E80 }
    }

    private static func absolutePaths(for text: String, workingDirectories: [String], homeDirectory: String) -> [String] {
        var spellings = [text]
        if text.contains("\\") {
            // As typed at a shell prompt: `My\ File.txt`.
            spellings.append(text.replacingOccurrences(of: #"\\(.)"#, with: "$1", options: .regularExpression))
        }
        return spellings.flatMap { path -> [String] in
            if path.hasPrefix("/") { return [path] }
            if path.hasPrefix("~/") { return [homeDirectory + path.dropFirst()] }
            return workingDirectories.map { $0 + "/" + path }
        }
    }
}
