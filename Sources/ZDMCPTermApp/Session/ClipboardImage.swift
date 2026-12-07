import AppKit
import UniformTypeIdentifiers

/// An image on the clipboard that would paste nothing as text, such as a screenshot copied with ⌃⇧⌘4
/// or an image copied in Preview or a browser.
struct ClipboardImage {
    let data: Data
    let fileExtension: String

    /// Formats kept as they are. Anything else NSImage reads, such as TIFF, is converted to PNG.
    private static let passthroughTypes: [(type: NSPasteboard.PasteboardType, fileExtension: String)] = [
        (.png, "png"),
        (NSPasteboard.PasteboardType(UTType.jpeg.identifier), "jpg"),
        (NSPasteboard.PasteboardType(UTType.gif.identifier), "gif"),
        (NSPasteboard.PasteboardType(UTType.webP.identifier), "webp"),
    ]

    /// Whether the clipboard holds an image and no text or copied file. Text and files keep pasting
    /// as text and paths. Reads no image data.
    static func isAvailable(in pasteboard: NSPasteboard) -> Bool {
        !hasTextOrFile(pasteboard) && NSImage.canInit(with: pasteboard)
    }

    /// The clipboard image, or nil when `isAvailable(in:)` is false or the image cannot be encoded.
    static func read(from pasteboard: NSPasteboard) -> ClipboardImage? {
        guard isAvailable(in: pasteboard) else { return nil }
        for candidate in passthroughTypes {
            if let data = pasteboard.data(forType: candidate.type), !data.isEmpty {
                return ClipboardImage(data: data, fileExtension: candidate.fileExtension)
            }
        }
        guard let image = NSImage(pasteboard: pasteboard),
              let tiff = image.tiffRepresentation,
              let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:])
        else { return nil }
        return ClipboardImage(data: png, fileExtension: "png")
    }

    private static func hasTextOrFile(_ pasteboard: NSPasteboard) -> Bool {
        if let text = pasteboard.string(forType: .string), !text.isEmpty {
            return true
        }
        return pasteboard.canReadObject(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true])
    }
}
