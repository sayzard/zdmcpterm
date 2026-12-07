using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace ZDMCPTerm.Tools.KeyDriver;

/// <summary>
/// Types a list of steps into the main window of a running process (zdmcpterm by default) with SendInput.
/// </summary>
/// <remarks>
/// <para>Steps: <c>text:echo hi</c> (ASCII through the keyboard layout), <c>keys:gks</c> (letter keys, which the
/// Korean IME composes in Hangul mode), <c>key:Enter</c>, <c>chord:Ctrl+C</c>, <c>hangul:on</c> / <c>hangul:off</c>,
/// <c>gap:25</c> (milliseconds between keys), <c>wait:500</c>, <c>size:1000x700</c> (the target window's outer size
/// in pixels), <c>invoke:approval-1a2b3c4d-once</c> (presses the button with that automation id in any window of the
/// target's process, such as a dialog, with UI Automation; for buttons that take no focus).</para>
/// <para>SendInput goes to whatever window is in the foreground, so every key is sent only after checking that
/// the target window is the foreground window; the run stops at the first key that would go elsewhere. The target
/// is brought to the front before the first key; a run of other steps leaves the foreground alone.</para>
/// <para>Run it in the signed-in desktop session (<c>scripts/windows-vm.sh drive</c>).</para>
/// </remarks>
internal static unsafe partial class Program
{
    private static StreamWriter? _log;
    private static nint _target;
    private static int _gap = 40;
    private static bool _foregroundTaken;

