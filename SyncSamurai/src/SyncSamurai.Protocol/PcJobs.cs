namespace SyncSamurai.Protocol;

/// <summary>
/// A job set up in the SyncSamurai app for one paired computer. The device gets it with its check-in, and only acts on it
/// when its user has allowed jobs from the PC. The PC's folder is never sent: the device names the job, and the PC knows
/// which folder that is.
/// </summary>
/// <param name="Revision">Changes when either folder or the type changes, so the device forgets what it had in step.</param>
public sealed record PcJob(string Id, string Name, string Type, string DevicePath, bool MirrorDeletes, string Revision)
{
    /// <summary>Back up the device's folder to the PC (like a job set up on the device).</summary>
    public const string Backup = "backup";
    /// <summary>Copy the PC's folder to the device.</summary>
    public const string ToDevice = "todevice";
    /// <summary>Keep both folders the same.</summary>
    public const string TwoWay = "twoway";

    public static bool IsType(string? type) => type is Backup or ToDevice or TwoWay;
}

/// <summary>A drive or folder of the device, offered when setting up a job on the PC.</summary>
public sealed record DevicePlace(string Name, string Path, string Kind);

/// <summary>What the device made of a job from the PC: "ready", "declined" (deleted there) or "problem".</summary>
public sealed record PcJobState(string Id, string State, string Message);

public sealed record JobFile(string Path, long Size, long MtimeUnixMs);

/// <summary>The PC folder of a job. <paramref name="Complete"/> is false when some of it couldn't be read.</summary>
public sealed record JobListing(List<JobFile> Files, bool Complete);

public sealed record JobDone(string Summary, bool Problem);

/// <summary>Names used while copying; both ends leave them out of what they compare.</summary>
public static class SyncNames
{
    public const string PartFolder = ".syncsamurai-part";
    public const string TempSuffix = ".ssagent-tmp";

    public static bool IsInternal(string relativePath) =>
        relativePath.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) || relativePath.Split('/').Contains(PartFolder);

    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    /// <summary>A path every system can write as it stands (no ":" that would name a Windows data stream, no "CON").</summary>
    public static bool IsPortable(string relativePath) =>
        Api.IsSafeRelativePath(relativePath) && relativePath.Split('/').All(s =>
            s.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) < 0 && !s.Any(c => c < 32) && !s.EndsWith('.') && !s.EndsWith(' ')
            && !Reserved.Contains(s.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase));

    /// <summary>A folder that files may be copied into and deleted from: not a whole drive, not the system's own.</summary>
    public static string? WhyNotWritable(string path, params string[] alsoOffLimits)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) return "it needs to be a full path";
        string full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        if (string.Equals(full, System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetPathRoot(full) ?? ""), StringComparison.OrdinalIgnoreCase))
            return "pick a folder, not a whole drive";
        var system = OperatingSystem.IsWindows()
            ? new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }
            : ["/etc", "/bin", "/sbin", "/usr", "/boot", "/dev", "/proc", "/sys", "/System", "/Library"];
        string with = full + System.IO.Path.DirectorySeparatorChar;
        foreach (var s in system.Where(s => s.Length > 0))
            if (with.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(s) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return "that folder belongs to the system";
        foreach (var own in alsoOffLimits.Where(s => s.Length > 0).Select(s => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(s)) + System.IO.Path.DirectorySeparatorChar))
            if (with.StartsWith(own, StringComparison.OrdinalIgnoreCase) || own.StartsWith(with, StringComparison.OrdinalIgnoreCase))
                return "it overlaps SyncSamurai Pro's own settings or backup folder";
        return null;
    }
}
