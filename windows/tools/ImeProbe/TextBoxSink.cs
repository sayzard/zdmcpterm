using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ZDMCPTerm.Tools.ImeProbe;

/// <summary>
/// A TextBox as the IME's target: WPF gives a TextBox a full TSF text store, unlike a custom element.
/// With <c>clearCommitted</c>, committed text is removed once no composition is open, as a terminal would
/// after sending it to the PTY; this checks that the clearing does not break the next composition.
/// </summary>
internal sealed class TextBoxSink
{
    private readonly ProbeLog _log;
    private readonly TextBox _box;
    private readonly bool _clearCommitted;
    private bool _composing;

    public TextBoxSink(ProbeLog log, TextBox box, bool clearCommitted)
    {
        _log = log;
        _box = box;
        _clearCommitted = clearCommitted;

        TextCompositionManager.AddPreviewTextInputStartHandler(box, (_, e) => Log("TextInputStart", e));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(box, (_, e) =>
        {
            // The IME's composition objects differ between start, update and commit, so track a flag.
            _composing = e.TextComposition.CompositionText.Length > 0;
            Log("TextInputUpdate", e);
        });
        box.PreviewTextInput += (_, e) =>
        {
            _composing = false;
            Log("TextInput", e);
            if (_clearCommitted) _box.Dispatcher.BeginInvoke(DispatcherPriority.Background, ClearIfIdle);
        };
        box.PreviewKeyDown += (_, e) =>
            _log.Write("box", $"PreviewKeyDown key={e.Key} ime={e.ImeProcessedKey} mods={Keyboard.Modifiers}");
        box.TextChanged += (_, _) =>
            _log.Write("box", $"TextChanged text={ProbeLog.Show(_box.Text)} caret={_box.CaretIndex} composing={_composing}");
    }

    private void ClearIfIdle()
    {
        if (_composing || _box.Text.Length == 0) return;
        _log.Write("box", $"clear {ProbeLog.Show(_box.Text)}");
        _box.Clear();
    }

    private void Log(string name, TextCompositionEventArgs e) =>
        _log.Write("box", $"{name} text={ProbeLog.Show(e.Text)} control={ProbeLog.Show(e.ControlText)} composition={ProbeLog.Show(e.TextComposition?.CompositionText)} ({e.TextComposition?.GetType().Name}) composing={_composing}");
}
