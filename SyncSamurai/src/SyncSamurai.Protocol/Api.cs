using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncSamurai.Protocol;

/// <summary>
/// The device-backup protocol between SyncSamurai agents (phones, other PCs, Macs, Linux) and the backup receiver
/// in the SyncSamurai desktop app. JSON over HTTPS; the receiver uses a self-signed certificate whose SHA-256
/// fingerprint the agent pins at pairing time (shown on both screens so the user can compare them).
///
/// Flow for one backup of one resource (a folder, the photo library, ...):
///   POST /api/v1/manifest   every file with size + modified time  -> the paths the receiver still needs
///   POST /api/v1/upload     start (or resume) one file             -> upload id + offset already received
///   PUT  /api/v1/upload/{id}?offset=N   raw bytes, in chunks       -> new offset; the last chunk is verified (SHA-256)
///   POST /api/v1/finish     ends the session; with a complete manifest, files gone from the device go to Recycle
/// While backing up: POST /api/v1/progress   counts per job, about once a second, for the PC's Device Monitor
/// Between backups: POST /api/v1/checkin   job names and what changed  -> whether the PC wants a backup now
/// Jobs set up on the PC: GET/PUT/DELETE /api/v1/job/{id}/file(s), only inside that job's PC folder (see PcJobs.cs)
/// Restore: GET /api/v1/files?resource=R and GET /api/v1/file?resource=R&amp;path=P.
/// Every call except /api/info and /api/pair needs "Authorization: Bearer &lt;device token&gt;".
/// </summary>
public static class Api
{
    public const int DefaultPort = 47321;
    public const int ProtocolVersion = 1;
    public const int ChunkBytes = 4 * 1024 * 1024;
    /// <summary>UDP broadcast on the receiver's port that asks PCs on the network to say where they are.</summary>
    public const string DiscoveryQuery = "SYNCSAMURAI-FIND 1";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>"AB:CD:..." form of a certificate's SHA-256, as shown to the user.</summary>
    public static string Fingerprint(byte[] certificateDer) =>
        string.Join(":", SHA256.HashData(certificateDer).Select(b => b.ToString("X2")));

    /// <summary>Short form for screens: the first 8 bytes.</summary>
    public static string ShortFingerprint(string fingerprint) => string.Join(":", fingerprint.Split(':').Take(8));

    /// <summary>Checks a device-relative path ("DCIM/Camera/IMG_1.jpg"): forward slashes, no "..", nothing absolute.</summary>
    public static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096 || path.StartsWith('/') || path.Contains('\\') || path.Contains('\0'))
            return false;
        foreach (var seg in path.Split('/'))
            if (seg.Length == 0 || seg == "." || seg == "..") return false;
        return true;
    }

    public static long ToUnixMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    public static DateTime FromUnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
}

public sealed record ServerInfo(string Product, int ProtocolVersion, string ServerName, string Fingerprint, bool PairingOpen);

public sealed record PairRequest(string Code, string DeviceName, string Platform, string AgentVersion);
public sealed record PairResponse(string DeviceId, string Token, string ServerName);

/// <summary>Sent when an agent starts a backup: what it backs up, so the PC can show it.</summary>
public sealed record HelloRequest(string AgentVersion, string Platform, List<string> Resources);

/// <param name="Changed">Files in it changed since it was last backed up.</param>
public sealed record DeviceJob(string Name, bool Changed);

/// <summary>The settings of a job made on a computer that the PC may see and change. An empty or null schedule, speed
/// limit or watch setting means the device's setting for all its jobs. Name, folder, targets and shutting down stay
/// with the device's user. A null <paramref name="Auto"/> (an older PC or agent) leaves those choices as they are.</summary>
public sealed record DeviceJobSettings(bool Enabled, bool MirrorDeletes, List<string> Exclude, string ScheduleUnit, int ScheduleEvery,
    int? SpeedLimitKBps, bool? WatchChanges, JobAuto? Auto = null);

/// <summary>A job made on the computer itself, as it reports it.</summary>
public sealed record LocalJob(string Name, string Path, DeviceJobSettings Settings);

