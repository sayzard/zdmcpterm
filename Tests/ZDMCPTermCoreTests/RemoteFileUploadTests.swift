import Foundation
import Testing
@testable import ZDMCPTermCore

@Suite("RemoteFileUpload")
struct RemoteFileUploadTests {
    private func makeDirectory() throws -> URL {
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent("zdmcpterm-upload-tests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    /// Runs the preparation script with `/bin/sh` on this Mac, as the remote host would, with `home` as `$HOME`.
    private func runPreparation(directory: String, names: [String], home: URL) async throws -> RemoteFileUploader.CommandResult {
        let input = try RemoteFileUpload.preparationInput(remoteDirectory: directory, fileNames: names)
        return try await RemoteFileUploader.run(
            "/usr/bin/env",
            ["HOME=\(home.path)", "/bin/sh", "-c", RemoteFileUpload.preparationScript],
            input: input
        )
    }

    // MARK: - Preparation script

    @Test func preparationScriptIsOneLineWithoutCharactersALoginShellWouldChange() {
        let script = RemoteFileUpload.preparationScript
        #expect(!script.contains("'"))
        #expect(!script.contains("!"))
        #expect(!script.contains("\\"))
        #expect(!script.contains("\n"))
    }

    @Test func preparationCreatesTheDirectoryUnderHomeAndKeepsFreeNames() async throws {
        let home = try makeDirectory()
        defer { try? FileManager.default.removeItem(at: home) }

        let result = try await runPreparation(directory: "~/up loads/한글", names: ["a b.txt", "notes"], home: home)

        #expect(result.status == 0, "\(result.errorOutput)")
        let preparation = try RemoteFileUpload.parsePreparationOutput(result.output, expectedCount: 2)
        let expected = home.appendingPathComponent("up loads/한글").path
        #expect(URL(fileURLWithPath: preparation.remoteDirectory).resolvingSymlinksInPath().path
            == URL(fileURLWithPath: expected).resolvingSymlinksInPath().path)
        #expect(preparation.remoteNames == ["a b.txt", "notes"])
        var isDirectory: ObjCBool = false
        #expect(FileManager.default.fileExists(atPath: expected, isDirectory: &isDirectory) && isDirectory.boolValue)
    }

    @Test func preparationNeverPicksATakenName() async throws {
        let home = try makeDirectory()
        defer { try? FileManager.default.removeItem(at: home) }
        let target = home.appendingPathComponent("target", isDirectory: true)
        try FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
        for existing in ["notes.txt", "notes-1.txt", ".env", "README", "-n"] {
            FileManager.default.createFile(atPath: target.appendingPathComponent(existing).path, contents: Data())
        }

        let names = ["notes.txt", "notes.txt", ".env", "README", "a.tar.gz", "a.tar.gz", "-n", "it's *.md"]
        let result = try await runPreparation(directory: target.path, names: names, home: home)

        #expect(result.status == 0, "\(result.errorOutput)")
        let preparation = try RemoteFileUpload.parsePreparationOutput(result.output, expectedCount: names.count)
        #expect(preparation.remoteNames == [
            "notes-2.txt", "notes-3.txt", ".env-1", "README-1", "a.tar.gz", "a.tar-1.gz", "-n-1", "it's *.md",
        ])
    }

    @Test func preparationOutputSkipsLoginNoiseAndRejectsUnsafeResults() throws {
        let noisy = "Welcome to the host\nZDMCPTERM-UPLOAD-1\n/home/me/x\na.txt\n"
        let parsed = try RemoteFileUpload.parsePreparationOutput(noisy, expectedCount: 1)
        #expect(parsed == RemoteFileUpload.Preparation(remoteDirectory: "/home/me/x", remoteNames: ["a.txt"]))

        #expect(throws: RemoteFileUpload.UploadError.unexpectedPreparationOutput) {
            try RemoteFileUpload.parsePreparationOutput("no marker\n", expectedCount: 0)
        }
        #expect(throws: RemoteFileUpload.UploadError.unexpectedPreparationOutput) {
            try RemoteFileUpload.parsePreparationOutput("ZDMCPTERM-UPLOAD-1\nrelative/dir\na\n", expectedCount: 1)
        }
        #expect(throws: RemoteFileUpload.UploadError.unexpectedPreparationOutput) {
            try RemoteFileUpload.parsePreparationOutput("ZDMCPTERM-UPLOAD-1\n/x\u{1B}[2J\na\n", expectedCount: 1)
        }
        #expect(throws: RemoteFileUpload.UploadError.unexpectedPreparationOutput) {
            try RemoteFileUpload.parsePreparationOutput("ZDMCPTERM-UPLOAD-1\n/x\n../a\n", expectedCount: 1)
        }
        #expect(throws: RemoteFileUpload.UploadError.unexpectedPreparationOutput) {
            try RemoteFileUpload.parsePreparationOutput("ZDMCPTERM-UPLOAD-1\n/x\na\n", expectedCount: 2)
        }
    }

    @Test func preparationInputRejectsLinesThatWouldSplit() throws {
        #expect(throws: RemoteFileUpload.UploadError.invalidRemoteDirectory) {
            try RemoteFileUpload.preparationInput(remoteDirectory: "  ", fileNames: ["a"])
        }
        #expect(throws: RemoteFileUpload.UploadError.invalidRemoteDirectory) {
            try RemoteFileUpload.preparationInput(remoteDirectory: "/tmp\n/etc", fileNames: ["a"])
        }
        #expect(throws: RemoteFileUpload.UploadError.invalidFileName("a\nb")) {
            try RemoteFileUpload.preparationInput(remoteDirectory: "/tmp", fileNames: ["a\nb"])
        }
        let data = try RemoteFileUpload.preparationInput(remoteDirectory: " ~/x ", fileNames: ["a b", "c"])
        #expect(String(decoding: data, as: UTF8.self) == "~/x\na b\nc\n")
    }

    // MARK: - Commands

    @Test func connectionOfAConfigAliasKeepsTheAliasAndSharedOptions() {
        let profile = TerminalProfile(
            uniqueName: "prod",
            groupId: UUID(),
            kind: .ssh,
            ssh: SSHConfig(host: "prod-web", port: 2222, username: "ignored", extraArgs: ["-A", "-p", "2200", "-oUser=deploy"], useSSHConfigAlias: true)
        )
        let connection = RemoteFileUpload.Connection(profile: profile, controlPath: "/tmp/cm/abcd")

        #expect(connection.destination == "prod-web")
        #expect(connection.port == 2200)
        #expect(connection.options == ["-o", "User=deploy"])

        let prepare = RemoteFileUpload.preparationArguments(connection: connection)
        #expect(prepare.suffix(6) == ["-T", "--", "prod-web", "sh", "-c", "'\(RemoteFileUpload.preparationScript)'"])
        #expect(prepare.contains("ControlPath=/tmp/cm/abcd"))
        #expect(prepare.contains("ControlMaster=no"))
        #expect(prepare.contains("BatchMode=yes"))
        #expect(prepare.contains("-p") && prepare.contains("2200"))
    }

    @Test func connectionOfAnExplicitHostUsesItsFields() {
        let profile = TerminalProfile(
            uniqueName: "box",
            groupId: UUID(),
            kind: .ssh,
            ssh: SSHConfig(
                host: "10.0.0.5",
                port: 2200,
                username: "admin",
                identityFile: "/keys/id",
                proxyJump: "jump",
                extraArgs: ["-tt", "-L", "8080:localhost:80", "-C"],
                useSSHConfigAlias: false
            )
        )
        let connection = RemoteFileUpload.Connection(profile: profile, controlPath: nil)

        #expect(connection.destination == "admin@10.0.0.5")
        #expect(connection.port == 2200)
        #expect(connection.options == ["-i", "/keys/id", "-J", "jump", "-C"])

        let copy = RemoteFileUpload.FileCopy(
            localURL: URL(fileURLWithPath: "/Users/me/a b 'q'.png"),
            remoteName: "a b 'q'.png",
            isDirectory: false
        )
        let args = RemoteFileUpload.copyArguments(connection: connection, copy: copy, remoteDirectory: "/home/admin/x y")
        #expect(args.first == "-p")
        #expect(!args.contains("-r"))
        #expect(!args.contains { $0.hasPrefix("ControlPath") })
        #expect(args.contains("-P") && args.contains("2200"))
        #expect(args.suffix(3) == ["--", "/Users/me/a b 'q'.png", "admin@10.0.0.5:/home/admin/x y/a b 'q'.png"])

        let folder = RemoteFileUpload.FileCopy(localURL: URL(fileURLWithPath: "/tmp/dir"), remoteName: "dir", isDirectory: true)
        #expect(RemoteFileUpload.copyArguments(connection: connection, copy: folder, remoteDirectory: "/x/").contains("-r"))
        #expect(RemoteFileUpload.copyArguments(connection: connection, copy: folder, remoteDirectory: "/x/").last == "admin@10.0.0.5:/x/dir")
    }

    @Test func sshOptionsTranslateToScp() {
        let result = RemoteFileUpload.sharedOptions(fromSSHArguments: [
            "-o", "StrictHostKeyChecking=no", "-F", "/cfg", "-l", "bob", "-p2022", "-At", "-4v", "-D", "1080", "-N", "--", "-x",
        ])
        #expect(result.options == ["-o", "StrictHostKeyChecking=no", "-F", "/cfg", "-4v"])
        #expect(result.port == 2022)
        #expect(result.user == "bob")
    }

    @Test func pasteTextEscapesEachPathLikeADroppedFile() {
        #expect(RemoteFileUpload.pasteText(forRemotePaths: ["/home/me/a b.png", "/x/(1).txt"])
            == #"/home/me/a\ b.png /x/\(1\).txt"#)
    }

    // MARK: - Shared connection

    @Test func launchSpecSharesTheConnectionAfterTheUsersOptions() {
        let profile = TerminalProfile(
            uniqueName: "box",
            groupId: UUID(),
            kind: .ssh,
            ssh: SSHConfig(host: "box", extraArgs: ["-o", "ControlMaster=no"], useSSHConfigAlias: true)
        )
        let shared = SSHCommandBuilder.buildLaunchSpec(for: profile, controlPath: "/tmp/cm/abcd").arguments
        let userIndex = shared.firstIndex(of: "ControlMaster=no")
        let ourIndex = shared.firstIndex(of: "ControlMaster=yes")
        #expect(userIndex != nil && ourIndex != nil && userIndex! < ourIndex!)
        #expect(shared.contains("ControlPath=/tmp/cm/abcd"))
        #expect(shared.contains("ControlPersist=no"))
        #expect(shared.suffix(2) == ["--", "box"])

        let plain = SSHCommandBuilder.buildLaunchSpec(for: profile).arguments
        #expect(!plain.contains("ControlMaster=yes"))
    }

    @Test func controlPathIsNewShortAndPrivate() throws {
        // A short base, since `TMPDIR` can be too long for a socket path.
        let directory = URL(fileURLWithPath: "/tmp/zdmt-\(UUID().uuidString.prefix(8))", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let socketDirectory = directory.appendingPathComponent("cm")

        let path = try #require(SSHConnectionSharing.preparedControlPath(in: socketDirectory))
        let another = try #require(SSHConnectionSharing.preparedControlPath(in: socketDirectory))
        #expect(path != another)
        #expect(URL(fileURLWithPath: path).deletingLastPathComponent().path == socketDirectory.path)
        let attributes = try FileManager.default.attributesOfItem(atPath: socketDirectory.path)
        #expect((attributes[.posixPermissions] as? NSNumber)?.intValue == 0o700)

        let long = URL(fileURLWithPath: "/" + String(repeating: "x", count: 90))
        #expect(SSHConnectionSharing.controlPath(named: "abcd1234", in: long) == nil)
        #expect(SSHConnectionSharing.controlPath(named: "abcd1234", in: URL(fileURLWithPath: "/tmp/a b")) == nil)
        #expect(SSHConnectionSharing.controlPath(named: "abcd1234", in: URL(fileURLWithPath: "/tmp/%h")) == nil)
    }

    // MARK: - End to end

    /// Uploads through a real host when `ZD_E2E_SSH_HOST` names one that logs in without a password.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["ZD_E2E_SSH_HOST"] != nil))
    func uploadsToARealHost() async throws {
        let host = try #require(ProcessInfo.processInfo.environment["ZD_E2E_SSH_HOST"])
        let local = try makeDirectory()
        defer { try? FileManager.default.removeItem(at: local) }
        let file = local.appendingPathComponent("a b 한글 'q'.txt")
        try Data("hello".utf8).write(to: file)
        let folder = local.appendingPathComponent("dir x", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try Data("1".utf8).write(to: folder.appendingPathComponent("in.txt"))

        let remoteDirectory = "/tmp/zdmcpterm-e2e-\(UUID().uuidString.prefix(8))"
        let profile = TerminalProfile(uniqueName: host, groupId: UUID(), kind: .ssh, ssh: SSHConfig(host: host, useSSHConfigAlias: true))
        let connection = RemoteFileUpload.Connection(profile: profile, controlPath: nil)
        let uploader = RemoteFileUploader()

        let first = try await uploader.upload([file, folder], to: remoteDirectory, over: connection) { _ in }
        let second = try await uploader.upload([file], to: remoteDirectory, over: connection) { _ in }

        #expect(first == ["\(remoteDirectory)/a b 한글 'q'.txt", "\(remoteDirectory)/dir x"])
        #expect(second == ["\(remoteDirectory)/a b 한글 'q'-1.txt"])
        let check = try await RemoteFileUploader.run(
            "/usr/bin/ssh",
            ["-o", "BatchMode=yes", "--", host, "cat '\(remoteDirectory)/dir x/in.txt'; rm -rf '\(remoteDirectory)'"],
            input: nil
        )
        #expect(check.output == "1")
    }

    /// Starts the terminal's `ssh` the way the app does, then uploads with public-key login turned off,
    /// which only succeeds through the session's shared connection. The master must end with the session.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["ZD_E2E_SSH_HOST"] != nil))
    func uploadsThroughARunningSessionsConnection() async throws {
        let host = try #require(ProcessInfo.processInfo.environment["ZD_E2E_SSH_HOST"])
        let socketDirectory = URL(fileURLWithPath: "/tmp/zdmt-\(UUID().uuidString.prefix(8))", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: socketDirectory) }
        let controlPath = try #require(SSHConnectionSharing.preparedControlPath(in: socketDirectory))
        let profile = TerminalProfile(uniqueName: host, groupId: UUID(), kind: .ssh, ssh: SSHConfig(host: host, useSSHConfigAlias: true))

        let pty = POSIXPTYProcess(onData: { _ in }, onExit: { _, _ in })
        try pty.start(spec: SSHCommandBuilder.buildLaunchSpec(for: profile, controlPath: controlPath), cols: 80, rows: 24)
        defer { pty.terminate() }
        for _ in 0..<100 where !FileManager.default.fileExists(atPath: controlPath) {
            try await Task.sleep(nanoseconds: 100_000_000)
        }
        #expect(FileManager.default.fileExists(atPath: controlPath), "the session did not become a connection master")

        let local = try makeDirectory()
        defer { try? FileManager.default.removeItem(at: local) }
        let file = local.appendingPathComponent("shared.txt")
        try Data("via master".utf8).write(to: file)
        let remoteDirectory = "/tmp/zdmcpterm-e2e-\(UUID().uuidString.prefix(8))"
        let shared = RemoteFileUpload.Connection(
            destination: host,
            options: ["-o", "PubkeyAuthentication=no", "-o", "PasswordAuthentication=no", "-o", "KbdInteractiveAuthentication=no"],
            port: nil,
            controlPath: controlPath
        )

        let paths = try await RemoteFileUploader().upload([file], to: remoteDirectory, over: shared) { _ in }
        #expect(paths == ["\(remoteDirectory)/shared.txt"])

        let withoutMaster = RemoteFileUpload.Connection(destination: host, options: shared.options, port: nil, controlPath: nil)
        await #expect(throws: RemoteFileUpload.UploadError.self) {
            _ = try await RemoteFileUploader().upload([file], to: remoteDirectory, over: withoutMaster) { _ in }
        }

        let cleanup = try await RemoteFileUploader.run(
            "/usr/bin/ssh",
            ["-o", "ControlPath=\(controlPath)", "-o", "ControlMaster=no", "--", host, "cat '\(remoteDirectory)/shared.txt'; rm -rf '\(remoteDirectory)'"],
            input: nil
        )
        #expect(cleanup.output == "via master")

        // Closing the session ends the master; the socket file it leaves is removed by the session.
        pty.terminate()
        var masterRunning = true
        for _ in 0..<50 where masterRunning {
            try await Task.sleep(nanoseconds: 100_000_000)
            masterRunning = try await RemoteFileUploader.run("/usr/bin/pgrep", ["-f", controlPath], input: nil).status == 0
        }
        #expect(!masterRunning, "the master outlived the session")
        SSHConnectionSharing.removeAllSockets(in: socketDirectory)
        #expect(!FileManager.default.fileExists(atPath: controlPath))
    }
}

