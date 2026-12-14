using System.Text.RegularExpressions;

namespace SyncSamurai.Core;

/// <summary>
/// Folders on removable or external drives can be written by the drive's volume label instead of its letter:
/// <c>[MYDRIVE]:\Backups</c> means "the Backups folder on whichever drive is labelled MYDRIVE right now".
/// The job keeps working when Windows gives the USB drive a different letter. When no drive with that label is
/// connected, the folder counts as unreachable (automatic runs wait for it, like an unplugged drive).
/// </summary>
public static partial class VolumePath
{
    [GeneratedRegex(@"^\[(?<label>[^\]\\/:*?""<>|]{1,32})\]:(?<rest>[\\/].*)?$")]
    private static partial Regex LabelPath();

    /// <summary>Test hook: label → drive root ("E:\"). Null uses the real drives.</summary>
    public static Func<string, string?>? FindOverride { get; set; }

    public static bool IsLabelPath(string path, out string label)
    {
        var m = LabelPath().Match(path ?? "");
        label = m.Success ? m.Groups["label"].Value : "";
        return m.Success;
    }

    /// <summary>Turns "[LABEL]:\rest" into "E:\rest". Other paths come back unchanged; an unknown label gives null.</summary>
    public static string? TryResolve(string path)
    {
        var m = LabelPath().Match(path ?? "");
        if (!m.Success) return path;
        string? root = (FindOverride ?? FindDrive)(m.Groups["label"].Value);
        if (root is null) return null;
        string rest = m.Groups["rest"].Value.TrimStart('\\', '/');
        return rest.Length == 0 ? root : Path.Combine(root, rest);
    }

    /// <summary>Like <see cref="TryResolve"/>, but explains a missing drive.</summary>
    public static string Resolve(string path) =>
        TryResolve(path) ?? throw new DirectoryNotFoundException(
            IsLabelPath(path, out var label) ? $"No drive labelled '{label}' is connected." : $"Folder not found: {path}");

    /// <summary>
    /// The drive's volume label, or null if it isn't ready. A network drive that doesn't answer within a second counts
    /// as not ready: Windows can take 20 seconds to give up on a disconnected one, and the screen mustn't wait for that.
    /// </summary>
    public static string? LabelOf(DriveInfo d)
    {
        if (d.DriveType != DriveType.Network) return ReadLabel(d);
        var asked = Task.Run(() => ReadLabel(d));
        return asked.Wait(TimeSpan.FromSeconds(1)) ? asked.Result : null;
    }

    private static string? ReadLabel(DriveInfo d)
    {
        try { return d.IsReady ? d.VolumeLabel : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // Drives of this PC first: a network drive is only asked when none of them has the label.
    private static string? FindDrive(string label) =>
        DriveInfo.GetDrives().OrderBy(d => d.DriveType == DriveType.Network)
            .FirstOrDefault(d => string.Equals(LabelOf(d), label, StringComparison.OrdinalIgnoreCase))?.RootDirectory.FullName;
}
