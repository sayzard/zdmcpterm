using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ZDMCPTerm.Tools.ImeProbe;

public enum ImeMode
{
    /// <summary>WPF's default: its TSF layer delivers composition through TextCompositionManager.</summary>
    Wpf,

    /// <summary>WPF's input method suspended and an IMM32 context associated with the window (AvalonEdit).</summary>
    Imm32,

    /// <summary>A small TextBox over the surface has the focus and receives the IME.</summary>
    TextBox,

    /// <summary>Like <see cref="TextBox"/>, and committed text is cleared as a terminal would after sending it.</summary>
    TextBoxClear,
}

/// <summary>
/// A focusable, custom-drawn element like the terminal surface will be. It handles nothing (every event is
/// left unhandled) and logs what reaches it: WPF key and text events, and the window's Win32 messages.
/// </summary>
internal sealed class ProbeSurface : FrameworkElement
{
    private readonly ProbeLog _log;
    private readonly ImeMode _mode;
    private HwndSource? _source;
    private nint _imeWindow;
    private nint _context;
    private nint _previousContext;
    private ITfThreadMgr? _threadManager;

    public ProbeSurface(ProbeLog log, ImeMode mode)
    {
        _log = log;
        _mode = mode;
        Focusable = true;
        FocusVisualStyle = null;
        if (mode == ImeMode.Imm32) InputMethod.SetIsInputMethodSuspended(this, true);

        TextCompositionManager.AddPreviewTextInputStartHandler(this, (_, e) => LogText("PreviewTextInputStart", e));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this, (_, e) => LogText("PreviewTextInputUpdate", e));
        TextCompositionManager.AddTextInputStartHandler(this, (_, e) => LogText("TextInputStart", e));
        TextCompositionManager.AddTextInputUpdateHandler(this, (_, e) => LogText("TextInputUpdate", e));
        log.Changed += () => Dispatcher.BeginInvoke(InvalidateVisual);
        Loaded += (_, _) => Attach();
    }

    public nint Hwnd => _source?.Handle ?? 0;

    /// <summary>Hangul (native) mode of the window's input context, or null if it has none.</summary>
    public bool? IsHangulMode()
    {
        var hwnd = Hwnd;
        if (hwnd == 0) return null;
        var context = Native.ImmGetContext(hwnd);
        if (context == 0) return null;
        try
        {
            return Native.ImmGetConversionStatus(context, out var conversion, out _)
                ? (conversion & Native.IME_CMODE_NATIVE) != 0
                : null;
        }
        finally
        {
            Native.ImmReleaseContext(hwnd, context);
        }
    }

    private void Attach()
    {
        _source = (HwndSource)PresentationSource.FromVisual(this);
        _source.AddHook(Hook);
        _log.Write("app", $"hwnd 0x{_source.Handle:x}, mode {_mode}, IsInputMethodEnabled={InputMethod.GetIsInputMethodEnabled(this)}, suspended={InputMethod.GetIsInputMethodSuspended(this)}");
        if (_mode is ImeMode.Wpf or ImeMode.Imm32) Keyboard.Focus(this);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _log.Write("wpf", "GotKeyboardFocus");
        if (_mode == ImeMode.Imm32) CreateContext();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _log.Write("wpf", "LostKeyboardFocus");
        if (_mode == ImeMode.Imm32) ClearContext();
    }

    private void CreateContext()
    {
        if (_source is null || _context != 0) return;
        _imeWindow = Native.ImmGetDefaultIMEWnd(0);
        _context = Native.ImmGetContext(_imeWindow);
        _previousContext = Native.ImmAssociateContext(_source.Handle, _context);
        _threadManager ??= Native.CreateThreadManager();
        // AvalonEdit: "Even though the docs says passing null is invalid, this seems to help activating the
        // IME on the default input context that is shared with WPF."
        _threadManager?.SetFocus(0);
        _log.Write("imm", $"associated context 0x{_context:x} (default IME window 0x{_imeWindow:x}, previous 0x{_previousContext:x}, thread manager {(_threadManager is null ? "none" : "ok")})");
    }

    private void ClearContext()
    {
        if (_source is null || _context == 0) return;
        Native.ImmAssociateContext(_source.Handle, _previousContext);
        Native.ImmReleaseContext(_imeWindow, _context);
        _context = 0;
        _imeWindow = 0;
    }

    private void PlaceCompositionWindow()
    {
        if (_context == 0 || _source?.CompositionTarget is null) return;
        var device = _source.CompositionTarget.TransformToDevice;
        var origin = TransformToAncestor(_source.RootVisual).Transform(new System.Windows.Point(12, ActualHeight - 40));
        var point = device.Transform(origin);
        var form = new Native.CompositionForm
        {
            Style = Native.CFS_POINT,
            CurrentPos = new Native.Point { X = (int)point.X, Y = (int)point.Y },
        };
        Native.ImmSetCompositionWindow(_context, ref form);
    }

    private nint Hook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_KEYDOWN:
            case Native.WM_SYSKEYDOWN:
                _log.Write("w32", $"{(msg == Native.WM_KEYDOWN ? "WM_KEYDOWN" : "WM_SYSKEYDOWN")} vk=0x{wParam:x2} lparam=0x{lParam:x8}");
                break;
            case Native.WM_CHAR:
            case Native.WM_SYSCHAR:
                _log.Write("w32", $"{(msg == Native.WM_CHAR ? "WM_CHAR" : "WM_SYSCHAR")} {ProbeLog.Show(((char)wParam).ToString())}");
                break;
            case Native.WM_IME_STARTCOMPOSITION:
                _log.Write("w32", "WM_IME_STARTCOMPOSITION");
                if (_mode == ImeMode.Imm32) PlaceCompositionWindow();
                break;
            case Native.WM_IME_ENDCOMPOSITION:
                _log.Write("w32", "WM_IME_ENDCOMPOSITION");
                break;
            case Native.WM_IME_COMPOSITION:
                LogComposition(hwnd, (int)lParam);
                if (_mode == ImeMode.Imm32) PlaceCompositionWindow();
                break;
            case Native.WM_IME_CHAR:
                _log.Write("w32", $"WM_IME_CHAR {ProbeLog.Show(((char)wParam).ToString())}");
                break;
            case Native.WM_IME_KEYDOWN:
                _log.Write("w32", $"WM_IME_KEYDOWN vk=0x{wParam:x2}");
                break;
            case Native.WM_IME_NOTIFY:
                _log.Write("w32", $"WM_IME_NOTIFY 0x{wParam:x}");
                break;
            case Native.WM_IME_SETCONTEXT:
                _log.Write("w32", $"WM_IME_SETCONTEXT active={wParam != 0}");
                break;
            case Native.WM_INPUTLANGCHANGE:
                _log.Write("w32", $"WM_INPUTLANGCHANGE 0x{lParam:x}");
                if (_mode == ImeMode.Imm32 && _context != 0)
                {
                    ClearContext();
                    CreateContext();
                }
                break;
        }
        return 0;
    }

    private void LogComposition(nint hwnd, int flags)
    {
        var context = Native.ImmGetContext(hwnd);
        try
        {
            var composing = (flags & Native.GCS_COMPSTR) != 0 ? Native.GetCompositionString(context, Native.GCS_COMPSTR) : null;
            var result = (flags & Native.GCS_RESULTSTR) != 0 ? Native.GetCompositionString(context, Native.GCS_RESULTSTR) : null;
            _log.Write("w32", $"WM_IME_COMPOSITION flags=0x{flags:x} comp={ProbeLog.Show(composing)} result={ProbeLog.Show(result)}");
        }
        finally
        {
            if (context != 0) Native.ImmReleaseContext(hwnd, context);
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        _log.Write("wpf", $"PreviewKeyDown key={e.Key} ime={e.ImeProcessedKey} system={e.SystemKey} mods={Keyboard.Modifiers} repeat={e.IsRepeat}");
        base.OnPreviewKeyDown(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        _log.Write("wpf", $"KeyDown key={e.Key} ime={e.ImeProcessedKey}");
        base.OnKeyDown(e);
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        LogText("PreviewTextInput", e);
        base.OnPreviewTextInput(e);
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        LogText("TextInput", e);
        base.OnTextInput(e);
    }

    private void LogText(string name, TextCompositionEventArgs e) =>
        _log.Write("wpf", $"{name} text={ProbeLog.Show(e.Text)} control={ProbeLog.Show(e.ControlText)} system={ProbeLog.Show(e.SystemText)} composition={ProbeLog.Show(e.TextComposition?.CompositionText)} ({e.TextComposition?.GetType().Name})");

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (_mode is ImeMode.Wpf or ImeMode.Imm32) Keyboard.Focus(this);
        base.OnMouseDown(e);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Brushes.Black, null, new System.Windows.Rect(RenderSize));
        var typeface = new Typeface("Consolas");
        var y = 4.0;
        foreach (var line in _log.Recent())
        {
            var text = new FormattedText(line, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 12,
                Brushes.Gainsboro, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawingContext.DrawText(text, new System.Windows.Point(6, y));
            y += 15;
        }
    }
}
