using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Terminal;

/// <summary>
/// One terminal: draws a <see cref="TerminalSessionController"/>'s screen and sends it the keyboard. The session
/// belongs to the <see cref="SessionManager"/> and outlives its program, so the view stays on it across restarts.
/// </summary>
/// <remarks>
/// <para>Drawing: output only flags a frame, and only a shown view draws (macOS hides the surfaces of tabs that are not shown); the next <see cref="CompositionTarget.Rendering"/> copies the
/// screen into a <see cref="TerminalSnapshot"/> (holding the engine's lock only for that) and redraws the
/// rows whose version changed, one <see cref="DrawingVisual"/> per row. Engine events arrive on the PTY
/// reader thread and are only ever posted to the UI thread (BeginInvoke), never waited on.</para>
/// <para>Typing (docs/WINDOWS_PORT.ko.md section 6): keyboard focus sits in a transparent TextBox at the
/// cursor, because only a TextBox gets a full TSF text store and the Korean IME composes correctly in it.
/// Named keys and Ctrl/Alt combinations are encoded from PreviewKeyDown; typed and committed text comes from
/// TextInput; the composition is drawn at the cursor from TextInputUpdate.</para>
/// <para>Files dropped on the view (from Explorer) are taken in the Preview drag events, before the TextBox at the
/// cursor can take them as text, and handed to <see cref="FilesDropped"/>: the window decides what a drop does,
/// since that depends on the terminal's profile.</para>
/// </remarks>
internal sealed class TerminalView : FrameworkElement, IDisposable
{
    private readonly TerminalSessionController _controller;
    private readonly TerminalRenderState _renderState;
    private readonly TerminalSnapshot _snapshot = new();
    private readonly ContainerVisual _rowsHost = new();
    private readonly DrawingVisual _overlay = new();
    private readonly TextBox _imeBox;
    private readonly List<DrawingVisual> _rowVisuals = [];
    private readonly List<(SnapshotRow? Row, long Version)> _drawn = [];
    private readonly DispatcherTimer _blink;
    private readonly RenderStats _stats;
    private string? _fontFamily;
    private double _emSize;
    private FontSet _fonts;
    private RowPainter _painter;
    /// <summary>The shortest time between frames: 60 per second.</summary>
    private static readonly long MinFrameTicks = Stopwatch.Frequency / 60;
    private readonly DispatcherTimer _frameDelay;
    private long _lastFrame;
    private int _frameRequested;
    private bool _renderingHooked;
    private bool _composing;
    private string _preedit = "";
    private bool _cursorOn = true;
    private (int X, int Y) _imeCell = (-1, -1);
    private SnapshotCursor? _lastCursor;
    private Rgb _drawnForeground;
    private Rgb _drawnBackground;
    private ushort _cols;
    private ushort _rows;
    private bool _redrawAll;
    /// <summary>No program runs in the session: it exited, or never started.</summary>
    private bool _exited;
    private bool _disposed;
    private bool _controllerDisposed;
    /// <summary>The button pressed in a tracking program, until its release: the mouse is captured meanwhile.</summary>
    private TerminalMouseButton? _heldButton;
    /// <summary>Wheel movement short of a notch, while a program tracks the mouse.</summary>
    private int _wheelDelta;

