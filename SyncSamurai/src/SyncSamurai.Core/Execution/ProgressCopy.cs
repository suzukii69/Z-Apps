using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SyncSamurai.Core.Execution;

/// <summary>
/// A normal Windows file copy (what File.Copy does: attributes and alternate streams come along, and a NAS can copy on
/// its own side) that also says how many bytes are done, for the percentage on each file.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ProgressCopy
{
    private const uint Continue = 0, Cancel = 1;
    private const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorRequestAborted = 1235;

    private delegate uint Routine(long totalSize, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint reason, IntPtr source, IntPtr destination, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CopyFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(string existing, string target, Routine progress, IntPtr data, IntPtr cancel, uint flags);

    public static void Copy(string from, string to, Action<long> onBytes, CancellationToken ct)
    {
        Routine routine = (_, transferred, _, _, _, _, _, _, _) =>
        {
            if (ct.IsCancellationRequested) return Cancel;
            try { onBytes(transferred); } catch { }   // an exception must not cross back into Windows
            return Continue;
        };
        bool ok = CopyFileEx(Long(from), Long(to), routine, IntPtr.Zero, IntPtr.Zero, 0);
        int error = ok ? 0 : Marshal.GetLastWin32Error();
        GC.KeepAlive(routine);
        if (ok) return;

        if (error == ErrorRequestAborted) ct.ThrowIfCancellationRequested();
        string message = $"{new Win32Exception(error).Message} : '{from}'";
        throw error switch
        {
            ErrorFileNotFound => new FileNotFoundException(message, from),
            ErrorPathNotFound => new DirectoryNotFoundException(message),
            ErrorAccessDenied => new UnauthorizedAccessException(message),
            // The Windows error number is kept, so "file in use" is still recognised.
            _ => new IOException(message, unchecked((int)0x80070000) | error),
        };
    }

    /// <summary>Lets Windows take paths longer than 260 characters.</summary>
    private static string Long(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.Length < 240 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }
}
