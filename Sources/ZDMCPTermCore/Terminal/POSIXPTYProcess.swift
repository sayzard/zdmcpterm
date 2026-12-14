import CPTYHelper
import Darwin
import Foundation

public enum POSIXPTYError: LocalizedError, Sendable {
    case alreadyStarted
    case spawnFailed(errno: Int32)

    public var errorDescription: String? {
        switch self {
        case .alreadyStarted:
            return L10n.tr("err.pty.already_started")
        case .spawnFailed(let code):
            let msg = String(cString: strerror(code))
            return L10n.tr("err.pty.spawn_failed", code, msg)
        }
    }
}

/// Native macOS POSIX PTY process driver backed by CPTYHelper (`forkpty` + controlling TTY).
public final class POSIXPTYProcess: @unchecked Sendable {
    private let stateLock = NSLock()
    private let ioQueue: DispatchQueue
    private let writeQueue: DispatchQueue

    private var masterFD: Int32 = -1
    private var childPID: pid_t = -1
    private var readSource: DispatchSourceRead?
    private var startedAt: Date?
    private var isRunningFlag = false
    private var terminatedNotified = false

    private let onData: @Sendable (Data) -> Void
    private let onExit: @Sendable (Int32, UInt64) -> Void

    public var isRunning: Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return isRunningFlag
    }

    public var processIdentifier: pid_t {
        stateLock.lock()
        defer { stateLock.unlock() }
        return childPID
    }

    /// Who the terminal is listening to: the program this started (a shell), or one that the shell runs.
    public var foreground: ShellForeground? {
        // The descriptor is closed only after masterFD was cleared under this lock.
        stateLock.lock()
        defer { stateLock.unlock() }
        guard let group = foregroundGroupLocked() else { return nil }
        var settings = termios()
        let readsKeys = tcgetattr(masterFD, &settings) == 0 && settings.c_lflag & tcflag_t(ICANON) == 0
        let isShell = group == childPID
        return ShellForeground(isShell: isShell, processName: isShell ? nil : Self.processName(of: group), readsKeys: readsKeys)
    }

    /// The process group in the foreground, whose number is its leader's process ID.
    public var foregroundProcessGroup: pid_t? {
        stateLock.lock()
        defer { stateLock.unlock() }
        return foregroundGroupLocked()
    }

    private func foregroundGroupLocked() -> pid_t? {
        guard isRunningFlag, masterFD >= 0 else { return nil }
        let group = tcgetpgrp(masterFD)
        return group > 0 ? group : nil
    }

    private static func processName(of pid: pid_t) -> String? {
        var buffer = [CChar](repeating: 0, count: 256)
        guard proc_name(pid, &buffer, UInt32(buffer.count)) > 0 else { return nil }
        return String(decoding: buffer.prefix { $0 != 0 }.map(UInt8.init(bitPattern:)), as: UTF8.self)
    }

    public init(
        label: String = UUID().uuidString,
        onData: @escaping @Sendable (Data) -> Void,
        onExit: @escaping @Sendable (Int32, UInt64) -> Void
    ) {
        self.ioQueue = DispatchQueue(label: "dev.zdmcpterm.pty.read.\(label)", qos: .userInteractive)
        self.writeQueue = DispatchQueue(label: "dev.zdmcpterm.pty.write.\(label)", qos: .userInteractive)
        self.onData = onData
        self.onExit = onExit
    }

    deinit {
        terminate()
    }

    public func start(
        spec: ProcessLaunchSpec,
        cols: UInt16 = 80,
        rows: UInt16 = 24,
        widthPixels: UInt16 = 0,
        heightPixels: UInt16 = 0
    ) throws {
        stateLock.lock()
        if isRunningFlag {
            stateLock.unlock()
            throw POSIXPTYError.alreadyStarted
        }
        stateLock.unlock()

        let argvStrings = [spec.executable] + spec.arguments
        let envStrings = spec.environment.map { "\($0.key)=\($0.value)" }

        let cArgv = argvStrings.map { strdup($0) } + [nil]
        let cEnvp = envStrings.map { strdup($0) } + [nil]
        defer {
            for ptr in cArgv where ptr != nil { free(ptr) }
            for ptr in cEnvp where ptr != nil { free(ptr) }
        }

        var fd: Int32 = -1
        var pid: pid_t = -1
        let rc: Int32 = spec.executable.withCString { execPtr in
            if let cwd = spec.workingDirectory, !cwd.isEmpty {
                return cwd.withCString { cwdPtr in
                    cArgv.withUnsafeBufferPointer { argvBuf in
                        cEnvp.withUnsafeBufferPointer { envpBuf in
                            zdmcpterm_spawn_pty(
                                execPtr,
                                argvBuf.baseAddress,
                                envpBuf.baseAddress,
                                cwdPtr,
                                cols,
                                rows,
                                widthPixels,
                                heightPixels,
                                &fd,
                                &pid
                            )
                        }
                    }
                }
            } else {
                return cArgv.withUnsafeBufferPointer { argvBuf in
                    cEnvp.withUnsafeBufferPointer { envpBuf in
                        zdmcpterm_spawn_pty(
                            execPtr,
                            argvBuf.baseAddress,
                            envpBuf.baseAddress,
                            nil,
                            cols,
                            rows,
                            widthPixels,
                            heightPixels,
                            &fd,
                            &pid
                        )
                    }
                }
            }
        }

        guard rc == 0 else {
            throw POSIXPTYError.spawnFailed(errno: rc)
        }

        stateLock.lock()
        self.masterFD = fd
        self.childPID = pid
        self.startedAt = Date()
        self.isRunningFlag = true
        self.terminatedNotified = false
        stateLock.unlock()

        let source = DispatchSource.makeReadSource(fileDescriptor: fd, queue: ioQueue)
        source.setEventHandler { [weak self] in
            self?.drainAvailableBytes(from: fd)
        }
        source.setCancelHandler { [weak self] in
            Darwin.close(fd)
            self?.finalizeProcessExit(pid: pid)
        }

        stateLock.lock()
        self.readSource = source
        stateLock.unlock()

        source.resume()
    }

    public func write(_ data: Data) {
        guard !data.isEmpty else { return }
        writeQueue.async { [weak self] in
            guard let self else { return }
            self.stateLock.lock()
            let fd = self.masterFD
            let running = self.isRunningFlag
            self.stateLock.unlock()
            guard running, fd >= 0 else { return }

            data.withUnsafeBytes { rawBuffer in
                guard let basePtr = rawBuffer.baseAddress else { return }
                var offset = 0
                let total = rawBuffer.count
                var retries = 0
                while offset < total {
                    let written = Darwin.write(fd, basePtr.advanced(by: offset), total - offset)
                    if written > 0 {
                        offset += written
                        retries = 0
                    } else if written < 0 {
                        let err = errno
                        if err == EINTR {
                            continue
                        } else if err == EAGAIN || err == EWOULDBLOCK {
                            retries += 1
                            if retries > 200 { break }
                            usleep(2000)
                        } else {
                            break
                        }
                    } else {
                        break
                    }
                }
            }
        }
    }

    public func resize(cols: UInt16, rows: UInt16, widthPixels: UInt16 = 0, heightPixels: UInt16 = 0) {
        stateLock.lock()
        let fd = masterFD
        let pid = childPID
        let running = isRunningFlag
        stateLock.unlock()

        guard running, fd >= 0 else { return }
        _ = zdmcpterm_resize_pty(fd, cols, rows, widthPixels, heightPixels)
        if pid > 0 {
            _ = zdmcpterm_signal_pty(pid, SIGWINCH)
        }
    }

    public func terminate() {
        stateLock.lock()
        let pid = childPID
        let source = readSource
        let running = isRunningFlag
        self.isRunningFlag = false
        self.masterFD = -1
        self.readSource = nil
        stateLock.unlock()

        if running, pid > 0 {
            _ = zdmcpterm_signal_pty(pid, SIGHUP)
            _ = zdmcpterm_signal_pty(pid, SIGTERM)
        }
        source?.cancel()
    }

    private func drainAvailableBytes(from fd: Int32) {
        var buffer = [UInt8](repeating: 0, count: 16384)
        while true {
            let n = Darwin.read(fd, &buffer, buffer.count)
            if n > 0 {
                let chunk = Data(buffer[0..<n])
                onData(chunk)
            } else if n == 0 {
                // EOF
                cancelReadSource()
                return
            } else {
                let err = errno
                if err == EINTR {
                    continue
                } else if err == EAGAIN || err == EWOULDBLOCK {
                    return
                } else {
                    // EIO on macOS PTY indicates slave side closed
                    cancelReadSource()
                    return
                }
            }
        }
    }

    private func cancelReadSource() {
        stateLock.lock()
        let source = readSource
        self.readSource = nil
        self.masterFD = -1
        self.isRunningFlag = false
        stateLock.unlock()

        source?.cancel()
    }

    private func finalizeProcessExit(pid: pid_t) {
        guard pid > 0 else { return }

        var exitCode: Int32 = 0
        var reaped = zdmcpterm_waitpid_nonblocking(pid, &exitCode)
        if reaped == 0 {
            // Brief grace wait before SIGKILL if child already closed PTY
            for _ in 0..<20 {
                usleep(10_000)
                reaped = zdmcpterm_waitpid_nonblocking(pid, &exitCode)
                if reaped != 0 { break }
            }
            if reaped == 0 {
                _ = zdmcpterm_signal_pty(pid, SIGKILL)
                _ = zdmcpterm_waitpid_blocking(pid, &exitCode)
            }
        }

        stateLock.lock()
        let alreadyNotified = terminatedNotified
        terminatedNotified = true
        isRunningFlag = false
        let elapsedMs = UInt64(max(0, Date().timeIntervalSince(startedAt ?? Date()) * 1000.0))
        stateLock.unlock()

        if !alreadyNotified {
            onExit(exitCode, elapsedMs)
        }
    }
}
