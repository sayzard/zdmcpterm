using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using ZDMCPTerm.Core.Native;
using ZDMCPTerm.Core.SSH;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>Which ConPTY implementation hosts the console.</summary>
public enum ConPtyFlavor
{
    /// <summary>The bundled conpty.dll + OpenConsole.exe, falling back to the inbox one if it cannot start.</summary>
    Auto,

    /// <summary>Only the bundled conpty.dll + OpenConsole.exe (Microsoft.Windows.Console.ConPTY package).</summary>
    Bundled,

    /// <summary>Only the conhost.exe that ships with Windows (kernel32 <c>CreatePseudoConsole</c>).</summary>
    Inbox,
}

public sealed record ConPtyStartInfo(string CommandLine)
{
    public string? WorkingDirectory { get; init; }

    /// <summary>Variables to set (or, with a null value, remove) on top of this process's environment.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    public ushort Cols { get; init; } = 80;
    public ushort Rows { get; init; } = 24;
    public ConPtyFlavor Flavor { get; init; } = ConPtyFlavor.Auto;

    /// <summary>
    /// The start info that runs <paramref name="spec"/>: its executable (an absolute path) and arguments as one
    /// command line, its working directory, and exactly its environment: variables of this process that the spec
    /// leaves out are removed.
    /// </summary>
    public static ConPtyStartInfo ForLaunch(ProcessLaunchSpec spec)
    {
        var environment = new Dictionary<string, string?>(ExecutablePath.PathComparer);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name) environment[name] = null;
        }
        foreach (var (name, value) in spec.Environment) environment[name] = value;
        return new ConPtyStartInfo(WindowsCommandLine.Build(spec.Executable, spec.Arguments))
        {
            WorkingDirectory = spec.WorkingDirectory,
            Environment = environment,
        };
    }
}

public delegate void PtyOutputHandler(ReadOnlySpan<byte> data);

