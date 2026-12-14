import Foundation
import Testing
@testable import ZDMCPTermCore

@Suite("Terminal path detection")
struct TerminalPathDetectorTests {
    /// A folder with a few files, removed when the test ends.
    private final class Folder {
        let path: String

        init(_ files: [String]) throws {
            let root = FileManager.default.temporaryDirectory.resolvingSymlinksInPath()
                .appendingPathComponent("zdmcpterm-paths-\(UUID().uuidString)")
            for file in files {
                let url = root.appendingPathComponent(file)
                try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
                try Data().write(to: url)
            }
            path = root.path
        }

        deinit { try? FileManager.default.removeItem(atPath: path) }

        /// The text of the match with the pointer on the first character of `word`, and the file below the folder.
        func find(_ word: String, in line: String, home: String = "/nonexistent") -> (text: String, file: String)? {
            let offset = line.distance(from: line.startIndex, to: line.range(of: word)!.lowerBound)
            let characters = Array(line)
            guard let match = TerminalPathDetector.match(
                in: characters, at: offset, workingDirectories: ["/nonexistent", path], homeDirectory: home
            ) else { return nil }
            return (String(characters[match.range]), String(match.url.path.dropFirst(path.count + 1)))
        }
    }

    @Test("Full, home and relative paths")
    func rootedAndRelative() throws {
        let folder = try Folder(["src/app/a.swift", "Makefile", ".gitignore"])
        let full = folder.path + "/src/app/a.swift"
        #expect(folder.find("app", in: "open \(full) now")?.text == full)
        #expect(folder.find("src", in: "~/src/app/a.swift", home: folder.path)?.file == "src/app/a.swift")
        #expect(folder.find("a.swift", in: "M  src/app/a.swift")?.text == "src/app/a.swift")
        #expect(folder.find("app", in: "./src/app/")?.text == "./src/app/")
        #expect(folder.find("app", in: "src/../src/app")?.file == "src/app")
        #expect(folder.find("Make", in: "Makefile  src")?.file == "Makefile")
        #expect(folder.find("git", in: ".gitignore")?.file == ".gitignore")
    }

    @Test("Only what exists is a path")
    func requiresExistence() throws {
        let folder = try Folder(["src/a.swift"])
        #expect(folder.find("src", in: "src/missing.swift") == nil)
        #expect(folder.find("or", in: "and/or") == nil)
        #expect(folder.find("/", in: "1 / 2") == nil)
        #expect(folder.find("//", in: "// comment") == nil)
        // The folder exists, but a lone word is usually prose.
        #expect(folder.find("src", in: "the src folder") == nil)
        #expect(folder.find("src", in: "https://example.com/src/a.swift") == nil)
        #expect(folder.find(" ", in: "src/a.swift src/a.swift") == nil)
    }

    @Test("Punctuation and positions around a path are left out", arguments: [
        "src/a.swift:12:5: error: x", "(src/a.swift)", "\"src/a.swift\",", "see src/a.swift.", "@src/a.swift",
        "--file=src/a.swift", "│src/a.swift│", "src/a.swift를 고쳤습니다", "파일src/a.swift", "+++ b/src/a.swift",
        "Read(src/a.swift)", "`src/a.swift`", "src/a.swift#L10",
    ])
    func surroundings(line: String) throws {
        let folder = try Folder(["src/a.swift"])
        #expect(folder.find("a.swift", in: line)?.text == "src/a.swift")
    }

    @Test("Names with spaces, brackets and Korean")
    func unusualNames() throws {
        let folder = try Folder(["My Docs/the file.txt", "app/(shop)/[id].tsx", "문서/보고서 1.md", "a.txt", "b.txt"])
        #expect(folder.find("Docs", in: "open \(folder.path)/My Docs/the file.txt now")?.file == "My Docs/the file.txt")
        #expect(folder.find("file", in: #"cat My\ Docs/the\ file.txt"#)?.file == "My Docs/the file.txt")
        #expect(folder.find("shop", in: "app/(shop)/[id].tsx:3")?.text == "app/(shop)/[id].tsx")
        #expect(folder.find("보고서", in: "문서/보고서 1.md를 열어")?.text == "문서/보고서 1.md")
        // `ls` output on macOS can be decomposed.
        #expect(folder.find("1.md", in: "문서/보고서 1.md".decomposedStringWithCanonicalMapping) != nil)
        #expect(folder.find("b.txt", in: "a.txt b.txt")?.text == "b.txt")
    }

    @Test("A line of punctuation stays cheap")
    func punctuation() throws {
        let folder = try Folder([])
        let line = [Character](repeating: ":", count: 20000)
        let clock = ContinuousClock()
        let elapsed = clock.measure {
            #expect(TerminalPathDetector.match(in: line, at: 10000, workingDirectories: [folder.path]) == nil)
        }
        #expect(elapsed < .seconds(1))
    }
}
