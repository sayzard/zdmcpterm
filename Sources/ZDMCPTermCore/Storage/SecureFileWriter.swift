import Darwin
import Foundation

/// Writes sensitive configuration files atomically with `0700` parent directory permissions
/// and `0600` file permissions from creation time (preventing world-readable TOCTOU windows).
public enum SecureFileWriter {
    public static func writeAtomic(_ data: Data, to url: URL) throws {
        let fm = FileManager.default
        let dir = url.deletingLastPathComponent()
        try fm.createDirectory(at: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try? fm.setAttributes([.posixPermissions: 0o700], ofItemAtPath: dir.path)

        let tempURL = dir.appendingPathComponent(".\(url.lastPathComponent).tmp.\(UUID().uuidString)")
        let tempPath = tempURL.path

        let fd = Darwin.open(tempPath, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, mode_t(0o600))
        guard fd >= 0 else {
            throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
        }

        var writeError: Error?
        data.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress, rawBuf.count > 0 else { return }
            var totalWritten = 0
            while totalWritten < rawBuf.count {
                let n = Darwin.write(fd, base.advanced(by: totalWritten), rawBuf.count - totalWritten)
                if n < 0 {
                    if errno == EINTR { continue }
                    writeError = NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
                    break
                }
                totalWritten += n
            }
        }

        if writeError == nil {
            _ = Darwin.fchmod(fd, mode_t(0o600))
            _ = Darwin.fsync(fd)
        }
        _ = Darwin.close(fd)

        if let writeError {
            _ = Darwin.unlink(tempPath)
            throw writeError
        }

        if Darwin.rename(tempPath, url.path) != 0 {
            let err = NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
            _ = Darwin.unlink(tempPath)
            throw err
        }
    }

    public static func tightenPermissionsIfExists(directoryURL: URL, fileURL: URL) {
        let fm = FileManager.default
        if fm.fileExists(atPath: directoryURL.path) {
            try? fm.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directoryURL.path)
        }
        if fm.fileExists(atPath: fileURL.path) {
            try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: fileURL.path)
        }
    }
}
