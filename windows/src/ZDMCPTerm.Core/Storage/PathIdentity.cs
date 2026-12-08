using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ZDMCPTerm.Core.Storage;

/// <summary>
/// Decides whether two paths name the same file, for the check that keeps exports from overwriting the app's own
/// files. Windows has many spellings of one file: either slash, <c>..</c>, any letter case, trailing dots and
/// spaces, <c>\\?\</c> and <c>\\.\</c> prefixes, named streams (<c>file::$DATA</c>), 8.3 short names, links.
/// </summary>
public static partial class PathIdentity
{
    /// <summary>A full path that two string spellings of one location share (compare it ignoring case).</summary>
    public static string Normalize(string path)
    {
        if (!OperatingSystem.IsWindows()) return Path.GetFullPath(path);

        var value = path.Replace('/', '\\');
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) value = @"\\" + value[8..];
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal) || value.StartsWith(@"\\.\", StringComparison.Ordinal)) value = value[4..];

        // Resolves "." and "..", and drops the trailing dots and spaces Windows ignores.
        value = Path.GetFullPath(value);

        // A named stream of a file is part of that file.
        var name = Path.GetFileName(value);
        var colon = name.IndexOf(':');
        if (colon >= 0) value = value[..(value.Length - name.Length + colon)];
        return value.TrimEnd('.', ' ');
    }

    public static bool SameSpelling(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether two existing paths are one file: same volume and file index on Windows (so short names, case,
    /// links and hard links all match), same resolved path elsewhere. False when either does not exist.
    /// </summary>
    public static bool SameFile(string a, string b)
    {
        if (!File.Exists(a) || !File.Exists(b)) return false;
        if (OperatingSystem.IsWindows())
        {
            return WindowsFileId(a) is { } first && WindowsFileId(b) is { } second && first == second;
        }
        return UnixRealPath(a) is { } realA && realA == UnixRealPath(b);
    }

    [SupportedOSPlatform("windows")]
    private static (uint Volume, ulong Index)? WindowsFileId(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info)
                ? (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? UnixRealPath(string path)
    {
        var resolved = realpath(path, 0);
        if (resolved == 0) return null;
        try
        {
            return Marshal.PtrToStringUTF8(resolved);
        }
        finally
        {
            free(resolved);
        }
    }

    // FILETIME members are pairs of DWORDs, so the struct is 4-byte packed.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public ulong CreationTime;
        public ulong LastAccessTime;
        public ulong LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [SupportedOSPlatform("windows")]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint realpath(string path, nint resolved);

    [LibraryImport("libc")]
    private static partial void free(nint pointer);
}