    public TerminalView(TerminalSessionController controller, string? fontFamily, double emSize, RenderStats stats)
    {
        _controller = controller;
        _stats = stats;
        _fontFamily = fontFamily;
        _emSize = emSize;
        _exited = !controller.Status.IsActive;
        _renderState = new TerminalRenderState(controller.Engine);
        _fonts = new FontSet(fontFamily, emSize, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        _painter = new RowPainter(_fonts);

        Focusable = true;
        FocusVisualStyle = null;
        AllowDrop = true;
        System.Windows.Automation.AutomationProperties.SetAutomationId(this, $"terminal-{controller.ShortSessionId}");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _imeBox = new TextBox
        {
            Opacity = 0,
            // Clicks at the cursor reach the view, which reports them to a program that tracks the mouse.
            IsHitTestVisible = false,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            AcceptsReturn = false,
            AcceptsTab = false,
            IsUndoEnabled = false,
            FontFamily = new FontFamily(_fonts.FamilyName),
            FontSize = emSize,
        };
        _imeBox.PreviewKeyDown += OnImeBoxPreviewKeyDown;
        TextCompositionManager.AddPreviewTextInputStartHandler(_imeBox, (_, e) => OnComposition("start", e.TextComposition.CompositionText));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(_imeBox, (_, e) => OnComposition("update", e.TextComposition.CompositionText));
        _imeBox.PreviewTextInput += OnImeBoxTextInput;

        AddVisualChild(_rowsHost);
        AddVisualChild(_overlay);
        AddVisualChild(_imeBox);

        _blink = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
        _blink.Tick += (_, _) =>
        {
            _cursorOn = !_cursorOn;
            DrawOverlay();
        };
        IsKeyboardFocusWithinChanged += OnFocusWithinChanged;
        _frameDelay = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _frameDelay.Tick += (_, _) =>
        {
            _frameDelay.Stop();
            ScheduleFrame();
        };

        // Output arrives on the session's reader thread; status and title changes on this one.
        controller.OutputReceived += RequestFrame;
        controller.Changed += OnControllerChanged;
        controller.Disposing += OnControllerDisposing;
        controller.IsAttachedToView = true;
        Loaded += (_, _) => ApplyDpi(VisualTreeHelper.GetDpi(this).PixelsPerDip);
        IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue || _disposed) return;
            Volatile.Write(ref _frameRequested, 0);
            RequestFrame();
        };
        RequestFrame();
    }

    public TerminalSessionController Controller => _controller;

    /// <summary>Files or folders were dropped on the view: their full paths. Raised after the drop has finished.</summary>
    public event Action<IReadOnlyList<string>>? FilesDropped;

    public FontSet Fonts => _fonts;

    /// <summary>Write keyboard and IME events to the log.</summary>
    public bool Trace { get; init; }

    /// <summary>The default background of the last frame, as hex (<c>1e1e2e</c>), for the window's trace.</summary>
    public string DrawnBackground => $"{_drawnBackground.R:x2}{_drawnBackground.G:x2}{_drawnBackground.B:x2}";

    private void TraceEvent(string line)
    {
        if (Trace) _stats.Write($"[input] {line}");
    }

    private static string Show(string text) =>
        string.Concat(text.Select(c => char.IsControl(c) ? $"\\x{(int)c:x2}" : c.ToString()));

    /// <summary>A UI Automation element of its own (<c>terminal-&lt;short id&gt;</c>), so tests can drop files on it.</summary>
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(this);

    // ---- Layout ----

    protected override int VisualChildrenCount => 3;

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _rowsHost,
        1 => _overlay,
        2 => _imeBox,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        _imeBox.Measure(new Size(_fonts.CellWidth * 8, _fonts.CellHeight));
        var width = double.IsInfinity(availableSize.Width) ? 80 * _fonts.CellWidth : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 24 * _fonts.CellHeight : availableSize.Height;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (x, y) = _imeCell.X < 0 ? (0, 0) : _imeCell;
        _imeBox.Arrange(new Rect(x * _fonts.CellWidth, y * _fonts.CellHeight, _fonts.CellWidth * 8, _fonts.CellHeight));
        FitGrid(finalSize);
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc) =>
        dc.DrawRectangle(_painter.Brush(_snapshot.DefaultBackground), null, new Rect(RenderSize));

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyDpi(newDpi.PixelsPerDip);
    }

    /// <summary>Cells are whole device pixels, so a new scale means new cell sizes and a new grid.</summary>
    private void ApplyDpi(double pixelsPerDip)
    {
        if (pixelsPerDip == _fonts.PixelsPerDip) return;
        Refont(pixelsPerDip);
    }

    /// <summary>The look's font (macOS <c>applyAppearance</c>): new cell sizes and a new grid, as for a new scale.
    /// A view in a tab that is not shown takes its grid when it is shown.</summary>
    public void SetFont(string? family, double emSize)
    {
        if (_disposed || (family == _fontFamily && emSize == _emSize)) return;
        _fontFamily = family;
        _emSize = emSize;
        Refont(_fonts.PixelsPerDip);
    }

    /// <summary>The theme's colours are the engine's; a frame picks them up.</summary>
    public void Redraw()
    {
        if (_disposed) return;
        _redrawAll = true;
        RequestFrame();
    }

    private void Refont(double pixelsPerDip)
    {
        _fonts = new FontSet(_fontFamily, _emSize, pixelsPerDip);
        _painter.Fonts = _fonts;
        _imeBox.FontFamily = new FontFamily(_fonts.FamilyName);
        _imeBox.FontSize = _emSize;
        _cols = _rows = 0;
        _imeCell = (-1, -1);
        LayoutRows(_rowVisuals.Count);
        _redrawAll = true;
        InvalidateMeasure();
        RequestFrame();
    }

    /// <summary>Resizes the terminal to as many whole cells as fit.</summary>
    private void FitGrid(Size size)
    {
        if (_disposed) return;
        var cols = (ushort)Math.Clamp((int)(size.Width / _fonts.CellWidth), 2, 1000);
        var rows = (ushort)Math.Clamp((int)(size.Height / _fonts.CellHeight), 1, 500);
        if (cols == _cols && rows == _rows) return;
        _cols = cols;
        _rows = rows;
        // Also with no program running: the session's next program starts at this size.
        _controller.Resize(cols, rows);
        RequestFrame();
    }

    // ---- Drawing ----

    /// <summary>Asks for a frame. Any thread.</summary>
    private void RequestFrame()
    {
        if (Interlocked.Exchange(ref _frameRequested, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, ScheduleFrame);
    }

    /// <summary>
    /// Draws at the next <see cref="CompositionTarget.Rendering"/>, or after <see cref="MinFrameTicks"/> from the
    /// last frame if that is later. WPF usually ties Rendering to the display refresh, but in a VMware Fusion VM
    /// it fired about 760 times a second during an output flood, and drawing every one cost 1.8 cores.
    /// </summary>
    private void ScheduleFrame()
    {
        if (_disposed || _renderingHooked || _frameDelay.IsEnabled) return;
        // A view in a tab that is not shown draws nothing; the request stays and is made again when it is shown.
        if (!IsVisible) return;
        var wait = _lastFrame + MinFrameTicks - Stopwatch.GetTimestamp();
        if (wait > 0)
        {
            _frameDelay.Interval = Stopwatch.GetElapsedTime(0, wait);
            _frameDelay.Start();
            return;
        }
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnRendering;
        _renderingHooked = false;
        _lastFrame = Stopwatch.GetTimestamp();
        // Cleared before the copy, so output that arrives during it asks for another frame.
        Volatile.Write(ref _frameRequested, 0);
        if (!_disposed) DrawFrame();
    }

    private void DrawFrame()
    {
        var start = Stopwatch.GetTimestamp();
        // An unchanged screen still needs drawing after a scale change, from the snapshot it already has.
        if (!_renderState.Capture(_snapshot) && !(_redrawAll && _snapshot.Rows > 0)) return;
        var captured = Stopwatch.GetTimestamp();
        if (_redrawAll)
        {
            _redrawAll = false;
            for (var i = 0; i < _drawn.Count; i++) _drawn[i] = (null, 0);
        }

        if (_snapshot.DefaultForeground != _drawnForeground || _snapshot.DefaultBackground != _drawnBackground)
        {
            // Cells in the default colors change with them.
            _drawnForeground = _snapshot.DefaultForeground;
            _drawnBackground = _snapshot.DefaultBackground;
            for (var i = 0; i < _drawn.Count; i++) _drawn[i] = (null, 0);
            InvalidateVisual();
        }
        LayoutRows(_snapshot.Rows);
        var drawnRows = 0;
        for (var y = 0; y < _snapshot.Rows; y++)
        {
            var row = _snapshot[y];
            if (ReferenceEquals(_drawn[y].Row, row) && _drawn[y].Version == row.Version) continue;
            using (var dc = _rowVisuals[y].RenderOpen()) _painter.PaintRow(dc, row, _snapshot);
            _drawn[y] = (row, row.Version);
            drawnRows++;
        }
        if (Trace && _preedit.Length > 0) TraceEvent($"frame v{_snapshot.Version} with preedit '{_preedit}', cursor {_snapshot.Cursor?.ToString() ?? "none"}");
        DrawOverlay();
        MoveImeBox();
        _stats.Record(captured - start, Stopwatch.GetTimestamp() - captured, drawnRows, _snapshot.Cols, _snapshot.Rows);
    }

    /// <summary>One visual per row, each placed on its row.</summary>
    private void LayoutRows(int count)
    {
        while (_rowVisuals.Count < count)
        {
            var visual = new DrawingVisual();
            _rowVisuals.Add(visual);
            _rowsHost.Children.Add(visual);
            _drawn.Add((null, 0));
        }
        while (_rowVisuals.Count > count)
        {
            _rowsHost.Children.Remove(_rowVisuals[^1]);
            _rowVisuals.RemoveAt(_rowVisuals.Count - 1);
            _drawn.RemoveAt(_drawn.Count - 1);
        }
        for (var y = 0; y < _rowVisuals.Count; y++)
        {
            var offset = new Vector(0, y * _fonts.CellHeight);
            if (_rowVisuals[y].Offset != offset)
            {
                _rowVisuals[y].Offset = offset;
                _drawn[y] = (null, 0);
            }
        }
    }

    /// <summary>The cursor, or the IME's composition in its place.</summary>
    private void DrawOverlay()
    {
        using var dc = _overlay.RenderOpen();
        if (_snapshot.Cursor is { } visible) _lastCursor = visible;
        // A program may hide the cursor while it redraws; the composition stays where the cursor last was.
        var at = _preedit.Length > 0 ? _lastCursor : _snapshot.Cursor;
        if (_snapshot.Rows == 0 || at is not { } cursor || cursor.Y >= _snapshot.Rows) return;
        var cw = _fonts.CellWidth;
        var ch = _fonts.CellHeight;
        var x = Math.Min(cursor.OnWideTail && cursor.X > 0 ? cursor.X - 1 : cursor.X, _snapshot.Cols - 1);
        var top = cursor.Y * ch;

        if (_preedit.Length > 0)
        {
            var cells = Math.Min(RowPainter.CellCount(_preedit), _snapshot.Cols - x);
            dc.DrawRectangle(_painter.Brush(_snapshot.DefaultBackground), null, new Rect(x * cw, top, cells * cw, ch));
            dc.PushTransform(new TranslateTransform(0, top));
            _painter.PaintString(dc, _preedit, x, _snapshot.DefaultForeground);
            dc.DrawRectangle(_painter.Brush(_snapshot.DefaultForeground), null,
                new Rect(x * cw, _fonts.UnderlineY, cells * cw, _fonts.LineThickness));
            dc.Pop();
            return;
        }
        if (_exited) return;

        var focused = IsKeyboardFocusWithin;
        if (focused && cursor.Blinking && !_cursorOn) return;
        var row = _snapshot[cursor.Y];
        var span = row.Cells[x].Width == CellWidth.Wide ? 2 : 1;
        var color = _snapshot.CursorColor ?? _snapshot.DefaultForeground;
        var brush = _painter.Brush(color);
        var cell = new Rect(x * cw, top, span * cw, ch);
        var px = _fonts.Pixel;
        if (!focused || cursor.Shape == CursorShape.BlockHollow)
        {
            var pen = new Pen(brush, px);
            pen.Freeze();
            dc.DrawRectangle(null, pen, new Rect(cell.X + px / 2, cell.Y + px / 2, cell.Width - px, cell.Height - px));
            return;
        }
        switch (cursor.Shape)
        {
            case CursorShape.Bar:
                dc.DrawRectangle(brush, null, new Rect(cell.X, cell.Y, 2 * px, ch));
                break;
            case CursorShape.Underline:
                dc.DrawRectangle(brush, null, new Rect(cell.X, cell.Bottom - 2 * px, cell.Width, 2 * px));
                break;
            default:
                dc.DrawRectangle(brush, null, cell);
                // The character under a block cursor, in the cell's background color.
                var (_, background) = RowPainter.Colors(row.Cells[x], _snapshot);
                dc.PushTransform(new TranslateTransform(0, top));
                _painter.PaintText(dc, row, _snapshot, x, x + 1, background ?? _snapshot.DefaultBackground);
                dc.Pop();
                break;
        }
    }

    /// <summary>Keeps the IME's TextBox on the cursor, so the candidate window opens there.</summary>
    private void MoveImeBox()
    {
        var cell = _snapshot.Cursor is { } cursor ? (cursor.X, cursor.Y) : (0, 0);
        if (cell == _imeCell) return;
        _imeCell = cell;
        InvalidateArrange();
    }

    private void RestartBlink()
    {
        _cursorOn = true;
        _blink.Stop();
        if (IsKeyboardFocusWithin) _blink.Start();
    }

    // ---- Input ----

    /// <summary>
    /// Sends <paramref name="text"/> as a paste: bracketed when the program turned that on (mode 2004), as the macOS
    /// terminal pastes. False when no program runs.
    /// </summary>
    public bool Paste(string text)
    {
        if (_exited || text.Length == 0) return false;
        var bytes = DroppedPaths.PasteBytes(text, _controller.Engine.IsModeEnabled(2004));
        TraceEvent($"paste {bytes.Length} bytes");
        _controller.Engine.ScrollViewportToBottom();
        _controller.SendUserInput(bytes);
        RestartBlink();
        return true;
    }

    private static string[]? DroppedFiles(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths ? paths : null;

    protected override void OnPreviewDragEnter(DragEventArgs e)
    {
        base.OnPreviewDragEnter(e);
        OnDragging(e);
    }

    protected override void OnPreviewDragOver(DragEventArgs e)
    {
        base.OnPreviewDragOver(e);
        OnDragging(e);
    }

    private void OnDragging(DragEventArgs e)
    {
        e.Effects = !_disposed && DroppedFiles(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnPreviewDrop(DragEventArgs e)
    {
        base.OnPreviewDrop(e);
        e.Handled = true;
        if (_disposed || DroppedFiles(e) is not { } paths) return;
        e.Effects = DragDropEffects.Copy;
        TraceEvent($"files dropped {paths.Length}");
        // After the drop returns: Explorer waits for it, and a menu or a dialog must not open inside it.
        Dispatcher.BeginInvoke(() => FilesDropped?.Invoke(paths));
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (ReferenceEquals(e.NewFocus, this)) _imeBox.Focus();
    }

    // ---- Mouse ----
    // A program that turns on mouse tracking (vim, htop, Claude Code's fullscreen renderer) gets presses, releases,
    // motion and the wheel as reports in the format it asked for; Claude Code selects the option clicked. Reports go
    // with SendRaw, like focus reports: they are not typing, so a live broadcast does not mirror them.

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        _imeBox.Focus();
        e.Handled = true;
        if (MouseButtonOf(e.ChangedButton) is not { } button || !IsMouseTracking()) return;
        // Positions count from the bottom of the screen the program draws, which a scrolled viewport does not show.
        _controller.Engine.ScrollViewportToBottom();
        RequestFrame();
        _heldButton = button;
        CaptureMouse();
        SendMouse(TerminalMouseAction.Press, button, e);
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (MouseButtonOf(e.ChangedButton) is not { } button || _heldButton != button) return;
        e.Handled = true;
        _heldButton = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (IsMouseTracking()) SendMouse(TerminalMouseAction.Release, button, e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        // Another window took the mouse (Alt+Tab, a dialog): its release never comes here.
        if (_heldButton is { } button && IsMouseTracking()) SendMouse(TerminalMouseAction.Release, button, e);
        _heldButton = null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // The encoder drops motion the mode leaves out and motion inside the cell of the last report.
        if (IsMouseTracking()) SendMouse(TerminalMouseAction.Motion, _heldButton, e);
    }

    private bool IsMouseTracking() => !_exited && _controller.Engine.IsMouseTracking;

    private static TerminalMouseButton? MouseButtonOf(System.Windows.Input.MouseButton button) => button switch
    {
        System.Windows.Input.MouseButton.Left => TerminalMouseButton.Left,
        System.Windows.Input.MouseButton.Middle => TerminalMouseButton.Middle,
        System.Windows.Input.MouseButton.Right => TerminalMouseButton.Right,
        _ => null,
    };

    private void SendMouse(TerminalMouseAction action, TerminalMouseButton? button, MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        var mods = Keyboard.Modifiers;
        var input = new MouseInput(
            action,
            button,
            position.X / _fonts.CellWidth,
            position.Y / _fonts.CellHeight,
            (mods.HasFlag(ModifierKeys.Shift) ? KeyModifiers.Shift : 0)
                | (mods.HasFlag(ModifierKeys.Control) ? KeyModifiers.Control : 0)
                | (mods.HasFlag(ModifierKeys.Alt) ? KeyModifiers.Alt : 0),
            AnyButtonPressed: _heldButton is not null,
            // Cells are whole device pixels (ApplyDpi).
            CellWidthPixels: (uint)Math.Round(_fonts.CellWidth * _fonts.PixelsPerDip),
            CellHeightPixels: (uint)Math.Round(_fonts.CellHeight * _fonts.PixelsPerDip));
        var report = _controller.Engine.EncodeMouse(input);
        TraceEvent($"mouse {action} {button} ({input.Column:0.0}, {input.Row:0.0}) -> {Show(System.Text.Encoding.UTF8.GetString(report))}");
        if (report.Length > 0) _controller.SendRaw(report);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        e.Handled = true;
        if (_disposed) return;
        if (IsMouseTracking())
        {
            // One report per notch (120); a precision touchpad's smaller steps add up to notches.
            _wheelDelta += e.Delta;
            var notches = _wheelDelta / 120;
            _wheelDelta -= notches * 120;
            for (var i = 0; i < Math.Abs(notches); i++)
                SendMouse(TerminalMouseAction.Press, notches > 0 ? TerminalMouseButton.WheelUp : TerminalMouseButton.WheelDown, e);
            return;
        }
        _wheelDelta = 0;
        var lines = -e.Delta / 40; // three lines per notch
        if (lines == 0) return;
        var engine = _controller.Engine;
        // After an exit the scrollback still scrolls: it holds the screens of earlier programs.
        if (!_exited && (engine.IsModeEnabled(1049) || engine.IsModeEnabled(1047) || engine.IsModeEnabled(47)))
        {
            // Full-screen programs scroll themselves; give them arrow keys, as most terminals do.
            var arrow = engine.EncodeKey(new KeyInput(lines < 0 ? TerminalKey.ArrowUp : TerminalKey.ArrowDown));
            for (var i = 0; i < Math.Abs(lines); i++) _controller.SendRaw(arrow);
            return;
        }
        engine.ScrollViewportBy(lines);
        RequestFrame();
    }

    private void OnFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var focused = (bool)e.NewValue;
        if (_disposed) return;
        if (focused) _controller.NotifyFocused();
        if (!_exited)
        {
            var report = _controller.Engine.EncodeFocus(focused);
            if (report.Length > 0) _controller.SendRaw(report);
        }
        RestartBlink();
        DrawOverlay();
    }

    private void OnImeBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // The IME is composing with this key; its result arrives as TextInputUpdate and TextInput.
        TraceEvent($"key down {e.Key} ime={e.ImeProcessedKey} system={e.SystemKey} mods={Keyboard.Modifiers} composing={_composing}");
        if (e.Key == Key.ImeProcessed) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (KeyMapper.Map(key, Keyboard.Modifiers, e.IsRepeat) is not { } input) return;
        // Handled even when it encodes to nothing, so the TextBox never acts on it (Ctrl+C copy, Space insert).
        e.Handled = true;
        if (_exited) return;
        var bytes = _controller.Engine.EncodeKey(input);
        TraceEvent($"  encoded {input.Key} {input.Modifiers} '{input.Text}' -> {Show(System.Text.Encoding.UTF8.GetString(bytes))}");
        if (bytes.Length == 0) return;
        _controller.Engine.ScrollViewportToBottom();
        _controller.SendUserInput(bytes);
        RestartBlink();
    }

    private void OnImeBoxTextInput(object sender, TextCompositionEventArgs e)
    {
        TraceEvent($"text input '{Show(e.Text)}' (box '{_imeBox.Text}')");
        _composing = false;
        SetPreedit("");
        // An empty commit is a cancelled composition (Backspace over the last jamo).
        var text = new string(e.Text.Where(c => !char.IsControl(c)).ToArray());
        if (text.Length > 0 && !_exited)
        {
            TraceEvent($"  sent text '{text}'");
            _controller.Engine.ScrollViewportToBottom();
            _controller.SendUserInput(System.Text.Encoding.UTF8.GetBytes(text));
            RestartBlink();
        }
        // The text was sent; empty the TextBox once no composition is open (a new one may start at once).
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_composing && _imeBox.Text.Length > 0) _imeBox.Clear();
        });
    }

    private void OnComposition(string kind, string composition)
    {
        TraceEvent($"composition {kind} '{composition}'");
        // The IME's composition objects differ between start, update and commit, so only a flag is kept.
        _composing = composition.Length > 0;
        SetPreedit(composition);
    }

    private void SetPreedit(string text)
    {
        if (text == _preedit) return;
        _preedit = text;
        TraceEvent($"preedit '{text}' at cursor {_snapshot.Cursor?.ToString() ?? "none"} (snapshot v{_snapshot.Version})");
        DrawOverlay();
    }

    // ---- Lifetime ----

    /// <summary>The program exited or started again (a restart keeps the screen), or the title changed.</summary>
    private void OnControllerChanged()
    {
        if (_disposed) return;
        var exited = !_controller.Status.IsActive;
        if (exited != _exited)
        {
            _exited = exited;
            if (exited) _blink.Stop();
            else RestartBlink();
            DrawOverlay();
        }
        // A restart clears the screen without output from the new program yet.
        RequestFrame();
    }

    /// <summary>The session closed: its engine goes next, so the view lets go of it now.</summary>
    private void OnControllerDisposing()
    {
        _controllerDisposed = true;
        Release();
    }

    /// <summary>Detaches from the session, which stays open in the <see cref="SessionManager"/>.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Release();
        if (!_controllerDisposed) _controller.IsAttachedToView = false;
    }

    private void Release()
    {
        if (_disposed) return;
        _disposed = true;
        // Input handlers stop at an exited session; this one has no engine left.
        _exited = true;
        _blink.Stop();
        _frameDelay.Stop();
        if (_renderingHooked) CompositionTarget.Rendering -= OnRendering;
        _controller.OutputReceived -= RequestFrame;
        _controller.Changed -= OnControllerChanged;
        _controller.Disposing -= OnControllerDisposing;
        _renderState.Dispose();
    }
}
