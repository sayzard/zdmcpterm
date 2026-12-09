import Foundation

/// Where an SSH session keeps the socket that shares its connection with file uploads.
///
/// The terminal's `ssh` runs as the connection master (`ControlMaster=yes`) on a socket of its own,
/// and `scp` and the upload's preparation command connect through it (`ControlMaster=no`), so they
/// need no second login: a password, OTP or passphrase typed once in the terminal is enough.
/// Every start of a session gets a new socket name, so sessions never depend on each other's
/// connection, and an `ssh` that is still exiting after a reconnect cannot remove its successor's
/// socket. A master ended by a signal, as when a session is closed, leaves its socket file behind,
/// so the session removes it, and the app clears the directory when it launches and quits.
public enum SSHConnectionSharing {
    /// OpenSSH refuses a control path of 104 bytes or more, and the master briefly binds the path with
    /// a 17-byte random suffix. Past this length the session runs without sharing instead of failing.
    static let maximumPathLength = 80

    public static var defaultDirectory: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-cm", isDirectory: true)
    }

    /// A new socket path in `directory`, or nil when the directory cannot be made private or the path
    /// would be too long or would hold characters OpenSSH expands (`%`, `~`) or splits on (whitespace).
    public static func preparedControlPath(in directory: URL = defaultDirectory) -> String? {
        let name = String(UUID().uuidString.prefix(8)).lowercased()
        guard let path = controlPath(named: name, in: directory) else { return nil }
        let manager = FileManager.default
        do {
            try manager.createDirectory(
                at: directory,
                withIntermediateDirectories: true,
                attributes: [.posixPermissions: 0o700]
            )
            try manager.setAttributes([.posixPermissions: 0o700], ofItemAtPath: directory.path)
        } catch {
            return nil
        }
        return path
    }

    static func controlPath(named name: String, in directory: URL) -> String? {
        let path = directory.appendingPathComponent(name).path
        guard path.utf8.count <= maximumPathLength,
              path.hasPrefix("/"),
              !path.contains("%"),
              !path.contains("~"),
              path.rangeOfCharacter(from: .whitespacesAndNewlines.union(.controlCharacters)) == nil
        else { return nil }
        return path
    }


    /// Removes the socket file at `path`; leaves anything that is not a socket alone.
    public static func removeSocket(atPath path: String) {
        var info = stat()
        guard lstat(path, &info) == 0, (info.st_mode & S_IFMT) == S_IFSOCK else { return }
        unlink(path)
    }

    /// Removes every socket in `directory`, for when no session is running.
    public static func removeAllSockets(in directory: URL = defaultDirectory) {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: directory.path) else { return }
        for name in names {
            removeSocket(atPath: directory.appendingPathComponent(name).path)
        }
    }
}
