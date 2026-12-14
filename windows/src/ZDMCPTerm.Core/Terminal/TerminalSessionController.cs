using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Text;
using ZDMCPTerm.Core.Threading;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// One live terminal session of the app: a tab or split pane. Port of the macOS <c>GhosttySessionController</c>
/// without its view. The terminal engine and the output buffer last as long as the session; the program in its
/// pseudoconsole is replaced on each restart. The view draws <see cref="Engine"/> and sends typing to
/// <see cref="SendUserInput"/>.
/// </summary>
/// <remarks>
/// <para>Belongs to the UI thread (see <see cref="ThreadAffinity"/>). The program's output feeds the buffer and the
/// engine on the reader thread; status changes are posted to the UI thread, which checks the program is still the
/// current one when they run. <see cref="Changed"/> is raised on the UI thread.</para>
/// <para>Restarting differs from macOS. A new pseudoconsole assumes an empty screen with the cursor at the top and
/// redraws by position, so it would overwrite what the old program left. Before starting one, the engine leaves the
/// alternate screen, turns off the modes the old program set (mouse reporting, bracketed paste, application keys),
/// and scrolls the old screen into the scrollback. The new program starts on an empty screen; the old output and
/// the notices are above it in the scrollback and in the output buffer.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class TerminalSessionController : IDisposable
{
    public const int DefaultCols = 100;
    public const int DefaultRows = 32;

    /// <summary>Modes a program can leave on that would change how keys, the mouse and pastes reach the next one.</summary>
    private const string ModeReset =
        "\e[?1000l\e[?1002l\e[?1003l\e[?1005l\e[?1006l\e[?1015l\e[?2004l\e[?1004l\e[?1l\e>\e[?25h\e[0m\e[r\e[?6l\e[?7h\e[4l";

    private readonly ThreadAffinity _thread;
    private readonly Action<Guid, byte[]>? _onUserKeystroke;
    private readonly Action<Guid>? _onFocusRequested;
    private ConPtyProcess? _process;
    private Action<byte[]>? _replyHandler;
    private ProcessLifecycleToken? _token;
    private int _activityPending;
    private volatile bool _establishedSeen;
    private bool _disposed;

    internal TerminalSessionController(
        ThreadAffinity thread,
        Guid sessionId,
        int sessionIndex,
        TerminalProfile profile,
        ConPtyFlavor flavor,
        Action<Guid, byte[]>? onUserKeystroke,
        Action<Guid>? onFocusRequested)
    {
        _thread = thread;
        SessionId = sessionId;
        ProfileId = profile.Id;
        SessionIndex = sessionIndex;
        ProfileName = profile.UniqueName;
        Flavor = flavor;
        _onUserKeystroke = onUserKeystroke;
        _onFocusRequested = onFocusRequested;
        Engine = new TerminalEngine(DefaultCols, DefaultRows);
        Engine.TitleChanged += () => _thread.Post(UpdateDynamicTitle);
    }

    public Guid SessionId { get; }

    public Guid ProfileId { get; }

    public int SessionIndex { get; }

    public string ProfileName { get; private set; }

    public TerminalSessionStatus Status { get; private set; } = new TerminalSessionStatus.Idle();

    /// <summary>The title the program set (OSC 0/2), trimmed; <c>null</c> when it set none or a blank one.</summary>
    public string? DynamicTitle { get; private set; }

    /// <summary>The tab title the user set for this session; <c>null</c> shows the default title.</summary>
    public string? CustomTitle { get; private set; }

    public int Cols { get; private set; } = DefaultCols;

    public int Rows { get; private set; } = DefaultRows;

    public int? LastExitCode { get; private set; }

    public bool HasUnreadActivity { get; private set; }

    public bool IsAutoReconnecting { get; private set; }

    public int ReconnectAttempt { get; private set; }

    public string? ReconnectStatusMessage { get; private set; }

    /// <summary>A view shows this session (the macOS view is in a window), so it counts as open in a tab.</summary>
    public bool IsAttachedToView
    {
        get => _isAttachedToView;
        set
        {
            _thread.Verify();
            if (_isAttachedToView == value) return;
            _isAttachedToView = value;
            OnChanged();
        }
    }

    private bool _isAttachedToView;

    /// <summary>
    /// Pasting an image-only clipboard writes the image to a file and pastes its path. Only local sessions: a path
    /// on this computer means nothing to a program on another host.
    /// </summary>
    public bool PastesClipboardImagesAsFiles { get; private set; }

    /// <summary>Which pseudoconsole new programs get.</summary>
    public ConPtyFlavor Flavor { get; }

    public TerminalEngine Engine { get; }

    /// <summary>Everything the programs wrote and the notices between them: what MCP reads, as on macOS.</summary>
    public OutputRingBuffer OutputBuffer { get; } = new();

    /// <summary>What the program's shell reports about its commands.</summary>
    internal ShellActivityTracker ShellActivity { get; } = new();

    /// <summary>The session's program is <c>ssh</c>.</summary>
    internal bool IsSSH { get; private set; }

    /// <summary>The program a local session's shell runs, if it can be found.</summary>
    internal string? ProgramName => !IsSSH && ProcessId is { } processId ? ConsoleProgram.NameIn(processId) : null;

    public string ShortSessionId => TerminalSessionText.ShortId(SessionId);

    public string DefaultTitle => LiveSessionSummary.DefaultTitle(ProfileName, SessionIndex);

    public string DisplayTitle => CustomTitle ?? DefaultTitle;

    /// <summary>The running program's process id, or <c>null</c>.</summary>
    public int? ProcessId => _process is { HasExited: false } process ? process.ProcessId : null;

    /// <summary>A state the views show changed. Raised on the UI thread.</summary>
    public event Action? Changed;

    /// <summary>The engine has new content to draw. Raised on the reader thread.</summary>
    public event Action? OutputReceived;

    /// <summary>The session is closing and its engine is about to go away: views let go of it now. UI thread.</summary>
    public event Action? Disposing;

    public void UpdateProfileName(string name)
    {
        _thread.Verify();
        if (ProfileName == name) return;
        ProfileName = name;
        OnChanged();
    }

    /// <summary>Blank input or the default title clears the custom title.</summary>
    public void SetCustomTitle(string? title)
    {
        _thread.Verify();
        CustomTitle = LiveSessionSummary.NormalizedCustomTitle(title, DefaultTitle);
        OnChanged();
    }

    public void SetReconnectProgress(bool active, int attempt = 0, string? message = null)
    {
        _thread.Verify();
        IsAutoReconnecting = active;
        ReconnectAttempt = attempt;
        ReconnectStatusMessage = message;
        OnChanged();
    }

    /// <summary>A line from the app in the session's output and on its screen, such as a disconnect notice.</summary>
    public void AppendSystemNotice(string message, string ansiColor = "90")
    {
        _thread.Verify();
        var notice = Notice(message, ansiColor);
        OutputBuffer.Append(notice);
        Engine.Feed(notice);
        OutputReceived?.Invoke();
    }

    public LiveSessionSummary Summary()
    {
        _thread.Verify();
        return new LiveSessionSummary(SessionId, ProfileId, SessionIndex, Status, Cols, Rows,
            Status.IsActive || Status.IsDisconnected || IsAttachedToView, CustomTitle);
    }

    /// <summary>Starts the profile's program, unless one is running.</summary>
    /// <exception cref="TerminalSessionException">
    /// The program could not be started; the session is left disconnected (macOS leaves it looking active).
    /// </exception>
    public void Start(TerminalProfile profile, bool isReconnect = false)
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Status.IsActive) return;

        var wasDisconnected = Status.IsDisconnected || isReconnect;
        DetachProcess();
        var token = new ProcessLifecycleToken();
        _token = token;
        _establishedSeen = false;

        var isSSH = profile.Kind == TerminalKind.Ssh;
        Status = isSSH ? new TerminalSessionStatus.Connecting() : new TerminalSessionStatus.Running();
        IsSSH = isSSH;
        LastExitCode = null;
        ProfileName = profile.UniqueName;
        PastesClipboardImagesAsFiles = profile.Kind == TerminalKind.Local;

        if (wasDisconnected) AppendSystemNotice(L10n.Tr("pty.notice.reconnecting"), "36");
        PrepareEngineForNewConsole();

        ConPtyProcess? process = null;
        try
        {
            var spec = SSHCommandBuilder.BuildLaunchSpec(profile);
            var integratedSpec = isSSH ? null : ShellIntegration.Applied(spec);
            ShellActivity.Begin(expectsMarks: integratedSpec is not null);
            var info = ConPtyStartInfo.ForLaunch(integratedSpec ?? spec) with
            {
                Cols = (ushort)Math.Max(20, Cols),
                Rows = (ushort)Math.Max(6, Rows),
                Flavor = Flavor,
            };
            process = new ConPtyProcess(info);
            Wire(process, token, isSSH);
            process.Start();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException
                                       or ArgumentException or InvalidOperationException)
        {
            token.Cancel();
            if (_replyHandler is { } handler) Engine.ReplyToPty -= handler;
            _replyHandler = null;
            process?.Dispose();
            Status = new TerminalSessionStatus.Disconnected(null);
            OnChanged();
            throw new TerminalSessionException(new TerminalSessionError.FailedToStart(e.Message));
        }

        _process = process;
        OnChanged();

        // As on macOS, a moment for the shell to show its prompt first.
        if (SwiftText.Trim(profile.StartupCommand ?? "") is { Length: > 0 } startup) _ = _thread.Run(() => SendStartupCommandAsync(token, startup));
    }

    public void Restart(TerminalProfile profile)
    {
        Stop();
        Start(profile, isReconnect: true);
    }

    /// <summary>Ends the program. An active session becomes idle; a disconnected one stays disconnected.</summary>
    public void Stop()
    {
        _thread.Verify();
        DetachProcess();
        if (Status.IsActive) Status = new TerminalSessionStatus.Idle();
        OnChanged();
    }

    public void MarkRead()
    {
        _thread.Verify();
        if (!HasUnreadActivity) return;
        HasUnreadActivity = false;
        OnChanged();
    }

    /// <summary>The session's view got keyboard focus.</summary>
    public void NotifyFocused()
    {
        _thread.Verify();
        MarkRead();
        _onFocusRequested?.Invoke(SessionId);
    }

    /// <summary>Shows a running session as waiting for an MCP approval, or shows it as it is again.</summary>
    public void SetApprovalWaiting(bool waiting)
    {
        _thread.Verify();
        if (waiting && Status is TerminalSessionStatus.Running)
        {
            Status = new TerminalSessionStatus.AwaitingApproval();
        }
        else if (!waiting && Status is TerminalSessionStatus.AwaitingApproval)
        {
            if (_process is { HasExited: false }) Status = new TerminalSessionStatus.Running();
            else if (LastExitCode is { } code) Status = new TerminalSessionStatus.Disconnected(code);
            else Status = new TerminalSessionStatus.Idle();
        }
        else
        {
            return;
        }
        OnChanged();
    }

    /// <summary>Bytes for the program from MCP, a broadcast or a startup command; not mirrored to a live broadcast.</summary>
    public void SendRaw(ReadOnlySpan<byte> data)
    {
        _thread.Verify();
        _process?.Write(data);
    }

    /// <summary>Bytes the user typed (or pasted) in the session's view.</summary>
    public void SendUserInput(ReadOnlySpan<byte> data)
    {
        _thread.Verify();
        if (data.IsEmpty) return;
        _process?.Write(data);
        _onUserKeystroke?.Invoke(SessionId, data.ToArray());
    }

    /// <summary>
    /// Ctrl+L for the program to redraw its prompt, and an empty output buffer. PowerShell's line editor clears the
    /// screen through the console host, which then agrees with the terminal; cmd.exe has no such key and takes it as
    /// a character of its command line (docs/WINDOWS_PORT.ko.md, 47).
    /// </summary>
    public void ClearScreen()
    {
        _thread.Verify();
        SendRaw([0x0C]);
        OutputBuffer.Clear();
    }

    /// <summary>The view's grid changed size.</summary>
    public void Resize(int cols, int rows)
    {
        _thread.Verify();
        cols = Math.Clamp(cols, 1, ushort.MaxValue);
        rows = Math.Clamp(rows, 1, ushort.MaxValue);
        if (cols == Cols && rows == Rows) return;
        Cols = cols;
        Rows = rows;
        Engine.Resize((ushort)cols, (ushort)rows);
        _process?.Resize((ushort)cols, (ushort)rows);
        OnChanged();
    }

    /// <summary>
    /// What <c>read_terminal_screen</c> returns: the visible rows without trailing blanks, or the last lines of the
    /// output when more lines than rows are asked for and they are longer; the output buffer when ANSI codes are
    /// asked for or the screen is blank.
    /// </summary>
    public TerminalScreenSnapshot ReadScreenSnapshot(int maxLines, bool includeANSI)
    {
        _thread.Verify();
        string text;
        var viewport = includeANSI ? null : Engine.ReadViewportText();
        if (viewport is not null && SwiftText.Trim(viewport).Length > 0)
        {
            var lines = viewport.Split('\n').Select(TrimTrailingWhitespace).ToList();
            var last = lines.Count - 1;
            while (last >= 0 && lines[last].Length == 0) last--;
            var cleanViewport = last >= 0 ? string.Join('\n', lines.Take(last + 1)) : "";
            if (maxLines > Rows)
            {
                var history = OutputBuffer.TailLines(maxLines, stripANSI: true);
                text = SwiftText.Count(history) > SwiftText.Count(cleanViewport) ? history : cleanViewport;
            }
            else
            {
                text = cleanViewport;
            }
        }
        else
        {
            text = OutputBuffer.TailLines(maxLines, stripANSI: !includeANSI);
        }
        return new TerminalScreenSnapshot(text, Cols, Rows, Status, OutputBuffer.LatestSeq);
    }

    /// <summary>Ends the program and frees the engine, after telling views to let go of it.</summary>
    public void Dispose()
    {
        _thread.Verify();
        if (_disposed) return;
        DetachProcess();
        if (Status.IsActive) Status = new TerminalSessionStatus.Idle();
        _disposed = true;
        Disposing?.Invoke();
        Engine.Dispose();
    }

    // ---- The program ----

    private void Wire(ConPtyProcess process, ProcessLifecycleToken token, bool isSSH)
    {
        // Write only queues, so answering from inside Feed (on the reader thread) cannot block it.
        Action<byte[]> reply = data => process.Write(data);
        _replyHandler = reply;
        Engine.ReplyToPty += reply;

        process.Output += data =>
        {
            if (token.IsCancelled) return;
            ShellActivity.Consume(data);
            OutputBuffer.Append(data);
            Engine.Feed(data);
            if (!isSSH || SSHConnectionStateDetector.HasEstablishedSession(data)) _establishedSeen = true;
            OutputReceived?.Invoke();
            PostActivity(token);
        };

        // Raised after the reader has delivered the last output, so the notice comes after it.
        process.Exited += code =>
        {
            Engine.ReplyToPty -= reply;
            if (token.IsCancelled) return;
            ResetModesKeepingCursor();
            var notice = Notice(L10n.Tr("pty.notice.disconnected_windows", code), "90");
            OutputBuffer.Append(notice);
            Engine.Feed(notice);
            OutputReceived?.Invoke();
            _thread.Post(() =>
            {
                if (token.IsCancelled) return;
                LastExitCode = code;
                Status = new TerminalSessionStatus.Disconnected(code);
                OnChanged();
            });
        };
    }

    /// <summary>One posted update for any number of output chunks, so a flood does not fill the UI thread's queue.</summary>
    private void PostActivity(ProcessLifecycleToken token)
    {
        if (Interlocked.Exchange(ref _activityPending, 1) == 1) return;
        _thread.Post(() =>
        {
            Volatile.Write(ref _activityPending, 0);
            if (token.IsCancelled || _disposed) return;
            var changed = false;
            if (Status is TerminalSessionStatus.Connecting && _establishedSeen)
            {
                Status = new TerminalSessionStatus.Running();
                changed = true;
            }
            if (!HasUnreadActivity)
            {
                HasUnreadActivity = true;
                changed = true;
            }
            if (changed) OnChanged();
        });
    }

    private async Task SendStartupCommandAsync(ProcessLifecycleToken token, string startup)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(350));
        if (token.IsCancelled || _disposed) return;
        SendRaw(Encoding.UTF8.GetBytes(ConsoleLineEnds.EnterForLineFeeds(startup) + "\r"));
    }

    /// <summary>Silences the current program's callbacks and ends it (waiting for its reader), if there is one.</summary>
    private void DetachProcess()
    {
        _token?.Cancel();
        _token = null;
        var process = _process;
        _process = null;
        if (_replyHandler is { } handler) Engine.ReplyToPty -= handler;
        _replyHandler = null;
        process?.Dispose();
    }

    /// <summary>
    /// Leaves the alternate screen and turns off the modes a program set, keeping the cursor where it is (leaving
    /// the alternate screen restores the cursor saved on entering it; resetting the margins and origin mode homes
    /// it, so it is put back).
    /// </summary>
    private void ResetModesKeepingCursor()
    {
        foreach (var mode in (ushort[])[1049, 1047, 47])
        {
            if (Engine.IsModeEnabled(mode)) Engine.Feed(Encoding.ASCII.GetBytes($"\e[?{mode.ToString(CultureInfo.InvariantCulture)}l"));
        }
        var (x, y) = Engine.Cursor;
        Engine.Feed(Encoding.ASCII.GetBytes(ModeReset + CursorPosition(x, y)));
    }

    /// <summary>
    /// Puts the engine in the state a new pseudoconsole assumes: no modes, an empty screen and the cursor at the
    /// top. The rows down to the cursor go to the scrollback; anything below it is the old program's and is erased.
    /// </summary>
    private void PrepareEngineForNewConsole()
    {
        ResetModesKeepingCursor();
        Engine.Feed("\e[J"u8);
        var (x, y) = Engine.Cursor;
        var used = y + (x > 0 ? 1 : 0);
        if (used == 0) return;
        var (_, rows) = Engine.Size;
        Engine.Feed(Encoding.ASCII.GetBytes(CursorPosition(0, rows - 1) + new string('\n', used) + "\e[H"));
        OutputReceived?.Invoke();
    }

    private static string CursorPosition(int x, int y) =>
        $"\e[{(y + 1).ToString(CultureInfo.InvariantCulture)};{(x + 1).ToString(CultureInfo.InvariantCulture)}H";

    private static byte[] Notice(string message, string ansiColor) =>
        Encoding.UTF8.GetBytes($"\r\n\e[{ansiColor}m[zdmcpterm: {message}]\e[0m\r\n");

    private void UpdateDynamicTitle()
    {
        if (_disposed) return;
        var title = SwiftText.Trim(Engine.Title);
        var value = title.Length == 0 ? null : title;
        if (value == DynamicTitle) return;
        DynamicTitle = value;
        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke();

    /// <summary>The regular expression <c>\s+$</c> the macOS app removes from each line (ICU <c>\s</c> is White_Space).</summary>
    private static string TrimTrailingWhitespace(string line)
    {
        var end = line.Length;
        while (end > 0 && Rune.DecodeLastFromUtf16(line.AsSpan(0, end), out var rune, out var used) == System.Buffers.OperationStatus.Done
               && Rune.IsWhiteSpace(rune))
        {
            end -= used;
        }
        return end == line.Length ? line : line[..end];
    }
}
