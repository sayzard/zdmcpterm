using System.Windows.Threading;

namespace ZDMCPTerm.Tools.ImeProbe;

/// <summary>
/// Types the IME scenarios with SendInput, as a keyboard would, so the keys pass through the Korean IME.
/// </summary>
/// <remarks>
/// SendInput goes to whatever window is in the foreground, so every key is preceded by a check that the
/// foreground window is the probe; the run stops at the first key that would go elsewhere. Results are
/// synthetic input and do not replace typing on a real keyboard.
/// </remarks>
internal sealed class InputDriver(ProbeLog log, ProbeSurface surface, Dispatcher dispatcher)
{
    private const int KeyGapMs = 40;
    private const int FastGapMs = 2;

    private sealed class ForegroundLostException(string message) : Exception(message);

    private static readonly (string Name, string Description, Action<InputDriver> Steps)[] Scenarios =
    [
        ("S1", "한 (composing) then Ctrl+C", d => { d.Hangul(true); d.Type("gks"); d.Chord(Native.VK_CONTROL, 'C'); }),
        ("S2", "한 (composing) then Esc", d => { d.Hangul(true); d.Type("gks"); d.Press(Native.VK_ESCAPE); }),
        ("S3", "fast 한글 입력 then Enter (2 ms between keys)", d => { d.Hangul(true); d.Type("gksrmf dlqfur", FastGapMs); d.Press(Native.VK_RETURN); }),
        ("S3b", "한글 입력 then Enter (80 ms between keys, a steady typist)", d => { d.Hangul(true); d.Type("gksrmf dlqfur", 80); d.Press(Native.VK_RETURN); }),
        ("S3c", "한글 입력 then Enter (25 ms between keys, a fast typist)", d => { d.Hangul(true); d.Type("gksrmf dlqfur", 25); d.Press(Native.VK_RETURN); }),
        ("S4", "한 (composing), Hangul key, then Ctrl+L at once", d => { d.Hangul(true); d.Type("gks"); d.Press(Native.VK_HANGUL, 0); d.Chord(Native.VK_CONTROL, 'L'); }),
        ("S5", "한 (composing) then Enter", d => { d.Hangul(true); d.Type("gks"); d.Press(Native.VK_RETURN); }),
        ("S6", "한 then Backspace x4 inside the composition", d => { d.Hangul(true); d.Type("gks"); for (var i = 0; i < 4; i++) d.Press(Native.VK_BACK); }),
        ("S7", "한 (composing) then Left arrow", d => { d.Hangul(true); d.Type("gks"); d.Press(Native.VK_LEFT); }),
        ("S8", "English mode: ls, Enter, Ctrl+C (baseline)", d => { d.Hangul(false); d.Type("ls"); d.Press(Native.VK_RETURN); d.Chord(Native.VK_CONTROL, 'C'); }),
    ];

    public void Run()
    {
        try
        {
            Thread.Sleep(1500);
            var hwnd = dispatcher.Invoke(() => surface.Hwnd);
            var foreground = Native.GetForegroundWindow();
            log.Write("drv", $"foreground {Describe(foreground)}, probe 0x{hwnd:x}");
            if (foreground != hwnd) TakeForeground(hwnd, foreground);

            foreach (var (name, description, steps) in Scenarios)
            {
                log.Write("drv", $"=== {name}: {description}");
                steps(this);
                Thread.Sleep(600);
                log.Write("drv", $"=== {name} end");
            }
            Hangul(false);
            log.Write("drv", "done");
        }
        catch (ForegroundLostException error)
        {
            log.Write("drv", $"STOPPED: {error.Message}");
        }
        catch (Exception error)
        {
            log.Write("drv", $"FAILED: {error}");
        }
    }