/// <summary>
/// A program running in a Windows pseudoconsole: the Windows counterpart of the macOS app's
/// <c>CPTYHelper</c> (forkpty). Bytes written go to the program as keyboard input; what the program draws
/// comes back as VT output through <see cref="Output"/>.
/// </summary>
/// <remarks>
/// <para>Threads: a reader drains the output pipe and raises <see cref="Output"/>; a writer sends queued
/// input, so <see cref="Write"/> never blocks (a reply written from inside an <see cref="Output"/> handler
/// cannot deadlock against a full pipe); a watcher waits for the program to exit, closes the
/// pseudoconsole, waits for the last output and then raises <see cref="Exited"/>.</para>
/// <para>The program runs in a job object that kills its whole process tree when this object is disposed
/// or when zdmcpterm itself exits.</para>
/// <para><see cref="Output"/> handlers must not block on the thread that calls <see cref="Dispose"/>:
/// before Windows 11 24H2, closing a pseudoconsole waits until its output has been read.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed unsafe class ConPtyProcess : IDisposable
{
    private const int StateNew = 0;
    private const int StateRunning = 1;
    private const int StateDisposed = 2;
    private static readonly TimeSpan ThreadJoinTimeout = TimeSpan.FromSeconds(5);

    private readonly ConPtyStartInfo _info;
    private readonly Lock _consoleGate = new();
    private readonly BlockingCollection<byte[]> _input = new();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SafeFileHandle? _inputWrite;
    private SafeFileHandle? _outputRead;
    private nint _pseudoConsole;
    private nint _process;
    private nint _job;
    private Thread? _reader;
    private Thread? _writer;
    private Thread? _watcher;
    private int _state;

    public ConPtyProcess(ConPtyStartInfo info)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(info.CommandLine);
        if (info.Cols == 0 || info.Rows == 0) throw new ArgumentOutOfRangeException(nameof(info), "Cols and Rows must be positive");
        _info = info;
    }

    /// <summary>VT output from the program. Raised on the reader thread; the span is valid only during the call.</summary>
    public event PtyOutputHandler? Output;

    /// <summary>The program exited and its last output has been delivered. Raised once, on the watcher thread.</summary>
    public event Action<int>? Exited;

    public int ProcessId { get; private set; }

    /// <summary>True when the bundled conpty.dll + OpenConsole.exe hosts the console.</summary>
    public bool UsesBundledConPty { get; private set; }

    /// <summary>Why <see cref="ConPtyFlavor.Auto"/> fell back to the inbox ConPTY, or null.</summary>
    public string? BundledFallbackReason { get; private set; }

    /// <summary>Completes with the exit code once <see cref="Exited"/> has been raised.</summary>
    public Task<int> Completion => _exit.Task;

    public bool HasExited => _exit.Task.IsCompleted;

    public void Start()
    {
        if (Interlocked.CompareExchange(ref _state, StateRunning, StateNew) != StateNew)
            throw new InvalidOperationException("the process was already started or disposed");

        SafeFileHandle? consoleInput = null;
        SafeFileHandle? consoleOutput = null;
        nint attributes = 0;
        try
        {
            if (!Win32.CreatePipe(out consoleInput, out _inputWrite, 0, 0)) throw LastError("CreatePipe (input)");
            if (!Win32.CreatePipe(out _outputRead, out consoleOutput, 0, 0)) throw LastError("CreatePipe (output)");

            var size = new Win32.Coord { X = (short)_info.Cols, Y = (short)_info.Rows };
            _pseudoConsole = CreatePseudoConsole(size, consoleInput, consoleOutput);

            // The pseudoconsole holds its own duplicates of these ends.
            consoleInput.Dispose();
            consoleOutput.Dispose();

            _job = CreateKillOnCloseJob();

            nint attributesSize = 0;
            Win32.InitializeProcThreadAttributeList(0, 2, 0, ref attributesSize);
            attributes = Marshal.AllocHGlobal(attributesSize);
            if (!Win32.InitializeProcThreadAttributeList(attributes, 2, 0, ref attributesSize))
            {
                Marshal.FreeHGlobal(attributes);
                attributes = 0;
                throw LastError("InitializeProcThreadAttributeList");
            }

            // The attribute list points at these values until it is deleted, below in this method.
            var pseudoConsole = _pseudoConsole;
            var job = _job;
            if (!Win32.UpdateProcThreadAttribute(attributes, 0, Win32.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    pseudoConsole, sizeof(nint), 0, 0))
                throw LastError("UpdateProcThreadAttribute (pseudoconsole)");
            if (!Win32.UpdateProcThreadAttribute(attributes, 0, Win32.PROC_THREAD_ATTRIBUTE_JOB_LIST,
                    (nint)(&job), sizeof(nint), 0, 0))
                throw LastError("UpdateProcThreadAttribute (job list)");

            var startup = new Win32.StartupInfoExW();
            startup.StartupInfo.cb = sizeof(Win32.StartupInfoExW);
            // Null std handles: without this the child can pick up this process's redirected handles
            // (for example a test runner's) instead of the pseudoconsole.
            startup.StartupInfo.dwFlags = Win32.STARTF_USESTDHANDLES;
            startup.lpAttributeList = attributes;

            // CreateProcessW may write to the command line buffer.
            var commandLine = (_info.CommandLine + "\0").ToCharArray();
            var environment = _info.Environment is { Count: > 0 } overrides
                ? WindowsCommandLine.BuildEnvironmentBlock(overrides)
                : null;
            Win32.ProcessInformation info;
            fixed (char* commandLinePtr = commandLine)
            fixed (char* environmentPtr = environment)
            {
                if (!Win32.CreateProcess(null, commandLinePtr, 0, 0, false,
                        Win32.EXTENDED_STARTUPINFO_PRESENT | Win32.CREATE_UNICODE_ENVIRONMENT,
                        environmentPtr, _info.WorkingDirectory, ref startup, out info))
                    throw LastError($"CreateProcess ({_info.CommandLine})");
            }
            _process = info.hProcess;
            ProcessId = info.dwProcessId;
            Win32.CloseHandle(info.hThread);
        }
        catch
        {
            consoleInput?.Dispose();
            consoleOutput?.Dispose();
            ReleaseHandles();
            Volatile.Write(ref _state, StateDisposed);
            throw;
        }
        finally
        {
            if (attributes != 0)
            {
                Win32.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
        }

        _reader = StartThread(ReadLoop, "conpty reader");
        _writer = StartThread(WriteLoop, "conpty writer");
        _watcher = StartThread(WatchExit, "conpty exit watcher");
    }

    /// <summary>Queues bytes for the program's input. Ignored once the program has exited or this is disposed.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        try
        {
            _input.TryAdd(data.ToArray());
        }
        catch (InvalidOperationException)
        {
            // Adding was completed or the queue was disposed (ObjectDisposedException): the program is gone.
        }
    }

    public void Resize(ushort cols, ushort rows)
    {
        if (cols == 0 || rows == 0) return;
        var size = new Win32.Coord { X = (short)cols, Y = (short)rows };
        lock (_consoleGate)
        {
            if (_pseudoConsole == 0) return;
            var result = UsesBundledConPty
                ? Win32.ConptyResizePseudoConsole(_pseudoConsole, size)
                : Win32.ResizePseudoConsole(_pseudoConsole, size);
            Marshal.ThrowExceptionForHR(result);
        }
    }

    /// <summary>Ends the program and every process it started.</summary>
    public void Kill(uint exitCode = 1)
    {
        var job = Volatile.Read(ref _job);
        if (job != 0 && !Win32.TerminateJobObject(job, exitCode) && !HasExited)
            throw LastError("TerminateJobObject");
    }

    public void Dispose()
    {
        var previous = Interlocked.Exchange(ref _state, StateDisposed);
        if (previous == StateDisposed) return;
        if (previous == StateNew)
        {
            _input.Dispose();
            return;
        }

        CompleteInput();
        try
        {
            if (!HasExited) Kill();
        }
        catch (Win32Exception error)
        {
            Trace.TraceError($"conpty kill failed: {error.Message}");
        }
        if (_watcher is { } watcher && watcher != Thread.CurrentThread) watcher.Join(ThreadJoinTimeout);
        // Normally the watcher has closed it already; this covers a watcher that timed out.
        ClosePseudoConsole();
        if (_reader is { } reader && reader != Thread.CurrentThread) reader.Join(ThreadJoinTimeout);
        if (_writer is { } writer && writer != Thread.CurrentThread) writer.Join(ThreadJoinTimeout);
        ReleaseHandles();
    }

    /// <summary>
    /// The OpenConsole.exe that the bundled conpty.dll starts. Without it, conpty.dll quietly starts the inbox
    /// conhost.exe instead, so its presence, not the DLL call, decides <see cref="UsesBundledConPty"/>.
    /// </summary>
    /// <remarks>The package ships one per machine architecture (an x64 build also ships arm64\ for ARM64 PCs).</remarks>
    public static string BundledOpenConsolePath => Path.Combine(
        AppContext.BaseDirectory,
        RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            var other => other.ToString().ToLowerInvariant(),
        },
        "OpenConsole.exe");

    private nint CreatePseudoConsole(Win32.Coord size, SafeFileHandle input, SafeFileHandle output)
    {
        if (_info.Flavor != ConPtyFlavor.Inbox && !File.Exists(BundledOpenConsolePath))
        {
            var reason = $"{BundledOpenConsolePath} is missing";
            if (_info.Flavor == ConPtyFlavor.Bundled) throw new FileNotFoundException(reason, BundledOpenConsolePath);
            BundledFallbackReason = reason;
        }
        else if (_info.Flavor != ConPtyFlavor.Inbox)
        {
            try
            {
                Marshal.ThrowExceptionForHR(Win32.ConptyCreatePseudoConsole(size, input, output, 0, out var bundled));
                UsesBundledConPty = true;
                return bundled;
            }
            catch (Exception error) when (_info.Flavor == ConPtyFlavor.Auto)
            {
                BundledFallbackReason = $"{error.GetType().Name}: {error.Message}";
            }
        }

        Marshal.ThrowExceptionForHR(Win32.CreatePseudoConsole(size, input, output, 0, out var inbox));
        UsesBundledConPty = false;
        return inbox;
    }

    private static nint CreateKillOnCloseJob()
    {
        var job = Win32.CreateJobObject(0, null);
        if (job == 0) throw LastError("CreateJobObject");
        var limits = new Win32.JobObjectExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = Win32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!Win32.SetInformationJobObject(job, Win32.JobObjectExtendedLimitInformationClass, &limits,
                (uint)sizeof(Win32.JobObjectExtendedLimitInformation)))
        {
            var error = LastError("SetInformationJobObject");
            Win32.CloseHandle(job);
            throw error;
        }
        return job;
    }

    private void ReadLoop()
    {
        var buffer = new byte[16 * 1024];
        fixed (byte* p = buffer)
        {
            // The pipe breaks when the pseudoconsole closes, after its last output.
            while (Win32.ReadFile(_outputRead!, p, (uint)buffer.Length, out var read, 0) && read > 0)
            {
                try
                {
                    Output?.Invoke(new ReadOnlySpan<byte>(p, (int)read));
                }
                catch (Exception error)
                {
                    Trace.TraceError($"conpty output handler failed: {error}");
                }
            }
        }
    }

    private void WriteLoop()
    {
        try
        {
            foreach (var chunk in _input.GetConsumingEnumerable())
            {
                fixed (byte* p = chunk)
                {
                    var offset = 0;
                    while (offset < chunk.Length)
                    {
                        if (!Win32.WriteFile(_inputWrite!, p + offset, (uint)(chunk.Length - offset), out var written, 0))
                            return; // The pseudoconsole is gone.
                        offset += (int)written;
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void WatchExit()
    {
        Win32.WaitForSingleObject(_process, Win32.INFINITE);
        var exitCode = Win32.GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : -1;

        // Closing the pseudoconsole sends its final frame and then breaks the output pipe, ending the reader.
        CompleteInput();
        ClosePseudoConsole();
        _reader?.Join(ThreadJoinTimeout);

        _exit.TrySetResult(exitCode);
        try
        {
            Exited?.Invoke(exitCode);
        }
        catch (Exception error)
        {
            Trace.TraceError($"conpty exit handler failed: {error}");
        }
    }

    private void CompleteInput()
    {
        try
        {
            _input.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ClosePseudoConsole()
    {
        nint pseudoConsole;
        lock (_consoleGate)
        {
            pseudoConsole = _pseudoConsole;
            _pseudoConsole = 0;
        }
        if (pseudoConsole == 0) return;
        // Outside the gate: before Windows 11 24H2 this waits until the reader has drained the output.
        if (UsesBundledConPty) Win32.ConptyClosePseudoConsole(pseudoConsole);
        else Win32.ClosePseudoConsole(pseudoConsole);
    }

    private void ReleaseHandles()
    {
        ClosePseudoConsole();
        _inputWrite?.Dispose();
        _outputRead?.Dispose();
        var process = Interlocked.Exchange(ref _process, 0);
        if (process != 0) Win32.CloseHandle(process);
        // Closing the job kills whatever is still in it (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE).
        var job = Interlocked.Exchange(ref _job, 0);
        if (job != 0) Win32.CloseHandle(job);
        _input.Dispose();
    }

    private static Thread StartThread(ThreadStart body, string name)
    {
        var thread = new Thread(body) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }

    private static Win32Exception LastError(string what)
    {
        var code = Marshal.GetLastPInvokeError();
        return new Win32Exception(code, $"{what} failed: {new Win32Exception(code).Message}");
    }
}
