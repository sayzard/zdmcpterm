import Foundation

/// Copies files from this Mac to the host of an SSH session, so a program running there (such as
/// Claude Code) can open them by path.
///
/// An upload runs in two steps, both through the session's shared connection (see
/// `SSHConnectionSharing`) when it has one:
/// 1. A preparation command creates the target directory, prints its absolute path, and picks a free
///    name for each file there, so an upload never overwrites a remote file (`notes.txt` becomes
///    `notes-1.txt`).
/// 2. `scp` copies each file to its picked name, one file per run so the dialog can count them.
///
/// Without a shared connection, both steps log in on their own in batch mode: key or agent logins
/// work, and a host that asks for a password fails with OpenSSH's message instead of waiting.
public enum RemoteFileUpload {
    public static let defaultRemoteDirectory = "~/zdmcpterm-uploads"

    /// Printed by the preparation command before its results, so text a remote login prints first is skipped.
    static let resultMarker = "ZDMCPTERM-UPLOAD-1"

    /// The preparation script, run by `sh` on the remote host. It reads the directory and then one file
    /// name per line from stdin, and prints the marker, the directory's absolute path and one free name
    /// per file. Names picked for earlier files count as taken. The script is one line without quotes,
    /// `!` or backslashes, so it reaches `sh` unchanged through any remote login shell.
    static let preparationScript = [
        #"IFS= read -r d || exit 3"#,
        #"case $d in "~") d=$HOME ;; "~/"*) d=$HOME/${d#??} ;; esac"#,
        #"mkdir -p -- "$d" || exit 4"#,
        #"cd -- "$d" || exit 4"#,
        #"echo ZDMCPTERM-UPLOAD-1"#,
        #"pwd"#,
        #"u=/"#,
        #"while IFS= read -r n; do b=$n; e=; case $n in ?*.*) b=${n%.*}; e=.${n##*.} ;; esac; c=$n; i=1; while [ -e "$c" ] || [ -h "$c" ] || case $u in *"/$c/"*) true ;; *) false ;; esac; do c=$b-$i$e; i=$((i+1)); done; u=$u$c/; printf %s "$c"; echo; done"#,
    ].joined(separator: "; ")

    public enum UploadError: Error, Equatable, LocalizedError {
        case invalidRemoteDirectory
        case invalidFileName(String)
        case preparationFailed(String)
        case unexpectedPreparationOutput
        case copyFailed(fileName: String, message: String)

        public var errorDescription: String? {
            switch self {
            case .invalidRemoteDirectory:
                L10n.tr("upload.error.invalid_directory")
            case .invalidFileName(let name):
                L10n.tr("upload.error.invalid_name", name)
            case .preparationFailed(let message):
                L10n.tr("upload.error.prepare", message)
            case .unexpectedPreparationOutput:
                L10n.tr("upload.error.unexpected_output")
            case .copyFailed(let fileName, let message):
                L10n.tr("upload.error.copy", fileName, message)
            }
        }
    }

    /// How the session reaches its host: the destination and the options `ssh` and `scp` both need.
    public struct Connection: Sendable, Equatable {
        /// `host`, `user@host` or an `~/.ssh/config` alias.
        public let destination: String
        /// Options valid for both `ssh` and `scp`, such as `-o`, `-F`, `-i` and `-J`.
        public let options: [String]
        /// Port as `scp` takes it (`-P`); `ssh` takes `-p`.
        public let port: Int?
        /// The session's shared-connection socket, if it has one.
        public let controlPath: String?

        public init(destination: String, options: [String], port: Int?, controlPath: String?) {
            self.destination = destination
            self.options = options
            self.port = port
            self.controlPath = controlPath
        }

