using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZDMCPTerm.Core.Native;

/// <summary>
/// P/Invoke bindings for the parts of libghostty-vt 1.0 (include/ghostty/vt/*.h) that zdmcpterm uses.
/// Struct layouts follow the C headers for 64-bit targets: enums are 32-bit ints, unions that hold
/// `uint64_t _padding[2]` are 8-byte aligned and 16 bytes long.
/// </summary>
/// <remarks>
/// A terminal handle is not thread-safe. Every call that takes a terminal, formatter or search must be
/// serialized by the caller (see <c>TerminalEngine</c>).
/// </remarks>
internal static unsafe partial class GhosttyVt
{
    private const string Lib = "ghostty-vt";

    // GhosttyResult (types.h)
    public const int Success = 0;
    public const int OutOfMemory = -1;
    public const int InvalidValue = -2;
    public const int OutOfSpace = -3;
    public const int NoValue = -4;

    // GhosttyTerminalOption (terminal.h)
    public const int OptUserdata = 1;
    public const int OptWritePty = 2;
    public const int OptBell = 3;
    public const int OptTitleChanged = 6;
    public const int OptPwdChanged = 26;
    public const int OptScrollbackMaxLines = 29;
    public const int OptColorForeground = 12;
    public const int OptColorBackground = 13;
    public const int OptColorCursor = 14;
    public const int OptColorPalette = 15;
    public const int DataColorPaletteDefault = 25;

    // GhosttyTerminalData (terminal.h)
    public const int DataCols = 1;
    public const int DataRows = 2;
    public const int DataCursorX = 3;
    public const int DataCursorY = 4;
    public const int DataActiveScreen = 6;
    public const int DataCursorVisible = 7;
    public const int DataTitle = 12;
    public const int DataPwd = 13;
    public const int DataTotalRows = 14;
    public const int DataScrollbackRows = 15;
    public const int DataViewportActive = 32;

    // GhosttyFormatterOption / GhosttyFormatterFormat (formatter.h, types.h)
    public const int FormatterOptEmit = 1;
    public const int FormatterOptUnwrap = 2;
    public const int FormatterOptTrim = 3;
    public const int FormatterOptSelection = 4;
    public const int FormatPlain = 0;
    public const int FormatVt = 1;

    // GhosttyPointTag (point.h)
    public const int PointActive = 0;
    public const int PointViewport = 1;
    public const int PointScreen = 2;
    public const int PointHistory = 3;

    // GhosttyTerminalScrollViewportTag (terminal.h)
    public const int ScrollTop = 0;
    public const int ScrollBottom = 1;
    public const int ScrollDelta = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct GhosttyString
    {
        public byte* Ptr;
        public nuint Len;
    }

    /// <summary>GhosttyPoint: { GhosttyPointTag tag; union { {uint16 x; uint32 y;} coordinate; uint64 _padding[2]; } value; }</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct GhosttyPoint
    {
        [FieldOffset(0)] public int Tag;
        [FieldOffset(8)] public ushort X;
        [FieldOffset(12)] public uint Y;
    }

    /// <summary>GhosttyGridRef: { void *node; uint16 x; uint16 y; }</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GhosttyGridRef
    {
        public void* Node;
        public ushort X;
        public ushort Y;
    }

    /// <summary>GhosttySelection: { GhosttyGridRef start; GhosttyGridRef end; bool rectangle; }</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GhosttySelection
    {
        public GhosttyGridRef Start;
        public GhosttyGridRef End;
        public byte Rectangle;
    }