/// <summary>New settings chosen on the PC for such a job. The device names the change back once it has taken it.</summary>
public sealed record JobChange(string Id, string Name, DeviceJobSettings Settings);

/// <summary>
/// Sent every so often by a running agent (POST /api/v1/checkin), so the PC can show the device and ask for a backup.
/// The PC never connects to a device; it answers the check-in.
/// </summary>
/// <param name="Watching">The device syncs changes by itself.</param>
/// <param name="AllowRequests">The device accepts "back up now" from the PC.</param>
public sealed record CheckInRequest(string AgentVersion, string Platform, List<DeviceJob> Jobs, bool Watching, bool Running,
    bool AllowRequests, long? LastBackupUnixMs, bool AllowPcJobs = false, List<DevicePlace>? Places = null, List<PcJobState>? PcJobs = null,
    List<LocalJob>? LocalJobs = null, List<string>? Applied = null, bool Paused = false);
/// <param name="PcJobs">The jobs set up on the PC for this device; null when the device doesn't accept them.</param>
public sealed record CheckInResponse(bool BackupRequested, List<PcJob>? PcJobs = null, List<JobChange>? Changes = null,
    List<DeviceCommand>? Commands = null);

/// <summary>One job of a running (or just ended) backup, as the PC's Device Monitor shows it.</summary>
/// <param name="Files">Files in the job; <paramref name="Bytes"/> is their total size.</param>
/// <param name="FilesToSend">Files the PC didn't have yet.</param>
public sealed record JobProgress(string Name, string State, int Files, long Bytes, int FilesToSend, long BytesToSend, int FilesSent, long BytesSent,
    int Errors, long DurationMs)
{
    public const string Waiting = "waiting", Scanning = "scanning", Sending = "sending", Done = "done", Skipped = "skipped", Failed = "failed";
}

/// <summary>One file of a run, for the file list on the PC.</summary>
/// <param name="Id">Its number in the run, so a later report changes the same line.</param>
/// <param name="Action">"send", "get", "conflict", "delete", "delete-pc" or "copy" (to another target on the device).</param>
/// <param name="State">"waiting", "copying", "done" or "failed".</param>
/// <param name="AtMs">When the PC heard of it; devices leave it out.</param>
public sealed record FileProgress(int Id, string Job, string Path, long Size, long MtimeMs, string Action, string State, int Percent, string Message,
    long AtMs = 0);

/// <summary>Sent while a backup runs (POST /api/v1/progress). The duration is measured on the device.</summary>
/// <param name="Files">The files that changed since the last report that got through; agents before 1.3.1 send none.</param>
public sealed record BackupProgress(string RunId, string State, long StartedUnixMs, long DurationMs, string CurrentFile, string Message, List<JobProgress> Jobs,
    List<FileProgress>? Files = null)
{
    public const string Running = "running", Done = "done", Failed = "failed";
}

public sealed record FileItem(string Path, long Size, long MtimeUnixMs);

/// <param name="Complete">True if <paramref name="Files"/> lists everything in the resource, so missing files count as deleted.</param>
public sealed record ManifestRequest(string Resource, List<FileItem> Files, bool Complete);
public sealed record ManifestResponse(string SessionId, List<string> Needed);

public sealed record UploadStart(string SessionId, string Resource, string Path, long Size, long MtimeUnixMs, string Sha256);
public sealed record UploadState(string UploadId, long Offset, bool Done);

/// <param name="MirrorDeletes">Move files the device no longer has to the receiver's Recycle folder.</param>
public sealed record FinishRequest(string SessionId, bool MirrorDeletes, int Errors, string? Note);
public sealed record FinishResponse(int Stored, int Recycled, string? Warning);

public sealed record RemoteFile(string Path, long Size, long MtimeUnixMs, string Sha256);
public sealed record ErrorBody(string Error);

/// <summary>GET /api/v1/space?resource=R: free space where that backup is kept on the PC.</summary>
public sealed record PcSpace(long? Free, long? Total = null, double? Limit = null);
