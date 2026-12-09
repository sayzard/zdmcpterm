import AppKit
import UniformTypeIdentifiers
import ZDMCPTermCore

/// The files a drag onto a terminal carries: files from Finder, or an image with no file of its own
/// (dragged out of a browser), which is written to a file first.
enum DroppedFiles {
    /// Encoded images taken as they are, in this order; TIFF (what AppKit drags carry) becomes PNG.
    private static let imageTypes: [(type: NSPasteboard.PasteboardType, fileExtension: String)] = [
        (.png, "png"),
        (NSPasteboard.PasteboardType(UTType.jpeg.identifier), "jpg"),
        (NSPasteboard.PasteboardType(UTType.gif.identifier), "gif"),
        (NSPasteboard.PasteboardType(UTType.webP.identifier), "webp"),
        (.tiff, "png"),
    ]

    /// Whether the drag carries files or an image. Reads no file or image data.
    static func isAvailable(in pasteboard: NSPasteboard) -> Bool {
        pasteboard.canReadObject(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true])
            || pasteboard.availableType(from: imageTypes.map(\.type)) != nil
    }

    /// The dragged files, or the dragged image written to a file; nil when neither can be read.
    static func read(from pasteboard: NSPasteboard) -> [URL]? {
        let files = (pasteboard.readObjects(
            forClasses: [NSURL.self],
            options: [.urlReadingFileURLsOnly: true]
        ) as? [URL]) ?? []
        if !files.isEmpty {
            return files
        }
        for candidate in imageTypes {
            guard var data = pasteboard.data(forType: candidate.type), !data.isEmpty else { continue }
            if candidate.type == .tiff {
                guard let png = NSBitmapImageRep(data: data)?.representation(using: .png, properties: [:]) else {
                    continue
                }
                data = png
            }
            guard let url = try? PastedImageStaging.stage(data, fileExtension: candidate.fileExtension) else {
                return nil
            }
            return [url]
        }
        return nil
    }
}
