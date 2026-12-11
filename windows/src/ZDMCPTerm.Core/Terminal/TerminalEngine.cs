using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ZDMCPTerm.Core.Native;

using ZDMCPTerm.Core.Models;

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
    private nint _keyEncoder;
    private nint _keyEvent;
    private nint _mouseEncoder;
    private nint _mouseEvent;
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
        Check(GhosttyVt.KeyEncoderNew(null, out _keyEncoder), "ghostty_key_encoder_new");
        Check(GhosttyVt.KeyEventNew(null, out _keyEvent), "ghostty_key_event_new");
        Check(GhosttyVt.MouseEncoderNew(null, out _mouseEncoder), "ghostty_mouse_encoder_new");
        Check(GhosttyVt.MouseEventNew(null, out _mouseEvent), "ghostty_mouse_event_new");
        // Motion inside the cell of the last report sends nothing, as in xterm and Ghostty.
        byte trackLastCell = 1;
        Check(GhosttyVt.MouseEncoderSet(_mouseEncoder, GhosttyVt.MouseEncoderOptTrackLastCell, &trackLastCell), "mouse encoder track last cell");
    }

    /// <summary>
    /// Gives the terminal a theme's colours as its defaults (macOS <c>applyAppearance</c>, through the theme's
    /// <c>TerminalConfiguration</c>): background, foreground, cursor, and ANSI colours 0–15 over the built-in 256-colour
    /// palette. Cells already written take the new colours when next drawn.
    /// A colour that does not parse is left at the built-in default.
    /// </summary>
    public void SetTheme(TerminalTheme theme)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            SetColor(GhosttyVt.OptColorBackground, theme.Background);
            SetColor(GhosttyVt.OptColorForeground, theme.Foreground);
            SetColor(GhosttyVt.OptColorCursor, theme.CursorColor);
            // The built-in palette first, so colours the last theme set and this one leaves out are not kept.
            Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptColorPalette, null), "reset palette");
            var palette = new GhosttyVt.ColorRgb[256];
            fixed (GhosttyVt.ColorRgb* p = palette)
            {
                Check(GhosttyVt.TerminalGet(_terminal, GhosttyVt.DataColorPaletteDefault, p), "default palette");
                foreach (var (index, hex) in theme.Palette)
                {
                    if (index is >= 0 and < 256 && TerminalTheme.ParseHex(hex) is { } rgb) p[index] = new GhosttyVt.ColorRgb { R = rgb.R, G = rgb.G, B = rgb.B };
                }
                Check(GhosttyVt.TerminalSet(_terminal, GhosttyVt.OptColorPalette, p), "set palette");
            }
        }
    }

    private void SetColor(int option, string? hex)
    {
        if (TerminalTheme.ParseHex(hex) is { } rgb)
        {
            var color = new GhosttyVt.ColorRgb { R = rgb.R, G = rgb.G, B = rgb.B };
            Check(GhosttyVt.TerminalSet(_terminal, option, &color), "set color");
        }
        else
        {
            Check(GhosttyVt.TerminalSet(_terminal, option, null), "clear color");
        }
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

    /// <summary>
    /// The bytes a key press sends to the program under the modes it set (cursor-key mode, keypad mode, the
    /// Kitty keyboard protocol), or an empty array when the key sends nothing.
    /// </summary>
    public byte[] EncodeKey(in KeyInput input)
    {
        var text = string.IsNullOrEmpty(input.Text) ? [] : Encoding.UTF8.GetBytes(input.Text);
        lock (_gate)
        {
            ThrowIfDisposed();
            Check(GhosttyVt.KeyEncoderSetFromTerminal(_keyEncoder, _terminal), "ghostty_key_encoder_set_from_terminal");
            // Alt is Alt. Only macOS builds of libghostty-vt (the tests' dylib) read this option, and
            // set_from_terminal resets it, so it is set after every set_from_terminal.
            var optionAsAlt = GhosttyVt.OptionAsAltTrue;
            Check(GhosttyVt.KeyEncoderSet(_keyEncoder, GhosttyVt.KeyEncoderOptMacosOptionAsAlt, &optionAsAlt), "key encoder option-as-alt");
            if (LegacyKeysOnly)
            {
                byte off = 0;
                Check(GhosttyVt.KeyEncoderSet(_keyEncoder, GhosttyVt.KeyEncoderOptKittyFlags, &off), "key encoder kitty flags");
                Check(GhosttyVt.KeyEncoderSet(_keyEncoder, GhosttyVt.KeyEncoderOptModifyOtherKeysState2, &off), "key encoder modifyOtherKeys");
            }
            Check(GhosttyVt.KeyEventSetAction(_keyEvent, input.Repeat ? GhosttyVt.KeyActionRepeat : GhosttyVt.KeyActionPress), "key action");
            Check(GhosttyVt.KeyEventSetKey(_keyEvent, (int)input.Key), "key");
            Check(GhosttyVt.KeyEventSetMods(_keyEvent, (ushort)input.Modifiers), "key mods");
            Check(GhosttyVt.KeyEventSetConsumedMods(_keyEvent, (ushort)input.ConsumedModifiers), "key consumed mods");
            Check(GhosttyVt.KeyEventSetUnshiftedCodepoint(_keyEvent, input.UnshiftedCodepoint), "key unshifted codepoint");
            fixed (byte* textPtr = text)
            {
                // The event keeps the pointer, not the bytes, so it is cleared again before `text` is unpinned.
                Check(GhosttyVt.KeyEventSetUtf8(_keyEvent, new GhosttyVt.GhosttyString { Ptr = textPtr, Len = (nuint)text.Length }), "key text");
                try
                {
                    var buffer = stackalloc byte[64];
                    var result = GhosttyVt.KeyEncoderEncode(_keyEncoder, _keyEvent, buffer, 64, out var written);
                    if (result == GhosttyVt.OutOfSpace)
                    {
                        var bigger = new byte[(int)written];
                        fixed (byte* p = bigger)
                        {
                            Check(GhosttyVt.KeyEncoderEncode(_keyEncoder, _keyEvent, p, (nuint)bigger.Length, out written), "ghostty_key_encoder_encode");
                        }
                        return bigger.AsSpan(0, (int)written).ToArray();
                    }
                    Check(result, "ghostty_key_encoder_encode");
                    var encoded = new ReadOnlySpan<byte>(buffer, (int)written);
                    if (LegacyKeysOnly && IsCsiU(encoded)) return LegacyControlByte(input);
                    return encoded.ToArray();
                }
                finally
                {
                    GhosttyVt.KeyEventSetUtf8(_keyEvent, default);
                }
            }
        }
    }

    /// <summary>
    /// Encode keys only as legacy VT sequences, for a program behind ConPTY. ConPTY turns legacy sequences
    /// back into console key events but not the Kitty keyboard protocol or other CSI u sequences: the bundled
    /// ConPTY passes them on as separate characters and the inbox one drops them
    /// (<c>LocalTerminalSessionTests.ConsoleProgramsReceiveEncodedKeys</c>). With this set, a program's
    /// request for those protocols is ignored, and a key that has no legacy sequence sends nothing.
    /// </summary>
    public bool LegacyKeysOnly { get; set; }

    private static bool IsCsiU(ReadOnlySpan<byte> encoded) =>
        encoded.Length >= 4 && encoded[0] == 0x1B && encoded[1] == (byte)'[' && encoded[^1] == (byte)'u';

    /// <summary>
    /// Ctrl+[ is ESC in every legacy terminal (and in Kitty's legacy table), but libghostty-vt encodes it as
    /// CSI u. Other Ctrl+punctuation keys without a C0 byte send nothing.
    /// </summary>
    private static byte[] LegacyControlByte(in KeyInput input) =>
        (input.Modifiers & ~KeyModifiers.Shift) == KeyModifiers.Control && input.Key == TerminalKey.BracketLeft ? [0x1B] : [];

    /// <summary>Whether the program turned on a DEC private mode (<c>CSI ? n h</c>), or an ANSI mode.</summary>
    public bool IsModeEnabled(ushort mode, bool ansi = false)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var config = new GhosttyVt.ModeConfig { Mode = (ushort)((mode & 0x7FFF) | (ansi ? 0x8000 : 0)) };
            Check(GhosttyVt.TerminalGet(_terminal, GhosttyVt.DataMode, &config), "get mode");
            return config.Value != 0;
        }
    }

    /// <summary>
    /// The focus report (<c>CSI I</c> or <c>CSI O</c>) to send when the terminal gains or loses focus, or an
    /// empty array when the program did not ask for focus reports (mode 1004).
    /// </summary>
    public byte[] EncodeFocus(bool gained)
    {
        if (!IsModeEnabled(1004)) return [];
        var buffer = stackalloc byte[8];
        Check(GhosttyVt.FocusEncode(gained ? GhosttyVt.FocusGained : GhosttyVt.FocusLost, buffer, 8, out var written), "ghostty_focus_encode");
        return new ReadOnlySpan<byte>(buffer, (int)written).ToArray();
    }

    /// <summary>
    /// Whether the program asked for mouse reports: X10 (mode 9), normal (1000), button-event (1002) or
    /// any-event (1003) tracking. Claude Code's fullscreen renderer turns on 1000, 1002 and 1003.
    /// </summary>
    public bool IsMouseTracking
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return ModeLocked(9) || ModeLocked(1000) || ModeLocked(1002) || ModeLocked(1003);
            }
        }
    }

    /// <summary>
    /// The report a mouse event sends to the program under the tracking mode and format it set (X10, UTF-8,
    /// SGR, URxvt, SGR-Pixels), or an empty array when the event sends nothing: no tracking, a motion the mode
    /// leaves out, or a motion inside the cell of the last report. A position outside the grid, from a drag held
    /// past the view's edge, reports the nearest cell.
    /// </summary>
    public byte[] EncodeMouse(in MouseInput input)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var cols = GetUInt16(GhosttyVt.DataCols);
            var rows = GetUInt16(GhosttyVt.DataRows);
            var cellWidth = Math.Max(1u, input.CellWidthPixels);
            var cellHeight = Math.Max(1u, input.CellHeightPixels);
            Check(GhosttyVt.MouseEncoderSetFromTerminal(_mouseEncoder, _terminal), "ghostty_mouse_encoder_set_from_terminal");
            var size = new GhosttyVt.MouseEncoderSize
            {
                Size = (nuint)sizeof(GhosttyVt.MouseEncoderSize),
                ScreenWidth = cols * cellWidth,
                ScreenHeight = rows * cellHeight,
                CellWidth = cellWidth,
                CellHeight = cellHeight,
            };
            Check(GhosttyVt.MouseEncoderSet(_mouseEncoder, GhosttyVt.MouseEncoderOptSize, &size), "mouse encoder size");
            byte anyPressed = input.AnyButtonPressed ? (byte)1 : (byte)0;
            Check(GhosttyVt.MouseEncoderSet(_mouseEncoder, GhosttyVt.MouseEncoderOptAnyButtonPressed, &anyPressed), "mouse encoder any button pressed");

            Check(GhosttyVt.MouseEventSetAction(_mouseEvent, (int)input.Action), "mouse action");
            Check(input.Button is { } button
                ? GhosttyVt.MouseEventSetButton(_mouseEvent, (int)button)
                : GhosttyVt.MouseEventClearButton(_mouseEvent), "mouse button");
            Check(GhosttyVt.MouseEventSetMods(_mouseEvent, (ushort)input.Modifiers), "mouse mods");
            var column = Math.Clamp(input.Column, 0, cols - 0.001);
            var row = Math.Clamp(input.Row, 0, rows - 0.001);
            Check(GhosttyVt.MouseEventSetPosition(_mouseEvent, new GhosttyVt.MousePosition
            {
                X = (float)(column * cellWidth),
                Y = (float)(row * cellHeight),
            }), "mouse position");

            var buffer = stackalloc byte[128];
            Check(GhosttyVt.MouseEncoderEncode(_mouseEncoder, _mouseEvent, buffer, 128, out var written), "ghostty_mouse_encoder_encode");
            return new ReadOnlySpan<byte>(buffer, (int)written).ToArray();
        }
    }

    private bool ModeLocked(ushort mode)
    {
        var config = new GhosttyVt.ModeConfig { Mode = mode };
        Check(GhosttyVt.TerminalGet(_terminal, GhosttyVt.DataMode, &config), "get mode");
        return config.Value != 0;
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
            if (_mouseEvent != 0) GhosttyVt.MouseEventFree(_mouseEvent);
            if (_mouseEncoder != 0) GhosttyVt.MouseEncoderFree(_mouseEncoder);
            if (_keyEvent != 0) GhosttyVt.KeyEventFree(_keyEvent);
            if (_keyEncoder != 0) GhosttyVt.KeyEncoderFree(_keyEncoder);
            if (_formatter != 0) GhosttyVt.FormatterFree(_formatter);
            if (_terminal != 0) GhosttyVt.TerminalFree(_terminal);
            _mouseEvent = _mouseEncoder = _keyEvent = _keyEncoder = _formatter = _terminal = 0;
            if (_self.IsAllocated) _self.Free();
        }
    }
}
