import Foundation

public struct OutputReadResult: Sendable, Equatable {
    public let text: String
    public let nextSeq: UInt64
    public let truncated: Bool

    public init(text: String, nextSeq: UInt64, truncated: Bool) {
        self.text = text
        self.nextSeq = nextSeq
        self.truncated = truncated
    }
}

/// Thread-safe monotonic output ring buffer for PTY byte streams.
public final class OutputRingBuffer: @unchecked Sendable {
    private struct Chunk {
        let seq: UInt64
        let data: Data
    }

    private let lock = NSLock()
    private let maxBytes: Int
    private var chunks: [Chunk] = []
    private var totalBytes: Int = 0
    private var currentSeq: UInt64 = 0
    private var earliestSeq: UInt64 = 1
    private var lastUpdatedAt: Date = .distantPast

    public init(maxBytes: Int = 2 * 1024 * 1024) {
        self.maxBytes = max(maxBytes, 4096)
    }

    @discardableResult
    public func append(_ data: Data) -> UInt64 {
        guard !data.isEmpty else { return latestSeq }
        lock.lock()
        defer { lock.unlock() }

        currentSeq += 1
        let seq = currentSeq
        let slice = data.count > maxBytes ? data.suffix(maxBytes) : data
        chunks.append(Chunk(seq: seq, data: Data(slice)))
        totalBytes += slice.count
        lastUpdatedAt = Date()

        while totalBytes > maxBytes, !chunks.isEmpty {
            let removed = chunks.removeFirst()
            totalBytes -= removed.data.count
            earliestSeq = (chunks.first?.seq ?? (currentSeq + 1))
        }
        return seq
    }

    public var latestSeq: UInt64 {
        lock.lock()
        defer { lock.unlock() }
        return currentSeq
    }

    public var lastActivityDate: Date {
        lock.lock()
        defer { lock.unlock() }
        return lastUpdatedAt
    }

    public func read(sinceSeq: UInt64 = 0, stripANSI: Bool = true) -> OutputReadResult {
        lock.lock()
        let nextSeq = currentSeq
        let truncated = sinceSeq > 0 && sinceSeq + 1 < earliestSeq && !chunks.isEmpty
        var combined = Data()
        for chunk in chunks where chunk.seq > sinceSeq {
            combined.append(chunk.data)
        }
        lock.unlock()

        let rawText = String(decoding: combined, as: UTF8.self)
        let text = stripANSI ? ANSIStripper.strip(rawText) : rawText
        return OutputReadResult(text: text, nextSeq: nextSeq, truncated: truncated)
    }

    /// Whether output after `seq` was dropped to keep the buffer within its size, so `read(sinceSeq:)` lacks its start.
    /// Unlike `OutputReadResult.truncated`, this also answers for `seq` 0, the first output of a session.
    public func hasDroppedOutput(after seq: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return currentSeq > seq && seq + 1 < earliestSeq
    }

    public func tailLines(_ maxLines: Int, stripANSI: Bool = true) -> String {
        let result = read(sinceSeq: 0, stripANSI: stripANSI)
        guard maxLines > 0 else { return "" }
        let lines = result.text.components(separatedBy: "\n")
        if lines.count <= maxLines {
            return result.text
        }
        return lines.suffix(maxLines).joined(separator: "\n")
    }

    public func clear() {
        lock.lock()
        defer { lock.unlock() }
        chunks.removeAll()
        totalBytes = 0
        earliestSeq = currentSeq + 1
    }
}