        /// The connection of an SSH `profile`'s session.
        public init(profile: TerminalProfile, controlPath: String?) {
            let ssh = profile.ssh ?? SSHConfig(host: profile.uniqueName, useSSHConfigAlias: true)
            let translated = RemoteFileUpload.sharedOptions(fromSSHArguments: ssh.extraArgs)
            var options: [String] = []
            var port = translated.port
            var user = translated.user
            let host = SSHCommandBuilder.sanitizeDestinationToken(ssh.host)
            if !ssh.useSSHConfigAlias {
                if ssh.port > 0 && ssh.port != 22 {
                    port = port ?? ssh.port
                }
                if let identity = SSHCommandBuilder.nonEmpty(ssh.identityFile), !identity.hasPrefix("-") {
                    options.append(contentsOf: ["-i", SSHCommandBuilder.expandTilde(identity)])
                }
                if let jump = SSHCommandBuilder.nonEmpty(ssh.proxyJump), !jump.hasPrefix("-") {
                    options.append(contentsOf: ["-J", jump])
                }
                if let profileUser = SSHCommandBuilder.nonEmpty(ssh.username), !profileUser.hasPrefix("-") {
                    user = profileUser
                }
            }
            options.append(contentsOf: translated.options)
            let destination = user.map { "\($0)@\(host)" } ?? host
            self.init(destination: destination, options: options, port: port, controlPath: controlPath)
        }

        /// Arguments both steps share: the connection options, the shared socket and batch mode.
        func commonOptions() -> [String] {
            var args = options
            if let controlPath {
                args.append(contentsOf: ["-o", "ControlPath=\(controlPath)", "-o", "ControlMaster=no"])
            }
            args.append(contentsOf: ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10"])
            return args
        }
    }

    /// One file to copy: where it is here, and the name it gets on the remote host.
    public struct FileCopy: Sendable, Equatable {
        public let localURL: URL
        public let remoteName: String
        public let isDirectory: Bool
    }

    /// The result of the preparation command.
    public struct Preparation: Sendable, Equatable {
        public let remoteDirectory: String
        public let remoteNames: [String]
    }

    // MARK: - Commands

    /// `ssh` arguments that run the preparation script; its input comes from `preparationInput`.
    public static func preparationArguments(connection: Connection) -> [String] {
        var args = connection.commonOptions()
        if let port = connection.port {
            args.append(contentsOf: ["-p", "\(port)"])
        }
        args.append(contentsOf: ["-T", "--", connection.destination, "sh", "-c", "'\(preparationScript)'"])
        return args
    }

    /// The preparation script's input: the directory, then one name per file.
    public static func preparationInput(remoteDirectory: String, fileNames: [String]) throws -> Data {
        let directory = remoteDirectory.trimmingCharacters(in: .whitespaces)
        guard !directory.isEmpty, directory.rangeOfCharacter(from: .controlCharacters) == nil else {
            throw UploadError.invalidRemoteDirectory
        }
        for name in fileNames where !isValidFileName(name) {
            throw UploadError.invalidFileName(name)
        }
        return Data(([directory] + fileNames).map { $0 + "\n" }.joined().utf8)
    }

    /// Reads the preparation output: the directory and one free name per requested name. Anything
    /// printed before the marker is ignored, and the results must be a usable absolute path and plain
    /// file names, since they are pasted into the terminal.
    public static func parsePreparationOutput(_ output: String, expectedCount: Int) throws -> Preparation {
        var lines = output.components(separatedBy: "\n")
        if lines.last == "" {
            lines.removeLast()
        }
        guard let markerIndex = lines.lastIndex(of: resultMarker) else {
            throw UploadError.unexpectedPreparationOutput
        }
        let results = Array(lines[(markerIndex + 1)...])
        guard results.count == expectedCount + 1,
              OSC7WorkingDirectoryParser.isUsableDirectory(results[0])
        else {
            throw UploadError.unexpectedPreparationOutput
        }
        let names = Array(results.dropFirst())
        guard names.allSatisfy(isValidFileName) else {
            throw UploadError.unexpectedPreparationOutput
        }
        return Preparation(remoteDirectory: results[0], remoteNames: names)
    }

    /// `scp` arguments that copy one file. Current `scp` speaks SFTP, so the remote path is taken
    /// literally and is not shell-escaped.
    public static func copyArguments(connection: Connection, copy: FileCopy, remoteDirectory: String) -> [String] {
        var args = ["-p"]
        if copy.isDirectory {
            args.append("-r")
        }
        args.append(contentsOf: connection.commonOptions())
        if let port = connection.port {
            args.append(contentsOf: ["-P", "\(port)"])
        }
        args.append(contentsOf: ["--", copy.localURL.path, "\(connection.destination):\(remotePath(copy.remoteName, in: remoteDirectory))"])
        return args
    }

