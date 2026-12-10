using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// Uploads files dropped on an SSH terminal to its host (macOS <c>RemoteUploadSheet</c>): the files, the remote
/// folder, and what to do with the remote paths when done. The folder starts as the remote shell's current folder
/// when it reports one (OSC 7), else the last folder used for this terminal, else
/// <see cref="RemoteFileUpload.DefaultRemoteDirectory"/>.
/// </summary>
/// <remarks>
/// <para>Unlike macOS, the upload logs in on its own with a key or ssh-agent (see <see cref="RemoteFileUpload"/>);
/// the dialog says so.</para>
/// <para>Copying happens here; typing the paths is left to the window (<see cref="PasteText"/>), which owns the
/// terminal's view.</para>
/// <para>Automation ids: <c>upload-window</c>, <c>upload-file-&lt;n&gt;</c> (a row's status, "done" or "waiting", in its
/// name), <c>upload-directory</c>, <c>upload-use-current</c>, <c>upload-use-default</c>, <c>upload-after-&lt;raw
/// value&gt;</c> (pasteInTerminal, copyToClipboard, both, nothing), <c>upload-progress</c>, <c>upload-error</c>,
/// <c>upload-cancel</c>, <c>upload-start</c>.</para>
/// </remarks>
internal sealed class RemoteUploadDialog : Window
{
    private readonly TerminalSessionController _controller;
    private readonly TerminalProfile _profile;
    private readonly IReadOnlyList<string> _paths;
    private readonly RemoteUploadPreferences _preferences;
    private readonly Action<string> _trace;
    private readonly TextBox _directory;
    private readonly TextBlock _error = new();
    private readonly TextBlock _progress = new() { Foreground = Brushes.Gray, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private readonly List<TextBlock> _marks = [];
    private readonly Dictionary<AfterUploadAction, RadioButton> _actions = [];
    private readonly Button _start;
    private readonly Button _useCurrent;
    private readonly Button _useDefault;
    private CancellationTokenSource? _upload;

    public RemoteUploadDialog(TerminalSessionController controller, TerminalProfile profile, IReadOnlyList<string> paths,
        RemoteUploadPreferences preferences, Action<string> trace)
    {
        _controller = controller;
        _profile = profile;
        _paths = paths;
        _preferences = preferences;
        _trace = trace;
        Title = L10n.Tr("upload.title");
        Width = 580;
        SizeToContent = SizeToContent.Height;
        MinWidth = 460;
        MaxHeight = 720;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        EditorForm.WithoutMinimize(this);
        AutomationProperties.SetAutomationId(this, "upload-window");

        var remoteDirectory = RemoteFileUpload.DirectoryFromReport(controller.Engine.WorkingDirectoryUri);
        var form = new StackPanel();

        // The files, each with a mark that turns into a check when it is copied.
        var files = new StackPanel();
        for (var i = 0; i < paths.Count; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var mark = new TextBlock { Text = "•", Width = 18, Foreground = Brushes.Gray };
            AutomationProperties.SetAutomationId(mark, $"upload-file-{i}");
            AutomationProperties.SetName(mark, "waiting");
            _marks.Add(mark);
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
            if (Directory.Exists(paths[i]))
            {
                var folder = new TextBlock { Text = L10n.Tr("upload.folder"), Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(8, 0, 0, 0) };
                DockPanel.SetDock(folder, Dock.Right);
                row.Children.Add(folder);
            }
            row.Children.Add(new TextBlock { Text = RemoteFileUpload.LocalName(paths[i]), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = paths[i] });
            files.Children.Add(row);
        }
        form.Children.Add(EditorForm.Section(L10n.Tr("upload.section.files", paths.Count), new ScrollViewer
        {
            Content = files,
            MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        }));

        // Where they go.
        var destination = new StackPanel();
        destination.Children.Add(EditorForm.Label(L10n.Tr("upload.directory")));
        _useCurrent = SmallButton(L10n.Tr("upload.directory.use_current"), "upload-use-current");
        _useCurrent.IsEnabled = remoteDirectory is not null;
        _useDefault = SmallButton(L10n.Tr("upload.directory.use_default"), "upload-use-default");
        _directory = new TextBox
        {
            Text = remoteDirectory ?? preferences.LastDirectory(profile.Id) ?? RemoteFileUpload.DefaultRemoteDirectory,
            FontFamily = McpLook.Mono,
            Padding = new Thickness(3, 2, 3, 2),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_directory, "upload-directory");
        AutomationProperties.SetName(_directory, L10n.Tr("upload.directory"));
        _useCurrent.Click += (_, _) => _directory.Text = remoteDirectory ?? _directory.Text;
        _useDefault.Click += (_, _) => _directory.Text = RemoteFileUpload.DefaultRemoteDirectory;
        var directoryRow = new DockPanel();
        DockPanel.SetDock(_useDefault, Dock.Right);
        directoryRow.Children.Add(_useDefault);
        DockPanel.SetDock(_useCurrent, Dock.Right);
        directoryRow.Children.Add(_useCurrent);
        directoryRow.Children.Add(_directory);
        destination.Children.Add(directoryRow);
        var note = Caption(L10n.Tr(remoteDirectory is null ? "upload.directory.no_osc7" : "upload.directory.collision_note"));
        if (remoteDirectory is null) note.ToolTip = L10n.Tr("upload.directory.osc7_help");
        destination.Children.Add(note);
        destination.Children.Add(Caption(L10n.Tr("upload.windows.login_note")));

        // What to do with the paths.
        var afterRow = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        var saved = preferences.AfterAction;
        foreach (var action in AfterUploadActions.All)
        {
            var choice = new RadioButton
            {
                Content = L10n.Tr(action.TitleKey()),
                GroupName = "upload-after",
                IsChecked = action == saved,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(choice, $"upload-after-{action.RawValue()}");
            _actions[action] = choice;
            choices.Children.Add(choice);
        }
        DockPanel.SetDock(choices, Dock.Right);
        afterRow.Children.Add(choices);
        afterRow.Children.Add(new TextBlock { Text = L10n.Tr("upload.after"), VerticalAlignment = VerticalAlignment.Center });
        destination.Children.Add(afterRow);
        form.Children.Add(EditorForm.Section(L10n.Tr("upload.section.destination"), destination));

        if (!controller.Status.IsActive)
        {
            form.Children.Add(new TextBlock
            {
                Text = "⚠ " + L10n.Tr("upload.warning.not_connected"),
                Foreground = Brushes.DarkOrange,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            });
        }
        AutomationProperties.SetAutomationId(_progress, "upload-progress");
        form.Children.Add(_progress);
        AutomationProperties.SetAutomationId(_error, "upload-error");

        var cancel = EditorForm.Button(L10n.Tr("common.cancel"), "upload-cancel", isCancel: true);
        _start = EditorForm.Button(L10n.Tr("upload.start"), "upload-start", isDefault: true);
        _start.Click += (_, _) => Start();
        Content = EditorForm.Layout(L10n.Tr("upload.title"), form, _error, cancel, _start);
        Loaded += (_, _) =>
        {
            _directory.Focus();
            _directory.SelectAll();
        };
        _trace($"upload window open files={paths.Count} directory={_directory.Text} current={remoteDirectory ?? "none"}");
    }

    /// <summary>What the window types into the terminal once the dialog closed after an upload; null for nothing.</summary>
    public string? PasteText { get; private set; }

    private bool IsUploading => _upload is not null;

    private static Button SmallButton(string text, string automationId)
    {
        var button = new Button { Content = text, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
        AutomationProperties.SetAutomationId(button, automationId);
        return button;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        Foreground = Brushes.Gray,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 6, 0, 0),
    };

    private AfterUploadAction SelectedAction() =>
        _actions.FirstOrDefault(pair => pair.Value.IsChecked == true).Key;

    private async void Start()
    {
        if (IsUploading) return;
        var directory = _directory.Text.Trim();
        var action = SelectedAction();
        _preferences.AfterAction = action;
        _preferences.SetLastDirectory(directory, _profile.Id);
        _error.Text = "";
        foreach (var mark in _marks) SetMark(mark, done: false);
        using var upload = new CancellationTokenSource();
        _upload = upload;
        SetUploading(true);
        ShowProgress(0);
        _trace($"upload start files={_paths.Count} directory={directory} after={action.RawValue()}");
        try
        {
            var connection = RemoteFileUpload.Connection.ForProfile(_profile);
            var progress = new Progress<int>(ShowProgress);
            var remotePaths = await RemoteFileUploader.ForTerminals()
                .UploadAsync(_paths, directory, connection, ((IProgress<int>)progress).Report, upload.Token);
            Finish(remotePaths, action);
        }
        catch (OperationCanceledException)
        {
            _trace("upload cancelled");
        }
        catch (RemoteUploadException e)
        {
            _trace($"upload failed: {e.Error} {e.Message.ReplaceLineEndings(" | ")}");
            _error.Text = e.Message;
            _start.Content = L10n.Tr("upload.retry");
        }
        finally
        {
            _upload = null;
            if (IsLoaded) SetUploading(false);
        }
    }

    private void ShowProgress(int copied)
    {
        for (var i = 0; i < _marks.Count; i++) SetMark(_marks[i], done: i < copied);
        _progress.Text = L10n.Tr("upload.progress", Math.Min(copied + 1, _paths.Count), _paths.Count);
        if (copied > 0) _trace($"upload copied {copied}/{_paths.Count}");
    }

    private static void SetMark(TextBlock mark, bool done)
    {
        mark.Text = done ? "✓" : "•";
        mark.Foreground = done ? Brushes.SeaGreen : Brushes.Gray;
        AutomationProperties.SetName(mark, done ? "done" : "waiting");
    }

    private void SetUploading(bool uploading)
    {
        _start.IsEnabled = !uploading;
        _directory.IsEnabled = !uploading;
        _useCurrent.IsEnabled = !uploading && RemoteFileUpload.DirectoryFromReport(_controller.Engine.WorkingDirectoryUri) is not null;
        _useDefault.IsEnabled = !uploading;
        foreach (var choice in _actions.Values) choice.IsEnabled = !uploading;
        _progress.Visibility = uploading ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Finish(IReadOnlyList<string> remotePaths, AfterUploadAction action)
    {
        var text = RemoteFileUpload.PasteText(remotePaths);
        if (action.Copies())
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (ExternalException e)
            {
                // Another program holds the clipboard; the paths are still typed when asked for.
                _trace($"upload clipboard busy: {e.Message}");
            }
        }
        // A trailing space lets the prompt go on after the paths, as on macOS.
        if (action.Pastes()) PasteText = text + " ";
        _trace($"upload done after={action.RawValue()} paths={text}");
        DialogResult = true;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        // Closing stops an upload under way, with the scp it runs.
        _upload?.Cancel();
    }
}
