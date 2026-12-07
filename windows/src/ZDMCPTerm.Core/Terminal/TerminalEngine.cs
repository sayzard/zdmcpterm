using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ZDMCPTerm.Core.Native;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// One libghostty-vt terminal: the screen state that PTY output updates, that the renderer draws and that
/// MCP reads (<c>read_terminal_screen</c>). The macOS app gets the same from Ghostty's
/// <c>InMemoryTerminalSession</c>.
/// </summary>
/// <remarks>
/// libghostty-vt handles are not thread-safe, so every access goes through <see cref="_gate"/>: the PTY
/// reader thread (<see cref="Feed"/>), MCP reads and the renderer. Callbacks from libghostty run inside
/// <see cref="Feed"/> while the gate is held; their handlers must not call back into this engine and should
/// only queue work (for example, replies for the PTY writer).
/// </remarks>
public sealed unsafe class TerminalEngine : IDisposable
{
    private readonly Lock _gate = new();
    private nint _terminal;
    private nint _formatter;
    private GCHandle _self;
    private bool _disposed;

    /// <summary>Bytes the terminal answers the program with (device attributes, cursor reports). Write them to the PTY.</summary>
    public event Action<byte[]>? ReplyToPty;

    /// <summary>The program changed the title (OSC 0/2).</summary>
    public event Action? TitleChanged;

    /// <summary>The program reported its working directory (OSC 7).</summary>
    public event Action? WorkingDirectoryChanged;

    /// <summary>The program rang the bell (BEL).</summary>
    public event Action? Bell;

