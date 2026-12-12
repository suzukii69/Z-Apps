using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>What a device said about itself at its last check-in.</summary>
public sealed class DeviceStatus
{
    public DateTime SeenUtc { get; set; }
    public string Platform { get; set; } = "";
    public List<DeviceJob> Jobs { get; set; } = new();
    public bool Watching { get; set; }
    public bool Running { get; set; }
    public bool AllowRequests { get; set; }
    public DateTime? LastBackupUtc { get; set; }
    /// <summary>The device's user lets the app set up jobs there.</summary>
    public bool AllowPcJobs { get; set; }
    public List<DevicePlace> Places { get; set; } = new();
    public List<PcJobState> PcJobs { get; set; } = new();
}

/// <summary>The last progress a device reported, and when the PC heard it.</summary>
public sealed class DeviceProgress
{
    public DateTime ReceivedUtc { get; set; }
    public BackupProgress Report { get; set; } = new("", "", 0, 0, "", "", new());
}

/// <summary>
/// Check-ins, backup progress and "back up now" requests, one small file per device in the data folder's "device-status" folder. Kept
/// apart from receiver.json because whichever process runs the receiver (maybe the service) writes them every minute
/// while the app reads them.
/// </summary>
public static class DeviceMonitor
{
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromHours(24);
    private static readonly object Gate = new();

    private static string Folder(AppPaths p) => Path.Combine(p.DataDir, "device-status");
    private static string StatusFile(AppPaths p, string id) => Path.Combine(Folder(p), Safe(id) + ".json");
    private static string RequestFile(AppPaths p, string id) => Path.Combine(Folder(p), Safe(id) + ".request");
    private static string ProgressFile(AppPaths p, string id) => Path.Combine(Folder(p), Safe(id) + ".progress");
    private static string Safe(string id) => id.Length is > 0 and <= 64 && id.All(char.IsLetterOrDigit) ? id : throw new ArgumentException("bad device id");

