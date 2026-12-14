using System.Runtime.Versioning;
using ZDMCPTerm.Core.Native;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// The name of the program a session's shell runs, for a busy session. Windows does not record which process of a
/// console is in the foreground, so this follows the process tree: the newest child of the shell and, while that is a
/// shell itself (Git's <c>bin\bash.exe</c> starts another bash), its newest child.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class ConsoleProgram
{
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "cmd", "powershell", "pwsh", "bash", "sh", "zsh", "fish" };

    /// <summary>The name without <c>.exe</c>, as macOS shows it, or null when the shell runs no other program.</summary>
    public static string? NameIn(int shellProcessId)
    {
        var children = Children();
        string? name = null;
        var parent = (uint)shellProcessId;
        HashSet<uint> seen = [parent];
        while (children[parent].Where(child => !seen.Contains(child.Id)).ToList() is { Count: > 0 } candidates)
        {
            var newest = candidates.MaxBy(child => StartTime(child.Id));
            name = newest.Name;
            parent = newest.Id;
            seen.Add(parent);
            if (!Shells.Contains(name)) break;
        }
        return name;
    }

    private static ILookup<uint, (uint Id, string Name)> Children()
    {
        List<(uint Parent, uint Id, string Name)> processes = [];
        var snapshot = Win32.CreateToolhelp32Snapshot(Win32.TH32CS_SNAPPROCESS, 0);
        if (snapshot != Win32.INVALID_HANDLE_VALUE)
        {
            try
            {
                var entry = new Win32.ProcessEntry32W { Size = (uint)sizeof(Win32.ProcessEntry32W) };
                for (var more = Win32.Process32First(snapshot, &entry); more; more = Win32.Process32Next(snapshot, &entry))
                {
                    var name = Path.GetFileNameWithoutExtension(new string(entry.ExeFile));
                    if (!name.Equals("conhost", StringComparison.OrdinalIgnoreCase)) processes.Add((entry.ParentProcessId, entry.ProcessId, name));
                }
            }
            finally
            {
                Win32.CloseHandle(snapshot);
            }
        }
        return processes.ToLookup(process => process.Parent, process => (process.Id, process.Name));
    }

    private static long StartTime(uint processId)
    {
        var process = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, inheritHandle: false, processId);
        if (process == 0) return 0;
        try
        {
            return Win32.GetProcessTimes(process, out var created, out _, out _, out _) ? created : 0;
        }
        finally
        {
            Win32.CloseHandle(process);
        }
    }
}
