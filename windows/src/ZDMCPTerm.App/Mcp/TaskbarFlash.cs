using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// Flashes the window's taskbar button until the window comes to the front, for a request that waits on the user
/// while the window is in the background (macOS <c>requestUserAttention</c> bounces the Dock icon).
/// </summary>
internal static partial class TaskbarFlash
{
    private const uint FlashAll = 0x3;
    private const uint FlashUntilForeground = 0xC;

    public static void Start(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = handle,
            Flags = FlashAll | FlashUntilForeground,
        };
        FlashWindowEx(in info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(in FlashInfo info);
}
