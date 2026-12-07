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

    public static string ReadString(in GhosttyString value)
    {
        if (value.Ptr == null || value.Len == 0) return string.Empty;
        return System.Text.Encoding.UTF8.GetString(value.Ptr, checked((int)value.Len));
    }
}
