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
/// in pixels).</para>
/// <para>UI Automation steps, which send no input, on the element with that automation id in any window of the
/// target's process (a dialog, a menu): <c>invoke:approval-1a2b3c4d-once</c> (presses a button, also one that takes
/// no focus), <c>set:profile-name=web-1</c> (a text box's or a password box's value; the log leaves the value out),
/// <c>focus:sidebar-search</c>,
/// <c>select:profile-kind-ssh</c> (a radio button or a list or combo box item), <c>expand:profile-group</c> /
/// <c>collapse:…</c> (a combo box or a submenu), <c>toggle:profile-open-after=off</c> (a check box).</para>
/// <para>Mouse steps, for what only the mouse reaches (context menus, dragging): <c>click:id</c>, <c>rclick:id</c>
/// (the element's centre), <c>drag:tab-2>tab-1@0.25</c> (from one element's centre to a point of another, at that
/// fraction of its height, 0.5 when left out), <c>wheel:tabbar-tabs=-3</c> (wheel notches over the element's centre,
/// negative towards the user), <c>dropfiles:terminal-view=C:\a.txt|C:\b</c> (drags those files onto the element
/// from its centre as Explorer does: an OLE drag and drop with a file list, started in this process and steered with
/// the mouse). An element is pressed only where it is shown: UI Automation must find it, or something
/// inside it, at that point; a clipped or covered element stops the run.</para>
/// <para>The main window is the one the taskbar would show: visible, owned by no other window and not a tool window.
/// A WPF popup, such as the tooltip of the button the pointer rests on, is an unowned window of the process too, and
/// <c>Process.MainWindowHandle</c> can return it; a dialog is owned by the main window.</para>
/// <para>SendInput goes to whatever window is in the foreground, so every key is sent only after checking that
/// the target window is the foreground window, and every mouse event only after checking that both the foreground
/// window and the window under the pointer belong to the target's process; the run stops at the first event that
/// would go elsewhere. Keys also stop while the target is disabled: a modal window of it is open, and the user could
/// not type into the target then. The target is brought to the front before the first key or mouse step; a run of
/// other steps leaves the foreground alone. Coordinates are physical pixels: the driver is per-monitor DPI aware, as
/// UI Automation's rectangles are.</para>
/// <para>Run it in the signed-in desktop session (<c>scripts/windows-vm.sh drive</c>).</para>
/// </remarks>
internal static unsafe partial class Program
{
    private static StreamWriter? _log;
    private static nint _target;
    private static int _gap = 40;
    private static bool _foregroundTaken;
    /// <summary><c>--exe</c>: only a process started from this file is the target (another copy of the app, such as
    /// an installed one, is left alone).</summary>
    private static string? _exe;

