import Foundation
import Testing
@testable import ZDMCPTermCore

@Suite("PastedImageStaging")
struct PastedImageStagingTests {
    private func makeDirectory() -> URL {
        FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-paste-tests-\(UUID().uuidString)", isDirectory: true)
    }

    private func fileNames(in directory: URL) throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: directory.path).sorted()
    }

    @Test func stagedImageIsPrivateAndKeepsItsBytes() throws {
        let directory = makeDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let bytes = Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])

        let url = try PastedImageStaging.stage(bytes, fileExtension: "png", in: directory)

        #expect(url.deletingLastPathComponent().standardizedFileURL == directory.standardizedFileURL)
        #expect(url.pathExtension == "png")
        #expect(url.lastPathComponent.hasPrefix("clipboard-"))
        #expect(try Data(contentsOf: url) == bytes)
        let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
        #expect((attributes[.posixPermissions] as? NSNumber)?.intValue == 0o600)
    }

    @Test func pastingTheSameImageAgainReusesItsFile() throws {
        let directory = makeDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }

        let first = try PastedImageStaging.stage(Data([1, 2, 3]), fileExtension: "png", in: directory)
        let again = try PastedImageStaging.stage(Data([1, 2, 3]), fileExtension: "png", in: directory)
        let other = try PastedImageStaging.stage(Data([4, 5, 6]), fileExtension: "png", in: directory)

        #expect(first == again)
        #expect(first != other)
        #expect(try fileNames(in: directory).count == 2)
        #expect(try Data(contentsOf: other) == Data([4, 5, 6]))
    }

    @Test func stagingRemovesFilesOlderThanADay() throws {
        let directory = makeDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let now = Date()

        let old = try PastedImageStaging.stage(
            Data([1]), fileExtension: "png", in: directory,
            now: now.addingTimeInterval(-PastedImageStaging.staleFileAge - 60)
        )
        let recent = try PastedImageStaging.stage(
            Data([2]), fileExtension: "png", in: directory, now: now.addingTimeInterval(-60)
        )
        _ = try PastedImageStaging.stage(Data([3]), fileExtension: "png", in: directory, now: now)

        #expect(!FileManager.default.fileExists(atPath: old.path))
        #expect(FileManager.default.fileExists(atPath: recent.path))
    }

    @Test func pastingAnOldImageAgainKeepsItFromTheNextSweep() throws {
        let directory = makeDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let now = Date()

        let url = try PastedImageStaging.stage(
            Data([7]), fileExtension: "png", in: directory, now: now.addingTimeInterval(-PastedImageStaging.staleFileAge + 60)
        )
        _ = try PastedImageStaging.stage(Data([7]), fileExtension: "png", in: directory, now: now)
        _ = try PastedImageStaging.stage(Data([8]), fileExtension: "png", in: directory, now: now.addingTimeInterval(120))

        #expect(FileManager.default.fileExists(atPath: url.path))
    }

    @Test func removeAllFilesEmptiesTheDirectory() throws {
        let directory = makeDirectory()
        _ = try PastedImageStaging.stage(Data([1]), fileExtension: "png", in: directory)
        _ = try PastedImageStaging.stage(Data([2]), fileExtension: "jpg", in: directory)

        PastedImageStaging.removeAllFiles(in: directory)

        #expect(!FileManager.default.fileExists(atPath: directory.path))
    }

    @Test func shellEscapingMatchesWhatATypedPathNeeds() {
        #expect(PastedImageStaging.shellEscaped("/tmp/zdmcpterm-paste/clipboard-1.png") == "/tmp/zdmcpterm-paste/clipboard-1.png")
        #expect(PastedImageStaging.shellEscaped("/Users/a b/it's (1).png") == "/Users/a\\ b/it\\'s\\ \\(1\\).png")
    }
}