@Suite("OSC7WorkingDirectoryParser")
struct OSC7WorkingDirectoryParserTests {
    private func bytes(_ text: String) -> Data { Data(text.utf8) }

    @Test func readsFileURLsFromAnyHost() {
        var parser = OSC7WorkingDirectoryParser()
        #expect(parser.consume(bytes("prompt\u{1B}]7;file://remote-box/home/me/my%20project\u{07}$ ")) == "/home/me/my project")
        #expect(parser.consume(bytes("\u{1B}]7;file:///srv/x\u{1B}\\")) == "/srv/x")
        #expect(parser.consume(bytes("\u{1B}]7;kitty-shell-cwd://h/a%b\u{07}")) == "/a%b")
        #expect(parser.consume(bytes("\u{1B}]7;/bare/path\u{07}")) == "/bare/path")
    }

    @Test func keepsTheLastReportAndIgnoresOtherSequences() {
        var parser = OSC7WorkingDirectoryParser()
        let text = "\u{1B}[1;32m\u{1B}]7;file://h/a\u{07}\u{1B}]0;title\u{07}\u{1B}]7;file://h/b\u{07}"
        #expect(parser.consume(bytes(text)) == "/b")
        #expect(parser.consume(bytes("plain output")) == nil)
    }

    @Test func joinsAReportSplitAcrossReads() {
        var parser = OSC7WorkingDirectoryParser()
        #expect(parser.consume(bytes("ls\r\n\u{1B}")) == nil)
        #expect(parser.consume(bytes("]7;file://h/ho")) == nil)
        #expect(parser.consume(bytes("me/x\u{1B}")) == nil)
        #expect(parser.consume(bytes("\\next")) == "/home/x")
    }

    @Test func rejectsUnsafeOrUnfinishedReports() {
        var parser = OSC7WorkingDirectoryParser()
        #expect(parser.consume(bytes("\u{1B}]7;file://h/a%0Arm%20-rf\u{07}")) == nil)
        #expect(parser.consume(bytes("\u{1B}]7;relative/dir\u{07}")) == nil)
        #expect(parser.consume(bytes("\u{1B}]7;file://h/cut\u{1B}[0m\u{1B}]7;file://h/ok\u{07}")) == "/ok")
        let endless = "\u{1B}]7;file://h/" + String(repeating: "a", count: 5000)
        #expect(parser.consume(bytes(endless)) == nil)
        #expect(parser.consume(bytes("\u{07}\u{1B}]7;file://h/after\u{07}")) == "/after")
    }
}