    public TerminalEngine(ushort cols, ushort rows, nuint maxScrollbackLines = 10_000)
    {
        if (cols == 0 || rows == 0) throw new ArgumentOutOfRangeException(nameof(cols), "cols and rows must be positive");
        Check(GhosttyVt.TerminalNew(null, out _terminal, cols, rows), "ghostty_terminal_new");
        _self = GCHandle.Alloc(this);
        var userdata = (void*)GCHandle.ToIntPtr(_self);
        Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptUserdata, userdata), "set userdata");
        Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptWritePty,
            (void*)(delegate* unmanaged[Cdecl]<nint, nint, byte*, nuint, void>)&OnWritePty), "set write_pty");
        Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptTitleChanged,
            (void*)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnTitleChanged), "set title_changed");
        Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptPwdChanged,
            (void*)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnPwdChanged), "set pwd_changed");
        Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptBell,
            (void*)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnBell), "set bell");
        nuint limit = maxScrollbackLines;
        Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptScrollbackMaxLines, &limit), "set scrollback limit");
        Check(GhosttyVt.FormatterTerminalNew(null, out _formatter, _terminal), "ghostty_formatter_terminal_new");
    }

    /// <summary>Feeds PTY output into the terminal.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            fixed (byte* p = data)
            {
                GhosttyVt.TerminalVtWrite(_terminal, p, (nuint)data.Length);
            }
        }
    }

    public void Resize(ushort cols, ushort rows, uint cellWidthPx = 0, uint cellHeightPx = 0)
    {
        if (cols == 0 || rows == 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            Check(GhosttyVt.TerminalResize(_terminal, cols, rows, cellWidthPx, cellHeightPx), "ghostty_terminal_resize");
        }
    }

    public (ushort Cols, ushort Rows) Size
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return (GetUInt16(GhosttyVt.DataCols), GetUInt16(GhosttyVt.DataRows));
            }
        }
    }

    public (ushort X, ushort Y) Cursor
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return (GetUInt16(GhosttyVt.DataCursorX), GetUInt16(GhosttyVt.DataCursorY));
            }
        }
    }

    /// <summary>Lines kept above the active area.</summary>
    public long ScrollbackRows
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                nuint value = 0;
                Check(GhosttyVt.TerminalGet(_terminal, GhosttyVt.DataScrollbackRows, &value), "get scrollback rows");
                return (long)value;
            }
        }
    }

    public string Title => ReadStringData(GhosttyVt.DataTitle);

    /// <summary>The working directory the program last reported with OSC 7, or an empty string.</summary>
    public string WorkingDirectoryUri => ReadStringData(GhosttyVt.DataPwd);

    /// <summary>
    /// The text of the visible viewport, one line per row, trailing spaces trimmed. This is what
    /// <c>read_terminal_screen</c> returns.
    /// </summary>
    public string ReadViewportText()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var cols = GetUInt16(GhosttyVt.DataCols);
            var rows = GetUInt16(GhosttyVt.DataRows);
            var start = new GhosttyVt.GhosttyPoint { Tag = GhosttyVt.PointViewport, X = 0, Y = 0 };
            var end = new GhosttyVt.GhosttyPoint { Tag = GhosttyVt.PointViewport, X = (ushort)(cols - 1), Y = (uint)(rows - 1) };
            Check(GhosttyVt.TerminalGridRef(_terminal, start, out var startRef), "grid_ref viewport start");
            Check(GhosttyVt.TerminalGridRef(_terminal, end, out var endRef), "grid_ref viewport end");
            var selection = new GhosttyVt.GhosttySelection { Start = startRef, End = endRef, Rectangle = 0 };
            Check(GhosttyVt.FormatterSet(_formatter, GhosttyVt.FormatterOptSelection, &selection), "formatter selection");
            try
            {
                return FormatLocked(unwrap: false);
            }
            finally
            {
                GhosttyVt.FormatterSet(_formatter, GhosttyVt.FormatterOptSelection, null);
            }
        }
    }

    /// <summary>The whole active screen including scrollback, as plain text.</summary>
    public string ReadAllText(bool unwrap = false)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return FormatLocked(unwrap);
        }
    }

    /// <summary>
    /// The first half of a render-state update, the only half that reads the terminal, so the only one that
    /// holds the gate (see <see cref="TerminalRenderState"/>).
    /// </summary>
    internal void BeginRenderUpdate(nint renderState)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            Check(GhosttyVt.RenderStateBeginUpdate(renderState, _terminal), "ghostty_render_state_begin_update");
        }
    }

    public void ScrollViewportToBottom() => Scroll(new GhosttyVt.GhosttyScrollViewport { Tag = GhosttyVt.ScrollBottom });

    public void ScrollViewportBy(int rows) =>
        Scroll(new GhosttyVt.GhosttyScrollViewport { Tag = GhosttyVt.ScrollDelta, Delta = rows });

    private void Scroll(GhosttyVt.GhosttyScrollViewport behavior)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            Check(GhosttyVt.TerminalScrollViewport(_terminal, behavior), "ghostty_terminal_scroll_viewport");
        }
    }

    private string FormatLocked(bool unwrap)
    {
        int emit = GhosttyVt.FormatPlain;
        byte trim = 1;
        byte unwrapValue = unwrap ? (byte)1 : (byte)0;
        Check(GhosttyVt.FormatterSet(_formatter, GhosttyVt.FormatterOptEmit, &emit), "formatter emit");
        Check(GhosttyVt.FormatterSet(_formatter, GhosttyVt.FormatterOptTrim, &trim), "formatter trim");
        Check(GhosttyVt.FormatterSet(_formatter, GhosttyVt.FormatterOptUnwrap, &unwrapValue), "formatter unwrap");

        // Ask for the size first, then format into a buffer of that size.
        var result = GhosttyVt.FormatterFormatBuf(_formatter, null, 0, out var needed);
        if (result == GhosttyVt.Success) return string.Empty;
        if (result != GhosttyVt.OutOfSpace) Check(result, "ghostty_formatter_format_buf (size)");
        var buffer = new byte[(int)needed];
        fixed (byte* p = buffer)
        {
            Check(GhosttyVt.FormatterFormatBuf(_formatter, p, (nuint)buffer.Length, out var written), "ghostty_formatter_format_buf");
            return Encoding.UTF8.GetString(buffer, 0, (int)written);
        }
    }

    private string ReadStringData(int data)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            GhosttyVt.GhosttyString value = default;
            var result = GhosttyVt.TerminalGet(_terminal, data, &value);
            if (result == GhosttyVt.NoValue) return string.Empty;
            Check(result, "ghostty_terminal_get string");
            return GhosttyVt.ReadString(value);
        }
    }

    private ushort GetUInt16(int data)
    {
        ushort value = 0;
        Check(GhosttyVt.TerminalGet(_terminal, data, &value), "ghostty_terminal_get");
        return value;
    }

    private static TerminalEngine? FromUserdata(nint userdata) =>
        userdata == 0 ? null : GCHandle.FromIntPtr(userdata).Target as TerminalEngine;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWritePty(nint terminal, nint userdata, byte* data, nuint len)
    {
        var engine = FromUserdata(userdata);
        if (engine?.ReplyToPty is not { } handler || len == 0) return;
        try
        {
            handler(new ReadOnlySpan<byte>(data, checked((int)len)).ToArray());
        }
        catch
        {
            // An exception must not unwind into native code.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTitleChanged(nint terminal, nint userdata) => Raise(FromUserdata(userdata)?.TitleChanged);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPwdChanged(nint terminal, nint userdata) => Raise(FromUserdata(userdata)?.WorkingDirectoryChanged);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBell(nint terminal, nint userdata) => Raise(FromUserdata(userdata)?.Bell);

    private static void Raise(Action? handler)
    {
        try
        {
            handler?.Invoke();
        }
        catch
        {
            // An exception must not unwind into native code.
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static void Check(int result, string what)
    {
        if (result != GhosttyVt.Success)
            throw new InvalidOperationException($"libghostty-vt {what} failed ({result})");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_formatter != 0) GhosttyVt.FormatterFree(_formatter);
            if (_terminal != 0) GhosttyVt.TerminalFree(_terminal);
            _formatter = 0;
            _terminal = 0;
            if (_self.IsAllocated) _self.Free();
        }
    }
}
