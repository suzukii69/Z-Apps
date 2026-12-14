using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SyncSamurai.Core;

/// <summary>
/// Spots folders on drives that can be unplugged, so a new job can be offered the portable "[LABEL]:\folder" form
/// (see <see cref="VolumePath"/>) that still works when Windows gives the drive another letter.
/// </summary>
public static class PortableDrives
{
    public sealed record Drive(string Root, string Label, bool Portable);

    /// <summary>Test hook. Null uses the real drives.</summary>
    public static Func<IReadOnlyList<Drive>>? ListOverride { get; set; }

    /// <summary>
    /// The portable form of a folder such as "Q:\Backups", or null when there is nothing to offer: the drive stays put,
    /// has no volume name, shares its name with another drive (which one would be meant?) or the path is already portable.
    /// </summary>
    public static string? FormOf(string path)
    {
        if (path is not [var letter, ':', '\\', ..]) return null;
        var drives = (ListOverride ?? List)();
        var drive = drives.FirstOrDefault(d => d.Root.StartsWith($"{letter}:", StringComparison.OrdinalIgnoreCase));
        if (drive is not { Portable: true, Label.Length: > 0 }) return null;
        if (drives.Count(d => d.Label.Equals(drive.Label, StringComparison.OrdinalIgnoreCase)) != 1) return null;
        string portable = $@"[{drive.Label}]:\{path[3..]}";
        return VolumePath.IsLabelPath(portable, out _) ? portable : null;
    }

    private static IReadOnlyList<Drive> List()
    {
        string system = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
        var list = new List<Drive>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable) || !d.IsReady) continue;
                string root = d.RootDirectory.FullName;
                bool portable = !root.Equals(system, StringComparison.OrdinalIgnoreCase)
                    && (d.DriveType == DriveType.Removable || IsPluggedIn(root));
                list.Add(new Drive(root, d.VolumeLabel, portable));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return list;
    }

    // Many external hard drives call themselves fixed disks, so the way they are connected decides.
    private const int Bus1394 = 4, BusUsb = 7, BusSd = 12, BusMmc = 13;

    private static bool IsPluggedIn(string root)
    {
        if (!OperatingSystem.IsWindows()) return false;
        // No access rights are asked for, which is enough to ask what a drive is and needs no administrator.
        using var volume = CreateFile(@"\\.\" + root.TrimEnd('\\'), 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (volume.IsInvalid) return false;
        const uint queryProperty = 0x002D1400; // IOCTL_STORAGE_QUERY_PROPERTY
        var query = new byte[12];              // the device's own description
        var answer = new byte[1024];
        if (!DeviceIoControl(volume, queryProperty, query, query.Length, answer, answer.Length, out int length, IntPtr.Zero) || length < 32)
            return false;
        return BitConverter.ToInt32(answer, 28) is Bus1394 or BusUsb or BusSd or BusMmc;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