    /// <summary>
    /// A window started by a scheduled task may not take the foreground (foreground lock). Try without
    /// sending any input to the window that has it: share its input state, then ask the shell to switch.
    /// </summary>
    private void TakeForeground(nint hwnd, nint foreground)
    {
        var attached = dispatcher.Invoke(() =>
        {
            var foregroundThread = Native.GetWindowThreadProcessId(foreground, out _);
            var uiThread = Native.GetCurrentThreadId();
            var ok = Native.AttachThreadInput(foregroundThread, uiThread, true);
            Native.SetForegroundWindow(hwnd);
            Native.BringWindowToTop(hwnd);
            if (ok) Native.AttachThreadInput(foregroundThread, uiThread, false);
            return ok;
        });
        Thread.Sleep(300);
        log.Write("drv", $"AttachThreadInput {attached}; foreground now {Describe(Native.GetForegroundWindow())}");
        if (Native.GetForegroundWindow() == hwnd) return;

        dispatcher.Invoke(() => Native.SwitchToThisWindow(hwnd, true));
        Thread.Sleep(500);
        log.Write("drv", $"SwitchToThisWindow; foreground now {Describe(Native.GetForegroundWindow())}");
        if (Native.GetForegroundWindow() == hwnd) return;

        // Last resort: a process that sent the last input may take the foreground. The Alt tap goes to the
        // current foreground window, so only when nobody can see it (a hidden window such as a background
        // app's console); a visible window may belong to whatever the user is doing.
        foreground = Native.GetForegroundWindow();
        if (Native.IsWindowVisible(foreground))
        {
            log.Write("drv", "the foreground window is visible; not sending it an Alt tap");
            return;
        }
        Native.SendKey(Native.VK_MENU, up: false);
        Native.SendKey(Native.VK_MENU, up: true);
        var set = dispatcher.Invoke(() => Native.SetForegroundWindow(hwnd));
        Thread.Sleep(300);
        log.Write("drv", $"Alt tap to hidden {Describe(foreground)}, SetForegroundWindow -> {set}; foreground now {Describe(Native.GetForegroundWindow())}");
    }

    private static string Describe(nint hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var processId);
        string name;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            name = process.ProcessName;
        }
        catch (Exception)
        {
            name = "?";
        }
        return $"0x{hwnd:x} ({Native.ClassName(hwnd)}, {name})";
    }

    private void Hangul(bool on)
    {
        var mode = dispatcher.Invoke(surface.IsHangulMode);
        log.Write("drv", $"hangul mode {mode?.ToString() ?? "unknown"}, want {on}");
        if (mode == on) return;
        Press(Native.VK_HANGUL);
        Thread.Sleep(200);
        mode = dispatcher.Invoke(surface.IsHangulMode);
        log.Write("drv", $"hangul mode now {mode?.ToString() ?? "unknown"}");
    }

    private void Type(string keys, int gapMs = KeyGapMs)
    {
        foreach (var key in keys)
        {
            Press(key == ' ' ? Native.VK_SPACE : char.ToUpperInvariant(key), gapMs);
        }
    }

    private void Press(ushort vk, int gapMs = KeyGapMs)
    {
        Send(vk, up: false);
        Send(vk, up: true);
        if (gapMs > 0) Thread.Sleep(gapMs);
    }

    private void Chord(ushort modifier, char key)
    {
        Send(modifier, up: false);
        Send(key, up: false);
        Send(key, up: true);
        Send(modifier, up: true);
        Thread.Sleep(KeyGapMs);
    }

    private void Send(ushort vk, bool up)
    {
        var hwnd = dispatcher.Invoke(() => surface.Hwnd);
        var foreground = Native.GetForegroundWindow();
        if (foreground != hwnd) throw new ForegroundLostException($"foreground is 0x{foreground:x}, not the probe 0x{hwnd:x}");
        log.Write("drv", $"key 0x{vk:x2} {(up ? "up" : "down")}");
        if (!Native.SendKey(vk, up)) throw new InvalidOperationException($"SendInput failed for 0x{vk:x2}");
    }
}