    public static int Main(string[] args)
    {
        var process = "zdmcpterm";
        var steps = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--process": process = args[++i]; break;
                case "--log": _log = new StreamWriter(args[++i], append: false, Encoding.UTF8) { AutoFlush = true }; break;
                default: steps.Add(args[i]); break;
            }
        }
        try
        {
            _target = Process.GetProcessesByName(process).Select(p => p.MainWindowHandle).FirstOrDefault(h => h != 0);
            if (_target == 0) throw new InvalidOperationException($"no window of process {process}");
            Log($"target 0x{_target:x}; foreground {Describe(GetForegroundWindow())}");
            foreach (var step in steps) Run(step);
            Log("done");
            return 0;
        }
        catch (Exception error)
        {
            Log($"STOPPED: {error.Message}");
            return 1;
        }
        finally
        {
            _log?.Dispose();
        }
    }

    private static void Run(string step)
    {
        Log($"step {step}");
        var colon = step.IndexOf(':');
        var (kind, value) = colon < 0 ? (step, "") : (step[..colon], step[(colon + 1)..]);
        if (kind is "text" or "keys" or "key" or "chord" or "hangul" && !_foregroundTaken)
        {
            TakeForeground();
            _foregroundTaken = true;
        }
        switch (kind)
        {
            case "text":
                foreach (var c in value) TypeChar(c);
                break;
            case "keys":
                foreach (var c in value) Press(c == ' ' ? (ushort)0x20 : char.ToUpperInvariant(c));
                break;
            case "key":
                Press(NamedKey(value));
                break;
            case "chord":
                var parts = value.Split('+');
                var modifiers = parts[..^1].Select(NamedKey).ToArray();
                var key = NamedKey(parts[^1]);
                foreach (var modifier in modifiers) Send(modifier, up: false);
                Send(key, up: false);
                Send(key, up: true);
                foreach (var modifier in modifiers.Reverse()) Send(modifier, up: true);
                Thread.Sleep(_gap);
                break;
            case "hangul":
                SetHangul(value == "on");
                break;
            case "gap":
                _gap = int.Parse(value);
                break;
            case "wait":
                Thread.Sleep(int.Parse(value));
                break;
            case "size":
                var size = value.Split('x');
                if (!SetWindowPos(_target, 0, 0, 0, int.Parse(size[0]), int.Parse(size[1]), SwpNoMove | SwpNoZOrder | SwpNoActivate))
                {
                    throw new InvalidOperationException($"SetWindowPos failed: {Marshal.GetLastPInvokeError()}");
                }
                break;
            case "invoke":
                Invoke(value);
                break;
            default:
                throw new ArgumentException($"unknown step {step}");
        }
    }

    /// <summary>
    /// Presses the button <paramref name="automationId"/> of the target's process with UI Automation's Invoke, waiting
    /// up to 5 seconds for it to appear. No input is sent. A dialog is a window of its own, so every top-level window
    /// of the process is searched.
    /// </summary>
    private static void Invoke(string automationId)
    {
        GetWindowThreadProcessId(_target, out var processId);
        var ofProcess = new PropertyCondition(AutomationElement.ProcessIdProperty, (int)processId);
        var withId = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, ofProcess))
            {
                if (window.FindFirst(TreeScope.Descendants, withId) is not { } element) continue;
                if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                {
                    throw new InvalidOperationException($"{automationId} cannot be invoked");
                }
                ((InvokePattern)pattern).Invoke();
                Log($"invoked {automationId} in \"{window.Current.Name}\"");
                return;
            }
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException($"no element {automationId}");
            Thread.Sleep(200);
        }
    }

    private static ushort NamedKey(string name) => name.ToLowerInvariant() switch
    {
        "ctrl" or "control" => 0x11,
        "shift" => 0x10,
        "alt" => 0x12,
        "enter" or "return" => 0x0D,
        "esc" or "escape" => 0x1B,
        "back" or "backspace" => 0x08,
        "tab" => 0x09,
        "space" => 0x20,
        "left" => 0x25,
        "up" => 0x26,
        "right" => 0x27,
        "down" => 0x28,
        "home" => 0x24,
        "end" => 0x23,
        "pageup" => 0x21,
        "pagedown" => 0x22,
        "insert" => 0x2D,
        "delete" => 0x2E,
        "hangul" => 0x15,
        "[" => 0xDB,
        "]" => 0xDD,
        "," or "comma" => 0xBC,
        var f when f.Length >= 2 && f[0] == 'f' && int.TryParse(f[1..], out var n) => (ushort)(0x70 + n - 1),
        var single when single.Length == 1 => char.ToUpperInvariant(single[0]),
        _ => throw new ArgumentException($"unknown key {name}"),
    };

    private static void TypeChar(char c)
    {
        var scan = VkKeyScanW(c);
        if (scan == -1) throw new ArgumentException($"no key types {c}");
        var vk = (ushort)(scan & 0xFF);
        var shift = (scan & 0x100) != 0;
        if (shift) Send(0x10, up: false);
        Send(vk, up: false);
        Send(vk, up: true);
        if (shift) Send(0x10, up: true);
        Thread.Sleep(_gap);
    }

    private static void Press(ushort vk)
    {
        Send(vk, up: false);
        Send(vk, up: true);
        Thread.Sleep(_gap);
    }

    private static void Send(ushort vk, bool up)
    {
        var foreground = GetForegroundWindow();
        if (foreground != _target) throw new InvalidOperationException($"foreground is {Describe(foreground)}, not the target");
        var flags = up ? KeyEventFKeyUp : 0u;
        if (vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E) flags |= KeyEventFExtendedKey;
        var input = new Input
        {
            Type = InputKeyboard,
            Keyboard = new KeyboardInput { Vk = vk, Scan = (ushort)MapVirtualKeyW(vk, 0), Flags = flags },
        };
        if (SendInput(1, &input, sizeof(Input)) != 1) throw new InvalidOperationException($"SendInput failed for 0x{vk:x2}");
    }

    /// <summary>Reads the IME's mode for the target window and presses the Hangul key when it differs.</summary>
    private static void SetHangul(bool on)
    {
        var mode = IsHangul();
        Log($"hangul mode {mode}, want {on}");
        if (mode == on) return;
        Press(0x15);
        Thread.Sleep(200);
        Log($"hangul mode now {IsHangul()}");
    }

    private static bool IsHangul()
    {
        var imeWindow = ImmGetDefaultIMEWnd(_target);
        if (imeWindow == 0) return false;
        var open = SendMessageW(imeWindow, WmImeControl, ImcGetOpenStatus, 0) != 0;
        var conversion = SendMessageW(imeWindow, WmImeControl, ImcGetConversionMode, 0);
        return open && (conversion & ImeCmodeNative) != 0;
    }

    /// <summary>
    /// A window started by a scheduled task may not be in the foreground. Share the foreground thread's input
    /// state and switch; send nothing to the window that has the foreground unless no one can see it.
    /// </summary>
    private static void TakeForeground()
    {
        if (GetForegroundWindow() == _target) return;
        var foreground = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var self = GetCurrentThreadId();
        var attached = AttachThreadInput(self, foregroundThread, true);
        SetForegroundWindow(_target);
        BringWindowToTop(_target);
        if (attached) AttachThreadInput(self, foregroundThread, false);
        Thread.Sleep(300);
        Log($"AttachThreadInput {attached}; foreground now {Describe(GetForegroundWindow())}");
        if (GetForegroundWindow() == _target) return;

        SwitchToThisWindow(_target, true);
        Thread.Sleep(500);
        Log($"SwitchToThisWindow; foreground now {Describe(GetForegroundWindow())}");
        if (GetForegroundWindow() == _target) return;

        foreground = GetForegroundWindow();
        if (IsWindowVisible(foreground)) throw new InvalidOperationException("the foreground window is visible; not sending it an Alt tap");
        var alt = new Input { Type = InputKeyboard, Keyboard = new KeyboardInput { Vk = 0x12 } };
        SendInput(1, &alt, sizeof(Input));
        alt.Keyboard.Flags = KeyEventFKeyUp;
        SendInput(1, &alt, sizeof(Input));
        SetForegroundWindow(_target);
        Thread.Sleep(300);
        Log($"Alt tap to hidden {Describe(foreground)}; foreground now {Describe(GetForegroundWindow())}");
    }

    private static string Describe(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var processId);
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return $"0x{hwnd:x} ({process.ProcessName})";
        }
        catch (Exception)
        {
            return $"0x{hwnd:x}";
        }
    }

    private static void Log(string line)
    {
        var text = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        Console.WriteLine(text);
        _log?.WriteLine(text);
    }

    private const uint InputKeyboard = 1;
    private const uint KeyEventFExtendedKey = 0x1;
    private const uint KeyEventFKeyUp = 0x2;
    private const uint WmImeControl = 0x283;
    private const uint SwpNoMove = 0x2;
    private const uint SwpNoZOrder = 0x4;
    private const uint SwpNoActivate = 0x10;
    private const nint ImcGetConversionMode = 0x1;
    private const nint ImcGetOpenStatus = 0x5;
    private const nint ImeCmodeNative = 0x1;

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

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint count, Input* inputs, int size);

    [LibraryImport("user32.dll")]
    private static partial uint MapVirtualKeyW(uint code, uint mapType);

    [LibraryImport("user32.dll")]
    private static partial short VkKeyScanW(ushort c);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial void SwitchToThisWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool altTab);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint attach, uint attachTo, [MarshalAs(UnmanagedType.Bool)] bool doAttach);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [LibraryImport("imm32.dll")]
    private static partial nint ImmGetDefaultIMEWnd(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