    public static void Record(AppPaths paths, string id, CheckInRequest r)
    {
        var status = new DeviceStatus
        {
            SeenUtc = DateTime.UtcNow,
            Platform = r.Platform ?? "",
            Jobs = (r.Jobs ?? new()).Where(j => j?.Name is not null).Take(100)
                .Select(j => new DeviceJob(j.Name[..Math.Min(j.Name.Length, 120)], j.Changed)).ToList(),
            Watching = r.Watching,
            Running = r.Running,
            AllowRequests = r.AllowRequests,
            AllowPcJobs = r.AllowPcJobs,
            Places = (r.Places ?? new()).Where(p => p?.Path is not null && p.Name is not null && p.Path.Length <= 500).Take(60).ToList(),
            PcJobs = (r.PcJobs ?? new()).Where(j => j?.Id is not null).Take(100)
                .Select(j => new PcJobState(j.Id, j.State ?? "", (j.Message ?? "")[..Math.Min((j.Message ?? "").Length, 300)])).ToList(),
            LastBackupUtc = r.LastBackupUnixMs is > 0 and < 253_000_000_000_000 ? Api.FromUnixMs(r.LastBackupUnixMs.Value) : null,
        };
        lock (Gate)
        {
            Directory.CreateDirectory(Folder(paths));
            string tmp = StatusFile(paths, id) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(status));
            File.Move(tmp, StatusFile(paths, id), overwrite: true);
        }
    }

    public static void RecordProgress(AppPaths paths, string id, BackupProgress r)
    {
        static string Cut(string? s, int max) => s is null ? "" : s[..Math.Min(s.Length, max)];
        static long Positive(long v) => Math.Clamp(v, 0, long.MaxValue / 1000);
        var report = new BackupProgress(Cut(r.RunId, 64), Cut(r.State, 16), Positive(r.StartedUnixMs), Positive(r.DurationMs),
            Cut(r.CurrentFile, 500), Cut(r.Message, 500),
            (r.Jobs ?? new()).Where(j => j is not null).Take(100).Select(j => new JobProgress(Cut(j.Name, 120), Cut(j.State, 16),
                Math.Max(0, j.Files), Positive(j.Bytes), Math.Max(0, j.FilesToSend), Positive(j.BytesToSend),
                Math.Max(0, j.FilesSent), Positive(j.BytesSent), Math.Max(0, j.Errors), Positive(j.DurationMs))).ToList());
        lock (Gate)
        {
            Directory.CreateDirectory(Folder(paths));
            string tmp = ProgressFile(paths, id) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new DeviceProgress { ReceivedUtc = DateTime.UtcNow, Report = report }));
            try { File.Move(tmp, ProgressFile(paths, id), overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* being read: the next report replaces it */ }
        }
    }

    public static DeviceProgress? LoadProgress(AppPaths paths, string id)
    {
        try
        {
            using var s = new FileStream(ProgressFile(paths, id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<DeviceProgress>(s);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static DeviceStatus? Load(AppPaths paths, string id)
    {
        try { return JsonSerializer.Deserialize<DeviceStatus>(File.ReadAllText(StatusFile(paths, id))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Asks the device to back up; it picks the request up at its next check-in.</summary>
    public static void RequestBackup(AppPaths paths, string id)
    {
        Directory.CreateDirectory(Folder(paths));
        File.WriteAllText(RequestFile(paths, id), DateTime.UtcNow.ToString("O"));
    }

    public static bool IsRequested(AppPaths paths, string id)
    {
        var f = new FileInfo(RequestFile(paths, id));
        return f.Exists && DateTime.UtcNow - f.LastWriteTimeUtc < RequestLifetime;
    }

    /// <summary>True once for each request.</summary>
    public static bool TakeRequest(AppPaths paths, string id)
    {
        lock (Gate)
        {
            bool wanted = IsRequested(paths, id);
            try { File.Delete(RequestFile(paths, id)); }
            catch (Exception ex) when (ex is IOException or DirectoryNotFoundException or UnauthorizedAccessException) { }
            return wanted;
        }
    }

    public static void Forget(AppPaths paths, string id)
    {
        foreach (var f in new[] { StatusFile(paths, id), RequestFile(paths, id), ProgressFile(paths, id) })
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or DirectoryNotFoundException or UnauthorizedAccessException) { }
    }

    /// <summary>Phones check in about every 15 minutes (Android decides exactly when), computers every minute.</summary>
    public static bool IsOnline(DeviceStatus? s, DateTime now) =>
        s is not null && now - s.SeenUtc < TimeSpan.FromMinutes(ReceiverConfig.IsMobile(s.Platform) ? 40 : 5);

    /// <summary>Why the user should be asked to back this device up now, or null if there is no reason to ask.</summary>
    public static string? WhyBackUp(DeviceRecord device, DeviceStatus? s, int overdueHours, DateTime now) =>
        WhyBackUp(device, s, TimeSpan.FromHours(Math.Max(0, overdueHours)), now);

    /// <param name="overdueAfter">Ask when the last backup is at least this old (zero = don't ask because of age).</param>
    public static string? WhyBackUp(DeviceRecord device, DeviceStatus? s, TimeSpan overdueAfter, DateTime now)
    {
        if (!device.Watch || !IsOnline(s, now) || s!.Running || !s.AllowRequests || s.Jobs.Count == 0) return null;
        if (s.Watching) return null; // it syncs what changes by itself
        var changed = s.Jobs.Where(j => j.Changed).Select(j => j.Name).ToList();
        if (changed.Count > 0) return "files changed in " + string.Join(", ", changed);
        DateTime? last = new[] { s.LastBackupUtc, device.LastBackupUtc }.Max();
        if (last is null) return "it has never been backed up";
        if (overdueAfter > TimeSpan.Zero && now - last >= overdueAfter)
            return "its last backup was " + OverduePeriods.Ago(now - last.Value) + " ago";
        return null;
    }
}