    /// <summary>GhosttyTerminalScrollViewport: { tag; union { intptr delta; size_t row; ...; uint64 _padding[2]; } value; }</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct GhosttyScrollViewport
    {
        [FieldOffset(0)] public int Tag;
        [FieldOffset(8)] public nint Delta;
    }

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int TerminalNew(void* allocator, out nint terminal, ushort cols, ushort rows);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void TerminalFree(nint terminal);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void TerminalReset(nint terminal);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_resize")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int TerminalResize(nint terminal, ushort cols, ushort rows, uint cellWidthPx, uint cellHeightPx);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_set")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int TerminalSet(nint terminal, int option, void* value);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_vt_write")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void TerminalVtWrite(nint terminal, byte* data, nuint len);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_get")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int TerminalGet(nint terminal, int data, void* output);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_scroll_viewport")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int TerminalScrollViewport(nint terminal, GhosttyScrollViewport behavior);

    [LibraryImport(Lib, EntryPoint = "ghostty_terminal_grid_ref")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int TerminalGridRef(nint terminal, GhosttyPoint point, out GhosttyGridRef reference);

    [LibraryImport(Lib, EntryPoint = "ghostty_formatter_terminal_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FormatterTerminalNew(void* allocator, out nint formatter, nint terminal);

    [LibraryImport(Lib, EntryPoint = "ghostty_formatter_set")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FormatterSet(nint formatter, int option, void* value);

    [LibraryImport(Lib, EntryPoint = "ghostty_formatter_format_buf")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FormatterFormatBuf(nint formatter, byte* buf, nuint bufLen, out nuint written);

    [LibraryImport(Lib, EntryPoint = "ghostty_formatter_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void FormatterFree(nint formatter);

    // ---- Render state (render.h, style.h, color.h, screen.h) ----

    // GhosttyRenderStateData
    public const int RenderDataCols = 1;
    public const int RenderDataRows = 2;
    public const int RenderDataDirty = 3;
    public const int RenderDataRowIterator = 4;
    public const int RenderDataCursor = 18;
    public const int RenderDataColors = 19;

    // GhosttyRenderStateDirty
    public const int DirtyFalse = 0;
    public const int DirtyPartial = 1;
    public const int DirtyFull = 2;

    // GhosttyRenderStateRowData
    public const int RowDataCells = 3;

    // GhosttyRenderStateRowCellsData
    public const int CellsDataRaw = 1;
    public const int CellsDataStyle = 2;
    public const int CellsDataGraphemesLen = 3;
    public const int CellsDataGraphemesBuf = 4;
    public const int CellsDataBgColor = 5;
    public const int CellsDataFgColor = 6;
    public const int CellsDataSelected = 7;
    public const int CellsDataHasStyling = 8;

    // GhosttyCellData, GhosttyCellWide
    public const int CellDataWide = 3;

    // GhosttyStyleFlags
    public const int StyleUnderlineShift = 8;
    public const ushort StyleUnderlineMask = 0x7 << StyleUnderlineShift;

    [StructLayout(LayoutKind.Sequential)]
    public struct ColorRgb
    {
        public byte R;
        public byte G;
        public byte B;
    }

    /// <summary>GhosttyRenderStateColors (sized): background, foreground, cursor, cursor_has_value, palette[256].</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RenderStateColors
    {
        public nuint Size;
        public ColorRgb Background;
        public ColorRgb Foreground;
        public ColorRgb Cursor;
        public byte CursorHasValue;
        public fixed byte Palette[256 * 3];
    }

    /// <summary>GhosttyRenderStateCursor (sized).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RenderStateCursor
    {
        public nuint Size;
        public byte ViewportHasValue;
        public ushort ViewportX;
        public ushort ViewportY;
        public byte WideTail;
        public byte Visible;
        public byte Blinking;
        public byte PasswordInput;
        public int VisualStyle;
    }

    /// <summary>GhosttyStyleColor: { uint8 tag; union { uint8 palette; GhosttyColorRgb rgb; } }.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StyleColor
    {
        public byte Tag;
        public ColorRgb Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Style
    {
        public StyleColor Foreground;
        public StyleColor Background;
        public StyleColor Underline;
        public ushort Flags;
        public ushort Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CodepointBuffer
    {
        public uint* Ptr;
        public nuint Cap;
        public nuint Len;
    }

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RenderStateNew(void* allocator, out nint state);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void RenderStateFree(nint state);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_begin_update")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RenderStateBeginUpdate(nint state, nint terminal);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_end_update")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RenderStateEndUpdate(nint state);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_clean")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RenderStateClean(nint state);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_get")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RenderStateGet(nint state, int data, void* output);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_iterator_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RowIteratorNew(void* allocator, out nint iterator);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_iterator_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void RowIteratorFree(nint iterator);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_iterator_next")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool RowIteratorNext(nint iterator);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_iterator_next_dirty")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool RowIteratorNextDirty(nint iterator, out ushort y);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_get")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RowGet(nint iterator, int data, void* output);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_cells_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RowCellsNew(void* allocator, out nint cells);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_cells_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void RowCellsFree(nint cells);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_cells_next")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool RowCellsNext(nint cells);

    [LibraryImport(Lib, EntryPoint = "ghostty_render_state_row_cells_get")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int RowCellsGet(nint cells, int data, void* output);

    [LibraryImport(Lib, EntryPoint = "ghostty_cell_get")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int CellGet(ulong cell, int data, void* output);

    // ---- Input: keys, focus, modes (key/encoder.h, key/event.h, focus.h, modes.h) ----

    // GhosttyTerminalData
    public const int DataMode = 37;

    // GhosttyKeyEncoderOption, GhosttyOptionAsAlt
    public const int KeyEncoderOptModifyOtherKeysState2 = 5;
    public const int KeyEncoderOptKittyFlags = 6;
    public const int KeyEncoderOptMacosOptionAsAlt = 7;
    public const int OptionAsAltTrue = 1;

    // GhosttyKeyAction
    public const int KeyActionPress = 1;
    public const int KeyActionRepeat = 2;

    // GhosttyFocusEvent
    public const int FocusGained = 0;
    public const int FocusLost = 1;

    /// <summary>GhosttyTerminalModeConfig: { GhosttyMode mode (uint16: value | ansi &lt;&lt; 15); bool value; }</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ModeConfig
    {
        public ushort Mode;
        public byte Value;
    }

    [LibraryImport(Lib, EntryPoint = "ghostty_key_encoder_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEncoderNew(void* allocator, out nint encoder);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_encoder_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void KeyEncoderFree(nint encoder);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_encoder_set")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEncoderSet(nint encoder, int option, void* value);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_encoder_set_from_terminal")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEncoderSetFromTerminal(nint encoder, nint terminal);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_encoder_encode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEncoderEncode(nint encoder, nint keyEvent, byte* buf, nuint bufLen, out nuint written);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventNew(void* allocator, out nint keyEvent);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void KeyEventFree(nint keyEvent);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_set_action")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventSetAction(nint keyEvent, int action);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_set_key")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventSetKey(nint keyEvent, int key);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_set_mods")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventSetMods(nint keyEvent, ushort mods);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_set_consumed_mods")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventSetConsumedMods(nint keyEvent, ushort mods);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_set_utf8")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventSetUtf8(nint keyEvent, GhosttyString utf8);

    [LibraryImport(Lib, EntryPoint = "ghostty_key_event_set_unshifted_codepoint")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int KeyEventSetUnshiftedCodepoint(nint keyEvent, uint codepoint);

    [LibraryImport(Lib, EntryPoint = "ghostty_focus_encode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int FocusEncode(int focusEvent, byte* buf, nuint bufLen, out nuint written);

    // ---- Input: mouse (mouse/encoder.h, mouse/event.h) ----

    // GhosttyMouseEncoderOption
    public const int MouseEncoderOptSize = 3;
    public const int MouseEncoderOptAnyButtonPressed = 4;
    public const int MouseEncoderOptTrackLastCell = 5;

    /// <summary>GhosttyMouseEncoderSize, a sized struct: <see cref="Size"/> holds its own size in bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MouseEncoderSize
    {
        public nuint Size;
        public uint ScreenWidth;
        public uint ScreenHeight;
        public uint CellWidth;
        public uint CellHeight;
        public uint PaddingTop;
        public uint PaddingBottom;
        public uint PaddingRight;
        public uint PaddingLeft;
    }

    /// <summary>GhosttyMousePosition: surface-space pixels.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MousePosition
    {
        public float X;
        public float Y;
    }

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_encoder_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEncoderNew(void* allocator, out nint encoder);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_encoder_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MouseEncoderFree(nint encoder);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_encoder_set")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEncoderSet(nint encoder, int option, void* value);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_encoder_set_from_terminal")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEncoderSetFromTerminal(nint encoder, nint terminal);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_encoder_encode")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEncoderEncode(nint encoder, nint mouseEvent, byte* buf, nuint bufLen, out nuint written);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_new")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEventNew(void* allocator, out nint mouseEvent);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MouseEventFree(nint mouseEvent);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_set_action")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEventSetAction(nint mouseEvent, int action);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_set_button")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEventSetButton(nint mouseEvent, int button);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_clear_button")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEventClearButton(nint mouseEvent);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_set_mods")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEventSetMods(nint mouseEvent, ushort mods);

    [LibraryImport(Lib, EntryPoint = "ghostty_mouse_event_set_position")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MouseEventSetPosition(nint mouseEvent, MousePosition position);

    public static string ReadString(in GhosttyString value)
    {
        if (value.Ptr == null || value.Len == 0) return string.Empty;
        return System.Text.Encoding.UTF8.GetString(value.Ptr, checked((int)value.Len));
    }
}
