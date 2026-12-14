using System.Management;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace SyncSamurai.Core.Execution;

/// <summary>
/// Volume Shadow Copy snapshots, used to read files that another program has locked (and, optionally, to copy a
/// whole job from one moment in time). Creating a snapshot needs administrator rights, which the background
/// service has. Snapshots are made on demand, one per local volume, and deleted when the run ends.
/// Network shares can't be snapshotted from this side.
/// </summary>
public sealed class ShadowCopies : IDisposable
{
    private readonly Dictionary<string, (string Id, string Device)> _byVolume = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly Action<string>? _log;

    public ShadowCopies(Action<string>? log = null) => _log = log;

    public static bool CanCreate
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>The same file as seen inside a snapshot of its volume, or null (with the reason) if that's not possible.</summary>
    public string? MapPath(string fullPath, out string? whyNot)
    {
        whyNot = null;
        if (!OperatingSystem.IsWindows()) { whyNot = "shadow copies are a Windows feature"; return null; }
        string? volume = Path.GetPathRoot(Path.GetFullPath(fullPath));
        if (volume is null || volume.StartsWith(@"\\", StringComparison.Ordinal))
        {
            whyNot = "files on a network share can't be snapshotted from this computer";
            return null;
        }
        if (!CanCreate)
        {
            whyNot = "snapshots need administrator rights (install the SyncSamurai Pro background service to copy locked files)";
            return null;
        }

        lock (_lock)
        {
            if (!_byVolume.TryGetValue(volume, out var snap))
            {
                if (_failed.Contains(volume)) { whyNot = $"no snapshot of {volume} could be made"; return null; }
                try
                {
                    snap = Create(volume);
                    _byVolume[volume] = snap;
                    _log?.Invoke($"Made a shadow copy snapshot of {volume} to read locked files.");
                }
                catch (Exception ex)
                {
                    _failed.Add(volume);
                    whyNot = $"snapshot of {volume} failed: {ex.Message}";
                    _log?.Invoke("Shadow copy " + whyNot);
                    return null;
                }
            }
            return snap.Device + "\\" + Path.GetFullPath(fullPath)[volume.Length..];
        }
    }

    [SupportedOSPlatform("windows")]
    private static (string Id, string Device) Create(string volume)
    {
        using var cls = new ManagementClass(@"\\.\root\cimv2", "Win32_ShadowCopy", null);
        using var input = cls.GetMethodParameters("Create");
        input["Volume"] = volume;
        input["Context"] = "ClientAccessible";
        using var output = cls.InvokeMethod("Create", input, null);
        uint rc = Convert.ToUInt32(output["ReturnValue"]);
        if (rc != 0) throw new InvalidOperationException($"Windows returned error {rc}");
        string id = (string)output["ShadowID"];
        using var shadow = new ManagementObject($@"\\.\root\cimv2:Win32_ShadowCopy.ID='{id}'");
        shadow.Get();
        return (id, (string)shadow["DeviceObject"]);
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_lock)
        {
            foreach (var (volume, snap) in _byVolume)
            {
                try
                {
                    using var shadow = new ManagementObject($@"\\.\root\cimv2:Win32_ShadowCopy.ID='{snap.Id}'");
                    shadow.Delete();
                    _log?.Invoke($"Removed the shadow copy snapshot of {volume}.");
                }
                catch (Exception ex) { _log?.Invoke($"Could not remove the snapshot of {volume}: {ex.Message}"); }
            }
            _byVolume.Clear();
        }
    }
}
