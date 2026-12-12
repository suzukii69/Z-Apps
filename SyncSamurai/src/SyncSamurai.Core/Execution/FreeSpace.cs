using System.Runtime.InteropServices;

namespace SyncSamurai.Core.Execution;

/// <summary>Free space for any folder: local drives, mapped drives and UNC shares (\\NAS\share).</summary>
public static class FreeSpace
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForCaller, out ulong total, out ulong totalFree);

    /// <summary>Tests can pretend a drive is nearly full.</summary>
    public static Func<string, long?>? Override { get; set; }

    /// <summary>Bytes available to this user (quotas included), or null if unknown.</summary>
    public static long? Available(string folder)
    {
        if (Override is { } o) return o(folder);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                string dir = folder.EndsWith('\\') ? folder : folder + "\\";
                return GetDiskFreeSpaceEx(dir, out ulong free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
            }
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch { return null; }
    }
}
