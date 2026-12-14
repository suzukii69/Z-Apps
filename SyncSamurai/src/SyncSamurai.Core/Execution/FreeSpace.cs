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

    /// <summary>Tests can pretend a drive has this size and room; null for a folder means "ask the drive".</summary>
    public static Func<string, (long Free, long Total)?>? VolumeOverride { get; set; }

    /// <summary>Bytes available to this user (quotas included), or null if unknown.</summary>
    public static long? Available(string folder) => Override is { } o ? o(folder) : Volume(folder)?.Free;

    /// <summary>Room and size of the drive or share a folder is on, or null if unknown.</summary>
    public static (long Free, long Total)? Volume(string folder)
    {
        if (VolumeOverride?.Invoke(folder) is { } pretend) return pretend;
        if (Override is not null) return null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                string dir = folder.EndsWith('\\') ? folder : folder + "\\";
                return GetDiskFreeSpaceEx(dir, out ulong free, out ulong total, out _)
                    ? ((long)Math.Min(free, long.MaxValue), (long)Math.Min(total, long.MaxValue)) : null;
            }
            var drive = new DriveInfo(folder);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch { return null; }
    }
}
