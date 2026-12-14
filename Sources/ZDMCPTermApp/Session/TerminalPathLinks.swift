import AppKit
import GhosttyTerminal
import ZDMCPTermCore

/// Underlines the file path under the pointer in a local terminal and shows a menu for it when it is clicked.
/// `ZDMCPTermTerminalView` forwards its mouse events here.
@MainActor
final class TerminalPathLinks: NSObject {
    /// The rows that Ghostty wrapped from one line, and the text in them.
    private struct Line: Equatable {
        let firstCell: Int
        let lastCell: Int
        let columns: Int
        let text: [Character]
    }

    private struct Link {
        let line: Line
        let match: TerminalPathDetector.Match
        let cells: ClosedRange<Int>
    }

    private struct Lookup {
        let line: Line
        let offset: Int
        let cell: Int
        let workingDirectories: [String]
    }

    /// The folders that relative paths are looked up in; nil where paths are not this Mac's, as over SSH.
    var workingDirectories: () -> [String]? = { nil }
    var surface: TerminalSurface? {
        didSet { clear() }
    }

    /// The grid as Ghostty last reported it.
    var grid: TerminalGridMetrics? {
        didSet { if grid != oldValue { clear() } }
    }

    private unowned let view: ZDMCPTermTerminalView
    private let underline = UnderlineView()
    private var link: Link?
    private var pointerCell: Int?
    /// The file system can be slow (a network volume), so one lookup runs at a time and only the latest one waits.
    private let queue = DispatchQueue(label: "dev.zdmcpterm.path-links", qos: .userInitiated)
    private var isLookingUp = false
    private var nextLookup: Lookup?
    private var staleCheck: Timer?

    private static let maxWrappedRows = 12

    init(view: ZDMCPTermTerminalView) {
        self.view = view
        super.init()
    }

    // MARK: - Pointer

    func pointerMoved(to point: NSPoint) {
        guard view.window?.isKeyWindow == true, NSEvent.pressedMouseButtons == 0,
              let columns = grid.map({ Int($0.columns) }), columns > 0,
              let position = view.viewportCell(at: point)
        else {
            clear()
            return
        }
        let cell = position.row * columns + position.column
        guard cell != pointerCell else { return }
        pointerCell = cell
        if let link, link.cells.contains(cell), isCurrent(link) { return }
        hideLink()
        nextLookup = nil
        guard let directories = workingDirectories(),
              let line = readLine(atRow: position.row, columns: columns),
              let offset = offset(ofCell: cell, in: line)
        else { return }
        nextLookup = Lookup(line: line, offset: offset, cell: cell, workingDirectories: directories)
        startLookup()
    }

    func clear() {
        pointerCell = nil
        nextLookup = nil
        hideLink()
    }

    /// Whether a click at `point` lands on the underlined path.
    func containsLink(at point: NSPoint) -> Bool {
        guard let link, let position = view.viewportCell(at: point) else { return false }
        return link.cells.contains(position.row * link.line.columns + position.column) && isCurrent(link)
    }

    private func startLookup() {
        guard !isLookingUp, let lookup = nextLookup else { return }
        nextLookup = nil
        isLookingUp = true
        queue.async { [weak self] in
            let match = TerminalPathDetector.match(
                in: lookup.line.text, at: lookup.offset, workingDirectories: lookup.workingDirectories
            )
            DispatchQueue.main.async {
                guard let self else { return }
                self.isLookingUp = false
                if let match, self.pointerCell == lookup.cell {
                    self.show(match, in: lookup.line)
                }
                self.startLookup()
            }
        }
    }

    // MARK: - Reading the screen

    private func text(_ first: Int, _ last: Int, _ columns: Int) -> String? {
        surface?.readCells(first ... last, columns: columns, viewport: true)?.text
    }

    /// Ghostty puts a newline between two rows unless the first one wraps into the second.
    private func readLine(atRow row: Int, columns: Int) -> Line? {
        guard let rows = grid.map({ Int($0.rows) }), row < rows else { return nil }
        func isBlank(_ row: Int) -> Bool {
            text(row * columns, (row + 1) * columns - 1, columns)?.allSatisfy(\.isWhitespace) ?? true
        }
        func wraps(_ row: Int) -> Bool {
            !isBlank(row) && !isBlank(row + 1)
                && text(row * columns, (row + 2) * columns - 1, columns)?.contains("\n") == false
        }
        var first = row
        var last = row
        while first > 0, row - first < Self.maxWrappedRows, wraps(first - 1) { first -= 1 }
        while last + 1 < rows, last - row < Self.maxWrappedRows, wraps(last) { last += 1 }
        let cells = first * columns ... (last + 1) * columns - 1
        guard let text = text(cells.lowerBound, cells.upperBound, columns), !text.isEmpty else { return nil }
        return Line(firstCell: cells.lowerBound, lastCell: cells.upperBound, columns: columns, text: Array(text))
    }

    /// A wide character covers two cells, so positions in the text come from reading the line up to the cell.
    private func count(throughCell cell: Int, in line: Line) -> Int {
        text(line.firstCell, cell, line.columns)?.count ?? 0
    }

    private func offset(ofCell cell: Int, in line: Line) -> Int? {
        guard text(cell, cell, line.columns)?.allSatisfy(\.isWhitespace) == false
            || cell > line.firstCell && text(cell - 1, cell, line.columns)?.last?.isWhitespace == false
        else { return nil }
        let offset = count(throughCell: cell, in: line) - 1
        return line.text.indices.contains(offset) ? offset : nil
    }

