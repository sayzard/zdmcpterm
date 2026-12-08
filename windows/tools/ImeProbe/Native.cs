using System.Runtime.InteropServices;

namespace ZDMCPTerm.Tools.ImeProbe;

/// <summary>IMM32, TSF and SendInput declarations. The IMM32 pattern follows AvalonEdit's ImeSupport (MIT).</summary>
internal static unsafe partial class Native
{
    public const int WM_INPUTLANGCHANGE = 0x0051;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_CHAR = 0x0102;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSCHAR = 0x0106;
    public const int WM_IME_STARTCOMPOSITION = 0x010D;
    public const int WM_IME_ENDCOMPOSITION = 0x010E;
    public const int WM_IME_COMPOSITION = 0x010F;
    public const int WM_IME_SETCONTEXT = 0x0281;
    public const int WM_IME_NOTIFY = 0x0282;
    public const int WM_IME_CHAR = 0x0286;
    public const int WM_IME_KEYDOWN = 0x0290;

    public const int GCS_COMPSTR = 0x0008;
    public const int GCS_RESULTSTR = 0x0800;
    public const uint IME_CMODE_NATIVE = 0x0001;
    public const int CFS_POINT = 0x0002;
    public const int NI_COMPOSITIONSTR = 0x0015;
    public const int CPS_COMPLETE = 0x0001;
    public const int CPS_CANCEL = 0x0004;

    public const ushort VK_BACK = 0x08;
    public const ushort VK_RETURN = 0x0D;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_MENU = 0x12;
    public const ushort VK_HANGUL = 0x15;
    public const ushort VK_ESCAPE = 0x1B;
    public const ushort VK_SPACE = 0x20;
    public const ushort VK_LEFT = 0x25;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MAPVK_VK_TO_VSC = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CompositionForm
    {
        public int Style;
        public Point CurrentPos;
        public Rect Area;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    /// <summary>INPUT on 64-bit Windows: the union starts at 8 and is as large as MOUSEINPUT (32 bytes).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }

    [LibraryImport("imm32.dll")]
    public static partial nint ImmGetContext(nint hwnd);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ImmReleaseContext(nint hwnd, nint context);

    [LibraryImport("imm32.dll")]
    public static partial nint ImmGetDefaultIMEWnd(nint hwnd);

    [LibraryImport("imm32.dll")]
    public static partial nint ImmAssociateContext(nint hwnd, nint context);

    [LibraryImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
    public static partial int ImmGetCompositionString(nint context, int index, void* buffer, int length);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ImmGetConversionStatus(nint context, out uint conversion, out uint sentence);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ImmSetCompositionWindow(nint context, ref CompositionForm form);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ImmNotifyIME(nint context, int action, int index, int value);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AttachThreadInput(uint attach, uint attachTo, [MarshalAs(UnmanagedType.Bool)] bool doAttach);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool BringWindowToTop(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial void SwitchToThisWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool altTab);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static partial int GetClassName(nint hwnd, char* buffer, int length);

    public static string ClassName(nint hwnd)
    {
        var buffer = stackalloc char[256];
        var length = GetClassName(hwnd, buffer, 256);
        return length > 0 ? new string(buffer, 0, length) : "?";
    }

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint code, uint mapType);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint count, Input* inputs, int size);

    [DllImport("msctf.dll")]
    private static extern int TF_CreateThreadMgr(out ITfThreadMgr threadMgr);

    public static ITfThreadMgr? CreateThreadManager()
    {
        try
        {
            return TF_CreateThreadMgr(out var manager) == 0 ? manager : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? GetCompositionString(nint context, int index)
    {
        var bytes = ImmGetCompositionString(context, index, null, 0);
        if (bytes < 0) return null;
        if (bytes == 0) return string.Empty;
        var buffer = new char[bytes / 2];
        fixed (char* p = buffer)
        {
            ImmGetCompositionString(context, index, p, bytes);
        }
        return new string(buffer);
    }

    /// <summary>Presses (or releases) one key as the keyboard would, so it goes through the IME.</summary>
    public static bool SendKey(ushort vk, bool up)
    {
        var flags = up ? KEYEVENTF_KEYUP : 0;
        if (vk is VK_LEFT) flags |= KEYEVENTF_EXTENDEDKEY;
        var input = new Input
        {
            Type = INPUT_KEYBOARD,
            Keyboard = new KeyboardInput { Vk = vk, Scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC), Flags = flags },
        };
        return SendInput(1, &input, sizeof(Input)) == 1;
    }
}

[ComImport]
[Guid("aa80e801-2021-11d2-93e0-0060b067b86e")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ITfThreadMgr
{
    void Activate(out int clientId);
    void Deactivate();
    void CreateDocumentMgr(out nint documentManager);
    void EnumDocumentMgrs(out nint enumerator);
    void GetFocus(out nint documentManager);
    void SetFocus(nint documentManager);
    void AssociateFocus(nint hwnd, nint newDocumentManager, out nint previousDocumentManager);
    void IsThreadFocus([MarshalAs(UnmanagedType.Bool)] out bool isFocus);
    void GetFunctionProvider(ref Guid classId, out nint provider);
    void EnumFunctionProviders(out nint enumerator);
    void GetGlobalCompartment(out nint compartmentManager);
}
