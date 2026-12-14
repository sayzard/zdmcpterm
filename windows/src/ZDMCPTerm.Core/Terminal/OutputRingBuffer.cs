using System.Text;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>Output read from an <see cref="OutputRingBuffer"/>: the text, the sequence number to read from next,
/// and whether output after <c>sinceSeq</c> was already dropped.</summary>
public sealed record OutputReadResult(string Text, ulong NextSeq, bool Truncated);

/// <summary>
/// Port of the macOS <c>OutputRingBuffer</c>: the last <c>maxBytes</c> of a terminal's raw output, in numbered
/// chunks, so an MCP client can read what arrived since its last read. Thread-safe.
/// </summary>
public sealed class OutputRingBuffer
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly int _maxBytes;
    private readonly Queue<(ulong Seq, byte[] Data)> _chunks = new();
    private int _totalBytes;
    private ulong _currentSeq;
    private ulong _earliestSeq = 1;
    private DateTimeOffset _lastUpdatedAt = DateTimeOffset.MinValue;

    public OutputRingBuffer(int maxBytes = 2 * 1024 * 1024, TimeProvider? time = null)
    {
        _maxBytes = Math.Max(maxBytes, 4096);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Stores a copy of <paramref name="data"/> (the caller may reuse its buffer) and returns its sequence number.
    /// Empty data stores nothing and returns <see cref="LatestSeq"/>.
    /// </summary>
    public ulong Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return LatestSeq;
        lock (_gate)
        {
            _currentSeq++;
            var slice = data.Length > _maxBytes ? data[^_maxBytes..] : data;
            _chunks.Enqueue((_currentSeq, slice.ToArray()));
            _totalBytes += slice.Length;
            _lastUpdatedAt = _time.GetUtcNow();

            while (_totalBytes > _maxBytes && _chunks.Count > 0)
            {
                _totalBytes -= _chunks.Dequeue().Data.Length;
                _earliestSeq = _chunks.TryPeek(out var first) ? first.Seq : _currentSeq + 1;
            }
            return _currentSeq;
        }
    }

    public ulong LatestSeq
    {
        get
        {
            lock (_gate) return _currentSeq;
        }
    }

    /// <summary>When output last arrived (<see cref="DateTimeOffset.MinValue"/> before any).</summary>
    public DateTimeOffset LastActivityDate
    {
        get
        {
            lock (_gate) return _lastUpdatedAt;
        }
    }

    /// <summary>
    /// The output after chunk <paramref name="sinceSeq"/> (all of it for 0), decoded as UTF-8 with U+FFFD for
    /// invalid bytes and, with <paramref name="stripANSI"/>, passed through <see cref="ANSIStripper.Strip"/>.
    /// </summary>
    public OutputReadResult Read(ulong sinceSeq = 0, bool stripANSI = true)
    {
        byte[] combined;
        ulong nextSeq;
        bool truncated;
        lock (_gate)
        {
            nextSeq = _currentSeq;
            // macOS writes sinceSeq + 1 < earliestSeq; this form cannot overflow (earliestSeq is at least 1).
            truncated = sinceSeq > 0 && sinceSeq < _earliestSeq - 1 && _chunks.Count > 0;
            var length = 0;
            foreach (var chunk in _chunks)
            {
                if (chunk.Seq > sinceSeq) length += chunk.Data.Length;
            }
            combined = new byte[length];
            var offset = 0;
            foreach (var chunk in _chunks)
            {
                if (chunk.Seq <= sinceSeq) continue;
                chunk.Data.CopyTo(combined, offset);
                offset += chunk.Data.Length;
            }
        }

        var raw = Encoding.UTF8.GetString(combined);
        return new OutputReadResult(stripANSI ? ANSIStripper.Strip(raw) : raw, nextSeq, truncated);
    }

    /// <summary>
    /// Whether output after <paramref name="seq"/> was dropped to keep the buffer within its size, so <see cref="Read"/>
    /// lacks its start. Unlike <see cref="OutputReadResult.Truncated"/>, this also answers for 0, a session's first output.
    /// </summary>
    public bool HasDroppedOutput(ulong seq)
    {
        lock (_gate) return _currentSeq > seq && seq < _earliestSeq - 1;
    }

    /// <summary>The last <paramref name="maxLines"/> lines of all stored output.</summary>
    public string TailLines(int maxLines, bool stripANSI = true)
    {
        var text = Read(0, stripANSI).Text;
        if (maxLines <= 0) return "";
        var lines = text.Split('\n');
        return lines.Length <= maxLines ? text : string.Join('\n', lines[^maxLines..]);
    }

    /// <summary>Drops all stored output; sequence numbers keep counting.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _chunks.Clear();
            _totalBytes = 0;
            _earliestSeq = _currentSeq + 1;
        }
    }
}