    public static func remotePath(_ name: String, in directory: String) -> String {
        directory.hasSuffix("/") ? directory + name : directory + "/" + name
    }

    /// The remote paths as typed at a shell prompt, space-separated, the way a dropped local file pastes.
    public static func pasteText(forRemotePaths paths: [String]) -> String {
        paths.map(PastedImageStaging.shellEscaped).joined(separator: " ")
    }

    static func isValidFileName(_ name: String) -> Bool {
        !name.isEmpty && name != "." && name != ".." && !name.contains("/")
            && name.rangeOfCharacter(from: .controlCharacters) == nil
    }

    // MARK: - ssh to scp options

    /// The options from a profile's `ssh` arguments that `scp` understands too. `-p` (port) and `-l`
    /// (login) change meaning in `scp`, so they come back as `port` and `user`; options only an
    /// interactive login uses, such as `-t`, `-A` or `-L`, are dropped.
    public static func sharedOptions(fromSSHArguments arguments: [String]) -> (options: [String], port: Int?, user: String?) {
        let takesValue = Set("BbcDEeFIiJLlmOoPpQRSWw")
        let keptWithValue = Set("cFiJo")
        let keptFlags = Set("46Cqv")
        var options: [String] = []
        var port: Int?
        var user: String?
        var index = 0
        while index < arguments.count {
            let token = arguments[index]
            index += 1
            guard token.hasPrefix("-"), token.count > 1, token != "--" else { continue }
            var flags = token.dropFirst()
            var plainFlags = ""
            while let flag = flags.first {
                flags = flags.dropFirst()
                guard takesValue.contains(flag) else {
                    if keptFlags.contains(flag) {
                        plainFlags.append(flag)
                    }
                    continue
                }
                var value = String(flags)
                if value.isEmpty, index < arguments.count {
                    value = arguments[index]
                    index += 1
                }
                if keptWithValue.contains(flag) {
                    options.append(contentsOf: ["-\(flag)", value])
                } else if flag == "p" {
                    port = Int(value)
                } else if flag == "l" {
                    user = value
                }
                break
            }
            if !plainFlags.isEmpty {
                options.append("-" + plainFlags)
            }
        }
        return (options, port, user)
    }
}

// MARK: - Running an upload

/// Runs an upload's commands. Cancelling the task stops the command that is running.
public struct RemoteFileUploader: Sendable {
    public let sshPath: String
    public let scpPath: String

    public init(sshPath: String = "/usr/bin/ssh", scpPath: String = "/usr/bin/scp") {
        self.sshPath = sshPath
        self.scpPath = scpPath
    }

    /// Prepares the remote directory and copies `localURLs` into it, calling `progress` with the number
    /// of files copied so far. Returns the remote paths in the order of `localURLs`.
    public func upload(
        _ localURLs: [URL],
        to remoteDirectory: String,
        over connection: RemoteFileUpload.Connection,
        progress: @Sendable (Int) async -> Void
    ) async throws -> [String] {
        let names = localURLs.map(\.lastPathComponent)
        let input = try RemoteFileUpload.preparationInput(remoteDirectory: remoteDirectory, fileNames: names)
        let prepared = try await Self.run(
            sshPath,
            RemoteFileUpload.preparationArguments(connection: connection),
            input: input
        )
        guard prepared.status == 0 else {
            throw RemoteFileUpload.UploadError.preparationFailed(prepared.errorSummary)
        }
        let preparation = try RemoteFileUpload.parsePreparationOutput(prepared.output, expectedCount: names.count)

        var remotePaths: [String] = []
        for (localURL, remoteName) in zip(localURLs, preparation.remoteNames) {
            try Task.checkCancellation()
            let isDirectory = (try? localURL.resourceValues(forKeys: [.isDirectoryKey]))?.isDirectory ?? false
            let copy = RemoteFileUpload.FileCopy(localURL: localURL, remoteName: remoteName, isDirectory: isDirectory)
            let result = try await Self.run(
                scpPath,
                RemoteFileUpload.copyArguments(connection: connection, copy: copy, remoteDirectory: preparation.remoteDirectory),
                input: nil
            )
            guard result.status == 0 else {
                throw RemoteFileUpload.UploadError.copyFailed(fileName: localURL.lastPathComponent, message: result.errorSummary)
            }
            remotePaths.append(RemoteFileUpload.remotePath(remoteName, in: preparation.remoteDirectory))
            await progress(remotePaths.count)
        }
        return remotePaths
    }