    /// The first cell at which `count` characters of the line have been read.
    private func cell(reaching count: Int, in line: Line) -> Int {
        var low = line.firstCell
        var high = line.lastCell
        while low < high {
            let middle = (low + high) / 2
            if self.count(throughCell: middle, in: line) >= count {
                high = middle
            } else {
                low = middle + 1
            }
        }
        return low
    }

    private func isCurrent(_ link: Link) -> Bool {
        readLine(atRow: link.cells.lowerBound / link.line.columns, columns: link.line.columns) == link.line
    }

    // MARK: - Underline

    private func show(_ match: TerminalPathDetector.Match, in line: Line) {
        let first = cell(reaching: match.range.lowerBound + 1, in: line)
        // Up to the next character, so a wide last character is covered whole.
        let last = match.range.upperBound < line.text.count
            ? cell(reaching: match.range.upperBound + 1, in: line) - 1
            : cell(reaching: match.range.upperBound, in: line)
        guard first <= last else { return }
        let link = Link(line: line, match: match, cells: first ... last)
        guard isCurrent(link) else { return }
        self.link = link

        if underline.superview == nil {
            underline.frame = view.bounds
            underline.autoresizingMask = [.width, .height]
            view.addSubview(underline)
        }
        underline.rows = rowRects(of: link)
        // Output, scrolling or a resize can move the text while the pointer rests on it.
        staleCheck = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, let link = self.link else { return }
                if self.view.window == nil || !self.isCurrent(link) { self.clear() }
            }
        }
    }

    private func hideLink() {
        link = nil
        staleCheck?.invalidate()
        staleCheck = nil
        underline.rows = []
    }

    /// The area of each row the link covers, from the top-left corner of the view.
    private func rowRects(of link: Link) -> [NSRect] {
        guard let surface, let grid else { return [] }
        let columns = link.line.columns
        let scale = view.window?.backingScaleFactor ?? 2
        let cell = NSSize(width: CGFloat(grid.cellWidthPixels) / scale, height: CGFloat(grid.cellHeightPixels) / scale)
        return (link.cells.lowerBound / columns ... link.cells.upperBound / columns).compactMap { row -> NSRect? in
            let first = max(link.cells.lowerBound, row * columns)
            let last = min(link.cells.upperBound, (row + 1) * columns - 1)
            guard let baseline = surface.readCells(first ... last, columns: columns, viewport: true)?.firstBaseline,
                  baseline.x >= 0
            else { return nil }
            // The underline sits on the bottom edge, just below the baseline.
            let bottom = baseline.y + 3
            return NSRect(x: baseline.x, y: bottom - cell.height, width: CGFloat(last - first + 1) * cell.width, height: cell.height)
        }
    }

    private final class UnderlineView: NSView {
        var rows: [NSRect] = [] {
            didSet {
                guard rows != oldValue else { return }
                needsDisplay = true
                window?.invalidateCursorRects(for: self)
            }
        }

        override var isFlipped: Bool { true }
        override func hitTest(_: NSPoint) -> NSView? { nil }

        override func draw(_: NSRect) {
            NSColor.linkColor.setFill()
            for row in rows {
                NSRect(x: row.minX, y: row.maxY - 1, width: row.width, height: 1).fill()
            }
        }

        override func resetCursorRects() {
            for row in rows { addCursorRect(row, cursor: .pointingHand) }
        }
    }

    // MARK: - Menu

    func showMenu(at point: NSPoint) {
        guard let link else { return }
        let url = link.match.url
        let menu = NSMenu()
        // A bundle such as an app is a folder that Finder shows as a file.
        let opensFolder = link.match.isDirectory && !NSWorkspace.shared.isFilePackage(atPath: url.path)
        menu.addItem(.sectionHeader(title: (url.path as NSString).abbreviatingWithTildeInPath))
        menu.addItem(item(
            opensFolder ? "path.menu.open_in_finder" : "path.menu.show_in_finder",
            symbol: "folder", action: opensFolder ? #selector(openInFinder(_:)) : #selector(showInFinder(_:)), url: url
        ))
        menu.addItem(item("path.menu.copy", symbol: "doc.on.doc", action: #selector(copyPath(_:)), url: url))
        menu.popUp(positioning: nil, at: point, in: view)
        clear()
    }

    private func item(_ title: String, symbol: String, action: Selector, url: URL) -> NSMenuItem {
        let item = NSMenuItem(title: L10n.tr(title), action: action, keyEquivalent: "")
        item.representedObject = url
        item.target = self
        item.image = NSImage(systemSymbolName: symbol, accessibilityDescription: nil)
        return item
    }

    @objc private func showInFinder(_ sender: NSMenuItem) {
        guard let url = sender.representedObject as? URL else { return }
        NSWorkspace.shared.activateFileViewerSelecting([url])
    }

    @objc private func openInFinder(_ sender: NSMenuItem) {
        guard let url = sender.representedObject as? URL else { return }
        if !NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath: url.path) { NSSound.beep() }
    }

    @objc private func copyPath(_ sender: NSMenuItem) {
        guard let url = sender.representedObject as? URL else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(url.path, forType: .string)
    }
}
