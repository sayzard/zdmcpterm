using System.Runtime.Versioning;
using ZDMCPTerm.Core.Native;

namespace ZDMCPTerm.Core.Terminal;

/// <summary>
/// The current directory of a process, such as the shell a terminal session started. Port of the macOS
/// <c>ProcessWorkingDirectory</c> (<c>proc_pidinfo</c>): Windows has no call for it, so this reads the directory the
/// process keeps for itself (<c>RTL_USER_PROCESS_PARAMETERS.CurrentDirectory</c> in its PEB), as Process Explorer does.
/// </summary>
/// <remarks>
/// cmd.exe changes it on <c>cd</c>. PowerShell does not: <c>Set-Location</c> moves only PowerShell's own location,
/// so for PowerShell this is the folder it started in. A 32-bit process under WOW64 keeps the directory in its 32-bit
/// parameters, which this does not read (null). Only a 64-bit app reads it (the app is x64 or ARM64).
/// </remarks>
[SupportedOSPlatform("windows")]
public static unsafe class ProcessWorkingDirectory
{
    /// <summary><c>PEB.ProcessParameters</c> in a 64-bit process.</summary>
    private const int ProcessParametersOffset = 0x20;

    /// <summary><c>RTL_USER_PROCESS_PARAMETERS.CurrentDirectory.DosPath</c> in a 64-bit process.</summary>
    private const int CurrentDirectoryOffset = 0x38;

    /// <summary>The directory, without a trailing <c>\</c> unless it is a root; null when it cannot be read.</summary>
    public static string? PathOf(int processId)
    {
        if (processId <= 0 || !Environment.Is64BitProcess) return null;
        var process = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION | Win32.PROCESS_VM_READ, inheritHandle: false, (uint)processId);
        if (process == 0) return null;
        try
        {
            // IMAGE_FILE_MACHINE_UNKNOWN: not under WOW64 (an x64 program on an ARM64 PC is not WOW64 either).
            if (!Win32.IsWow64Process2(process, out var processMachine, out _) || processMachine != 0) return null;

            Win32.ProcessBasicInformation basic;
            if (Win32.NtQueryInformationProcess(process, Win32.ProcessBasicInformationClass, &basic,
                    (uint)sizeof(Win32.ProcessBasicInformation), out _) != 0 || basic.PebBaseAddress == 0)
            {
                return null;
            }

            nint parameters;
            if (!Read(process, basic.PebBaseAddress + ProcessParametersOffset, &parameters, sizeof(nint)) || parameters == 0) return null;

            Win32.UnicodeString64 path;
            if (!Read(process, parameters + CurrentDirectoryOffset, &path, sizeof(Win32.UnicodeString64))
                || path.Length == 0 || path.Length % 2 != 0 || path.Buffer == 0)
            {
                return null;
            }

            var characters = new char[path.Length / 2];
            fixed (char* buffer = characters)
            {
                if (!Read(process, (nint)path.Buffer, buffer, path.Length)) return null;
            }
            return Path.TrimEndingDirectorySeparator(new string(characters));
        }
        finally
        {
            Win32.CloseHandle(process);
        }
    }

    private static bool Read(nint process, nint address, void* buffer, int size) =>
        Win32.ReadProcessMemory(process, address, buffer, (nuint)size, out var read) && read == (nuint)size;
}