    struct CommandResult {
        let status: Int32
        let output: String
        let errorOutput: String

        /// OpenSSH's last lines, which name the problem, without the post-quantum key exchange notice.
        var errorSummary: String {
            let lines = errorOutput
                .components(separatedBy: .newlines)
                .map { $0.trimmingCharacters(in: .whitespaces) }
                .filter { !$0.isEmpty && !$0.hasPrefix("**") }
            let summary = lines.suffix(3).joined(separator: "\n")
            return summary.isEmpty ? "exit \(status)" : summary
        }
    }

    static func run(_ executable: String, _ arguments: [String], input: Data?) async throws -> CommandResult {
        let command = RunningCommand(executable: executable, arguments: arguments, input: input)
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                command.start(continuation)
            }
        } onCancel: {
            command.cancel()
        }
    }

    /// One command run, shared between the task that waits for it and the handler that cancels it.
    private final class RunningCommand: @unchecked Sendable {
        private let lock = NSLock()
        private let process = Process()
        private let input: Data?
        private var isCancelled = false

        init(executable: String, arguments: [String], input: Data?) {
            process.executableURL = URL(fileURLWithPath: executable)
            process.arguments = arguments
            self.input = input
        }

        func start(_ continuation: CheckedContinuation<CommandResult, Error>) {
            let outputPipe = Pipe()
            let errorPipe = Pipe()
            let inputPipe = input.map { _ in Pipe() }
            process.standardOutput = outputPipe
            process.standardError = errorPipe
            process.standardInput = inputPipe ?? FileHandle.nullDevice
            let collector = OutputCollector(output: outputPipe, error: errorPipe)
            process.terminationHandler = { [weak self] finished in
                let (output, errorOutput) = collector.finish()
                if self?.cancelled ?? false {
                    continuation.resume(throwing: CancellationError())
                } else {
                    continuation.resume(returning: CommandResult(
                        status: finished.terminationStatus,
                        output: output,
                        errorOutput: errorOutput
                    ))
                }
            }

            lock.lock()
            if isCancelled {
                lock.unlock()
                process.terminationHandler = nil
                continuation.resume(throwing: CancellationError())
                return
            }
            do {
                try process.run()
            } catch {
                lock.unlock()
                process.terminationHandler = nil
                continuation.resume(throwing: error)
                return
            }
            lock.unlock()

            if let inputPipe, let input {
                let handle = inputPipe.fileHandleForWriting
                try? handle.write(contentsOf: input)
                try? handle.close()
            }
        }

        func cancel() {
            lock.lock()
            defer { lock.unlock() }
            isCancelled = true
            if process.isRunning {
                process.terminate()
            }
        }

        private var cancelled: Bool {
            lock.lock()
            defer { lock.unlock() }
            return isCancelled
        }
    }

    /// Drains stdout and stderr while the command runs, so a full pipe never blocks it.
    private final class OutputCollector: @unchecked Sendable {
        private let lock = NSLock()
        private var output = Data()
        private var errorOutput = Data()
        private let outputHandle: FileHandle
        private let errorHandle: FileHandle

        init(output: Pipe, error: Pipe) {
            outputHandle = output.fileHandleForReading
            errorHandle = error.fileHandleForReading
            outputHandle.readabilityHandler = { [weak self] handle in
                self?.append(handle.availableData, toError: false)
            }
            errorHandle.readabilityHandler = { [weak self] handle in
                self?.append(handle.availableData, toError: true)
            }
        }

        private func append(_ data: Data, toError: Bool) {
            lock.lock()
            defer { lock.unlock() }
            if toError {
                errorOutput.append(data)
            } else {
                output.append(data)
            }
        }

        func finish() -> (String, String) {
            outputHandle.readabilityHandler = nil
            errorHandle.readabilityHandler = nil
            let restOutput = outputHandle.readDataToEndOfFile()
            let restError = errorHandle.readDataToEndOfFile()
            lock.lock()
            defer { lock.unlock() }
            output.append(restOutput)
            errorOutput.append(restError)
            return (String(decoding: output, as: UTF8.self), String(decoding: errorOutput, as: UTF8.self))
        }
    }
}
