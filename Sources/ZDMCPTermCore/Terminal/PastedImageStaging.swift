import CryptoKit
import Foundation

/// Writes images pasted into a terminal to files, so the program in the terminal gets a path it can open.
///
/// A terminal pastes text, and a screenshot copied to the clipboard has no file behind it. Programs such
/// as Claude Code attach a pasted image path as an image (`[Image #1]`), so pasting an image-only
/// clipboard writes the image here and pastes the file's path instead.
///
/// Files are named after their content, so pasting the same image again reuses its file. Every shell
/// runs inside the app and ends with it, so the app empties the directory when it launches and quits;
/// while it runs, files older than `staleFileAge` are removed whenever another image is staged.
public enum PastedImageStaging {
    public static let staleFileAge: TimeInterval = 24 * 60 * 60

    public static var defaultDirectory: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("zdmcpterm-paste", isDirectory: true)
    }

    /// Characters a POSIX shell would otherwise interpret in a word: the set Ghostty escapes for a dropped file.
    private static let shellSensitiveScalars: Set<Unicode.Scalar> = [
        "\\", " ", "(", ")", "[", "]", "{", "}", "<", ">", "\"", "'", "`",
        "!", "#", "$", "&", ";", "|", "*", "?", "\t",
    ]

    /// Returns the URL of a file in `directory` that holds `data` and that only the current user can read.
    /// An image staged before is reused. Files older than `staleFileAge` are removed first.
    public static func stage(
        _ data: Data,
        fileExtension: String,
        in directory: URL = defaultDirectory,
        now: Date = Date()
    ) throws -> URL {
        let manager = FileManager.default
        try manager.createDirectory(
            at: directory,
            withIntermediateDirectories: true,
            attributes: [.posixPermissions: 0o700]
        )
        removeFiles(in: directory, olderThan: now.addingTimeInterval(-staleFileAge))

        let url = fileURL(for: data, fileExtension: fileExtension, in: directory)
        if manager.fileExists(atPath: url.path) {
            // Pasted again: keep it out of the next sweep.
            try manager.setAttributes([.modificationDate: now], ofItemAtPath: url.path)
            return url
        }
        guard manager.createFile(atPath: url.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
            throw CocoaError(.fileWriteUnknown, userInfo: [NSFilePathErrorKey: url.path])
        }
        try manager.setAttributes([.modificationDate: now], ofItemAtPath: url.path)
        return url
    }

    /// Removes `directory` with every staged image in it.
    public static func removeAllFiles(in directory: URL = defaultDirectory) {
        try? FileManager.default.removeItem(at: directory)
    }

    /// The path as it reads typed at a shell prompt, with shell-sensitive characters backslash-escaped.
    public static func shellEscaped(_ path: String) -> String {
        var result = String.UnicodeScalarView()
        for scalar in path.unicodeScalars {
            if shellSensitiveScalars.contains(scalar) {
                result.append("\\")
            }
            result.append(scalar)
        }
        return String(result)
    }

    static func fileURL(for data: Data, fileExtension: String, in directory: URL) -> URL {
        let digest = SHA256.hash(data: data).prefix(16).map { String(format: "%02x", $0) }.joined()
        return directory.appendingPathComponent("clipboard-\(digest).\(fileExtension)")
    }

    static func removeFiles(in directory: URL, olderThan cutoff: Date) {
        let manager = FileManager.default
        guard let files = try? manager.contentsOfDirectory(
            at: directory,
            includingPropertiesForKeys: [.contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else { return }
        for file in files {
            let modified = (try? file.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate
            if let modified, modified < cutoff {
                try? manager.removeItem(at: file)
            }
        }
    }
}
