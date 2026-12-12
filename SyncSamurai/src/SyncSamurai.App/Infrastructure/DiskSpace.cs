using System.IO;
using System.Runtime.InteropServices;

namespace SyncSamurai.App.Infrastructure;

/// <summary>Free/total space for any folder path, including UNC paths to a NAS (DriveInfo can't do those).</summary>
public static class DiskSpace
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable,
        out ulong totalBytes, out ulong totalFreeBytes);

    public static (long Free, long Total)? Get(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            path = Core.VolumePath.TryResolve(path) ?? "";
            if (path.Length == 0 || !Directory.Exists(path)) return null;
            string dir = path.EndsWith('\\') ? path : path + "\\";
            return GetDiskFreeSpaceEx(dir, out ulong free, out ulong total, out _) ? ((long)free, (long)total) : null;
        }
        catch
        {
            return null;
        }
    }
}

public static class Fmt
{
    public static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b:N0} B" : $"{v:N2} {u[i]}";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
}