    public static int Main(string[] args)
    {
        var process = "zdmcpterm";
        var steps = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--process": process = args[++i]; break;
                case "--exe": _exe = args[++i]; break;
                case "--log": _log = new StreamWriter(args[++i], append: false, Encoding.UTF8) { AutoFlush = true }; break;
                default: steps.Add(args[i]); break;
            }
        }
        // UI Automation's rectangles, WindowFromPoint and SendInput then share physical pixels on a scaled display.
        SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
        try
        {
            _target = MainWindowOf(process);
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
        Log($"step {Masked(step)}");
        var colon = step.IndexOf(':');
        var (kind, value) = colon < 0 ? (step, "") : (step[..colon], step[(colon + 1)..]);
        if (kind is "text" or "keys" or "key" or "chord" or "hangul" or "click" or "rclick" or "drag" or "wheel" or "dropfiles" && !_foregroundTaken)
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
            case "set":
                var equals = value.IndexOf('=');
                if (equals < 0) throw new ArgumentException($"set needs id=text: {step}");
                SetValue(value[..equals], value[(equals + 1)..]);
                break;
            case "focus":
                Find(value).Element.SetFocus();
                Log($"focused {value}");
                break;
            case "select":
                Pattern<SelectionItemPattern>(value, SelectionItemPattern.Pattern).Select();
                Log($"selected {value}");
                break;
            case "expand":
                Pattern<ExpandCollapsePattern>(value, ExpandCollapsePattern.Pattern).Expand();
                Log($"expanded {value}");
                break;
            case "collapse":
                Pattern<ExpandCollapsePattern>(value, ExpandCollapsePattern.Pattern).Collapse();
                Log($"collapsed {value}");
                break;
            case "toggle":
                Toggle(value);
                break;
            case "click":
                Click(Centre(value), right: false);
                break;
            case "rclick":
                Click(Centre(value), right: true);
                break;
            case "wheel":
                Wheel(value);
                break;
            case "drag":
                Drag(value);
                break;
            case "dropfiles":
                DropFiles(value);
                break;
            default:
                throw new ArgumentException($"unknown step {step}");
        }
    }

    /// <summary>
    /// The element <paramref name="automationId"/> of the target's process, waiting up to 5 seconds for it to appear.
    /// A dialog and a menu are windows of their own, so every top-level window of the process is searched.
    /// </summary>
    private static (AutomationElement Element, AutomationElement Window) Find(string automationId)
    {
        GetWindowThreadProcessId(_target, out var processId);
        var ofProcess = new PropertyCondition(AutomationElement.ProcessIdProperty, (int)processId);
        var withId = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, ofProcess))
            {
                if (window.FindFirst(TreeScope.Descendants, withId) is { } element) return (element, window);
            }
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException($"no element {automationId}");
            Thread.Sleep(200);
        }
    }

    private static T Pattern<T>(string automationId, AutomationPattern which) where T : BasePattern
    {
        var (element, _) = Find(automationId);
        if (!element.TryGetCurrentPattern(which, out var pattern))
        {
            throw new InvalidOperationException($"{automationId} has no {which.ProgrammaticName}");
        }
        return (T)pattern;
    }

    /// <summary>A step as the log shows it: what <c>set:</c> puts in a field is left out, since it can be a secret
    /// (a special key's value).</summary>
    private static string Masked(string step)
    {
        if (!step.StartsWith("set:", StringComparison.Ordinal)) return step;
        var equals = step.IndexOf('=');
        return equals < 0 ? step : step[..(equals + 1)] + "…";
    }

    /// <summary>Presses the button <paramref name="automationId"/> with UI Automation's Invoke. No input is sent.</summary>
    private static void Invoke(string automationId)
    {
        Pattern<InvokePattern>(automationId, InvokePattern.Pattern).Invoke();
        Log($"invoked {automationId}");
    }

    private static void SetValue(string automationId, string text)
    {
        Pattern<ValuePattern>(automationId, ValuePattern.Pattern).SetValue(text);
        Log($"set {automationId}");
    }

    /// <summary><c>id</c> toggles once; <c>id=on</c> / <c>id=off</c> toggles until the check box is in that state.</summary>
    private static void Toggle(string value)
    {
        var equals = value.IndexOf('=');
        var automationId = equals < 0 ? value : value[..equals];
        var toggle = Pattern<TogglePattern>(automationId, TogglePattern.Pattern);
        if (equals < 0)
        {
            toggle.Toggle();
        }
        else
        {
            var wanted = value[(equals + 1)..] == "on" ? ToggleState.On : ToggleState.Off;
            for (var i = 0; i < 3 && toggle.Current.ToggleState != wanted; i++) toggle.Toggle();
            if (toggle.Current.ToggleState != wanted) throw new InvalidOperationException($"{automationId} stays {toggle.Current.ToggleState}");
        }
        Log($"toggled {automationId}: {toggle.Current.ToggleState}");
    }

    /// <summary>A point of the element, in physical screen pixels: its centre, or <paramref name="heightFraction"/> of
    /// the way down.</summary>
    private static (int X, int Y) Centre(string automationId, double heightFraction = 0.5)
    {
        var (element, _) = Find(automationId);
        var bounds = element.Current.BoundingRectangle;
        if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) throw new InvalidOperationException($"{automationId} is not on screen");
        var point = ((int)(bounds.X + bounds.Width / 2), (int)(bounds.Y + bounds.Height * heightFraction));
        // UI Automation gives an element's whole bounds also where a scroller clips it or another element covers it:
        // the mouse goes only where the element itself is hit.
        if (!IsHitAt(element, point)) throw new InvalidOperationException($"{automationId} is clipped or covered at {point.Item1},{point.Item2}");
        return point;
    }

    private static bool IsHitAt(AutomationElement element, (int X, int Y) point)
    {
        var walker = TreeWalker.RawViewWalker;
        for (var node = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y)); node is not null; node = walker.GetParent(node))
        {
            if (Automation.Compare(node, element)) return true;
        }
        return false;
    }

    private static void Click((int X, int Y) point, bool right)
    {
        Mouse(point, MouseEventFMove);
        Mouse(point, right ? MouseEventFRightDown : MouseEventFLeftDown);
        Mouse(point, right ? MouseEventFRightUp : MouseEventFLeftUp);
        Thread.Sleep(_gap * 3);
        Log($"{(right ? "right-" : "")}clicked at {point.X},{point.Y}");
    }

    /// <summary><c>from>to</c> or <c>from>to@fraction</c>: presses on one element, moves in steps (WPF starts a drag
    /// only after the pointer moves a few pixels while pressed) and lets go over the other.</summary>
    private static void Drag(string value)
    {
        var arrow = value.IndexOf('>');
        if (arrow < 0) throw new ArgumentException($"drag needs from>to: {value}");
        var to = value[(arrow + 1)..];
        var fraction = 0.5;
        var at = to.IndexOf('@');
        if (at >= 0)
        {
            fraction = double.Parse(to[(at + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            to = to[..at];
        }
        var start = Centre(value[..arrow]);
        var end = Centre(to, fraction);
        Mouse(start, MouseEventFMove);
        Mouse(start, MouseEventFLeftDown);
        Thread.Sleep(100);
        const int Steps = 12;
        for (var i = 1; i <= Steps; i++)
        {
            Mouse((start.X + (end.X - start.X) * i / Steps, start.Y + (end.Y - start.Y) * i / Steps), MouseEventFMove);
            Thread.Sleep(40);
        }
        Thread.Sleep(150);
        Mouse(end, MouseEventFLeftUp);
        Thread.Sleep(_gap * 3);
        Log($"dragged {start.X},{start.Y} to {end.X},{end.Y}");
    }

    /// <summary>
    /// <c>id=path|path</c>: an OLE drag of the files (the file list Explorer offers) from a thread of this process onto
    /// the element, as from Explorer. No button is pressed: a press on the target's window would not let this
    /// process's drag take the mouse. The pointer is moved over the element (checked as every mouse event), and the
    /// drag source drops after a few rounds of its loop, where it would see the button let go; it cancels instead when
    /// the pointer is not over the target.
    /// </summary>
    private static void DropFiles(string value)
    {
        var equals = value.IndexOf('=');
        if (equals < 0) throw new ArgumentException($"dropfiles needs id=path|path: {value}");
        var id = value[..equals];
        var paths = value[(equals + 1)..].Split('|', StringSplitOptions.RemoveEmptyEntries);
        var start = Centre(id);
        Mouse(start, MouseEventFMove);
        Exception? failure = null;
        var effect = System.Windows.DragDropEffects.None;
        var rounds = 0;
        var moved = new ManualResetEventSlim();
        uint dragThread = 0;
        var mover = new Thread(() =>
        {
            try
            {
                // DoDragDrop has started by now. Without a press its loop gets no mouse messages, so each move is
                // also posted to the drag's thread, which wakes the loop: it then finds the target under the
                // pointer and asks the source whether to go on.
                Thread.Sleep(300);
                for (var i = 1; i <= 8; i++)
                {
                    Mouse((start.X + i * 2, start.Y + i), MouseEventFMove);
                    WakeDrag(dragThread);
                    Thread.Sleep(60);
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                moved.Set();
                for (var i = 0; i < 5; i++)
                {
                    WakeDrag(dragThread);
                    Thread.Sleep(60);
                }
            }
        });
        var dragger = new Thread(() =>
        {
            var source = new System.Windows.Controls.Border();
            System.Windows.DragDrop.AddQueryContinueDragHandler(source, (_, e) =>
            {
                rounds++;
                // Drops only over the target: anything else under the pointer (the desktop) would take the files.
                e.Action = !moved.IsSet ? System.Windows.DragAction.Continue
                    : failure is null && PointerOverTarget() ? System.Windows.DragAction.Drop
                    : System.Windows.DragAction.Cancel;
                e.Handled = true;
            });
            var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, paths);
            dragThread = GetCurrentThreadId();
            mover.Start();
            try
            {
                effect = System.Windows.DragDrop.DoDragDrop(source, data, System.Windows.DragDropEffects.Copy);
            }
            catch (Exception e)
            {
                failure ??= e;
            }
        });
        dragger.SetApartmentState(ApartmentState.STA);
        dragger.IsBackground = true;
        dragger.Start();
        if (!dragger.Join(TimeSpan.FromSeconds(15))) throw new InvalidOperationException($"the drag did not end ({rounds} rounds)");
        mover.Join();
        if (failure is not null) throw failure;
        Thread.Sleep(_gap * 3);
        Log($"dropped {paths.Length} files on {id} after {rounds} rounds: {effect}");
        if (effect != System.Windows.DragDropEffects.Copy) throw new InvalidOperationException($"the drop was not taken: {effect}");
    }

    /// <summary>
    /// Posts a mouse move to the drag's thread: to its message-only windows (OLE's drag window, which
    /// EnumThreadWindows does not list) and to its queue. The loop takes the pointer from the message, so the move
    /// carries where the pointer is; with 0,0 the drop lands at the screen's top left, on the desktop.
    /// </summary>
    private static void WakeDrag(uint thread)
    {
        if (thread == 0) return;
        GetCursorPos(out var at);
        var position = (at.X & 0xFFFF) | ((at.Y & 0xFFFF) << 16);
        for (nint hwnd = 0; (hwnd = FindWindowExW(HwndMessage, hwnd, null, null)) != 0;)
        {
            if (GetWindowThreadProcessId(hwnd, out _) == thread) PostMessageW(hwnd, WmMouseMove, 0, position);
        }
        PostThreadMessageW(thread, WmMouseMove, 0, position);
    }

    /// <summary>Whether the window under the pointer belongs to the target's process.</summary>
    private static bool PointerOverTarget()
    {
        GetWindowThreadProcessId(_target, out var processId);
        GetCursorPos(out var at);
        GetWindowThreadProcessId(GetAncestor(WindowFromPoint(at), GaRoot), out var underProcess);
        return underProcess == processId;
    }

    private const uint WmMouseMove = 0x0200;

    private const nint HwndMessage = -3;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint thread, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    /// <summary><c>id=notches</c>: turns the wheel over the element's centre, negative towards the user.</summary>
    private static void Wheel(string value)
    {
        var equals = value.IndexOf('=');
        if (equals < 0) throw new ArgumentException($"wheel needs id=notches: {value}");
        var notches = int.Parse(value[(equals + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var point = Centre(value[..equals]);
        Mouse(point, MouseEventFMove);
        Mouse(point, MouseEventFWheel, unchecked((uint)(notches * WheelDelta)));
        Thread.Sleep(_gap * 3);
        Log($"wheel {notches} at {point.X},{point.Y}");
    }

    /// <summary>One mouse event at a physical screen point, sent only while the foreground window and the window under
    /// the point both belong to the target's process.</summary>
    private static void Mouse((int X, int Y) point, uint flags, uint data = 0)
    {
        GetWindowThreadProcessId(_target, out var processId);
        var foreground = GetForegroundWindow();
        GetWindowThreadProcessId(GetAncestor(foreground, GaRoot), out var foregroundProcess);
        if (foregroundProcess != processId) throw new InvalidOperationException($"foreground is {Describe(foreground)}, not the target's");
        var under = WindowFromPoint(new Point { X = point.X, Y = point.Y });
        GetWindowThreadProcessId(GetAncestor(under, GaRoot), out var underProcess);
        if (underProcess != processId) throw new InvalidOperationException($"{point.X},{point.Y} is over {Describe(under)}, not the target's");

        // Absolute coordinates run 0..65535 over the virtual screen.
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen) - 1);
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen) - 1);
        var input = new Input
        {
            Type = InputMouse,
            Mouse = new MouseInput
            {
                X = (int)Math.Round((point.X - left) * 65535.0 / width),
                Y = (int)Math.Round((point.Y - top) * 65535.0 / height),
                MouseData = data,
                Flags = flags | MouseEventFAbsolute | MouseEventFVirtualDesk,
            },
        };
        if (SendInput(1, &input, sizeof(Input)) != 1) throw new InvalidOperationException($"SendInput failed for mouse 0x{flags:x}");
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
        "=" or "plus" => 0xBB,
        "-" or "minus" => 0xBD,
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
        if (!IsWindowEnabled(_target)) throw new InvalidOperationException("the target is disabled: a modal window of it is open");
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

    /// <summary>The first window from the top that is the process's main window (see the class's remarks), or 0.</summary>
    private static nint MainWindowOf(string process)
    {
        var ids = Process.GetProcessesByName(process)
            .Where(p => _exe is null || string.Equals(PathOf(p), Path.GetFullPath(_exe), StringComparison.OrdinalIgnoreCase))
            .Select(p => (uint)p.Id)
            .ToHashSet();
        for (var hwnd = FindWindowExW(0, 0, null, null); hwnd != 0; hwnd = FindWindowExW(0, hwnd, null, null))
        {
            GetWindowThreadProcessId(hwnd, out var processId);
            if (!ids.Contains(processId) || !IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != 0) continue;
            if ((GetWindowLongPtrW(hwnd, GwlExStyle) & WsExToolWindow) != 0) continue;
            return hwnd;
        }
        return 0;
    }

    private static string? PathOf(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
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
        lock (typeof(Program))
        {
            var text = $"{DateTime.Now:HH:mm:ss.fff} {line}";
            Console.WriteLine(text);
            _log?.WriteLine(text);
        }
    }

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventFMove = 0x1;
    private const uint MouseEventFLeftDown = 0x2;
    private const uint MouseEventFLeftUp = 0x4;
    private const uint MouseEventFRightDown = 0x8;
    private const uint MouseEventFRightUp = 0x10;
    private const uint MouseEventFWheel = 0x800;
    private const int WheelDelta = 120;
    private const uint MouseEventFVirtualDesk = 0x4000;
    private const uint MouseEventFAbsolute = 0x8000;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint GaRoot = 2;
    private const nint DpiAwarenessContextPerMonitorAwareV2 = -4;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    /// <summary>INPUT on 64-bit Windows: the union starts at 8 and is as large as MOUSEINPUT (32 bytes).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyboardInput Keyboard;
        [FieldOffset(8)] public MouseInput Mouse;
    }

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(Point point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint context);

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

    private const uint GwOwner = 4;
    private const int GwlExStyle = -20;
    private const nint WsExToolWindow = 0x80;

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint childAfter, string? className, string? windowName);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hwnd, uint command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowEnabled(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint hwnd, int index);

    [LibraryImport("user32.dll")]
    private static partial nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
