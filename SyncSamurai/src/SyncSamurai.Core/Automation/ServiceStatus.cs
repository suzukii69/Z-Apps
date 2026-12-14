using System.Diagnostics;
using System.Text.Json;

namespace SyncSamurai.Core.Automation;

/// <summary>
/// How the background service and the desktop app find out about each other, through small files in the data folder:
/// service.json is a heartbeat the service rewrites every 30 seconds, and service-events.jsonl is where the
/// service reports finished runs so the app can show them as tray notifications (a service has no desktop of its own).
/// </summary>
public sealed class ServiceStatus
{
    public const string ServiceName = "SyncSamuraiService";
    public const string DisplayName = "SyncSamurai Pro background sync";

    public int Pid { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime HeartbeatUtc { get; set; }
    public string Account { get; set; } = "";
    public string Version { get; set; } = "";

    /// <summary>Jobs the service is running right now (Setup reads this before an update).</summary>
    public int RunningJobs { get; set; }

    /// <summary>A heartbeat older than this means the service is gone (crashed, stopped, or the PC slept).</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(95);

    public static string FileOf(AppPaths p) => Path.Combine(p.DataDir, "service.json");
    public static string EventsFileOf(AppPaths p) => Path.Combine(p.DataDir, "service-events.jsonl");

    public static ServiceStatus? Read(AppPaths paths)
    {
        try { return JsonSerializer.Deserialize<ServiceStatus>(File.ReadAllText(FileOf(paths))); }
        catch { return null; }
    }

    /// <summary>True while a service process for this data folder is alive and beating.</summary>
    public static bool IsRunning(AppPaths paths, DateTime? nowUtc = null)
    {
        var s = Read(paths);
        if (s is null || (nowUtc ?? DateTime.UtcNow) - s.HeartbeatUtc > Stale) return false;
        try { using var p = Process.GetProcessById(s.Pid); return !p.HasExited; }
        catch { return false; }
    }

    public void Write(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataDir);
        string tmp = FileOf(paths) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, FileOf(paths), overwrite: true);
    }

    public static void Remove(AppPaths paths)
    {
        try { File.Delete(FileOf(paths)); } catch { /* best effort */ }
    }

    private static readonly byte[] HandOffEntropy = "SyncSamurai service install hand-off v1"u8.ToArray();

    /// <summary>
    /// Writes the account password for the elevated installer to pick up (and delete) a moment later, so it never
    /// appears on a command line. Machine-scoped protection, because "Run as administrator" may use another account.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string WritePasswordHandOff(string password)
    {
        string file = Path.Combine(Path.GetTempPath(), $"ss-svc-{Guid.NewGuid():N}.bin");
        byte[] data = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(password),
            HandOffEntropy, System.Security.Cryptography.DataProtectionScope.LocalMachine);
        File.WriteAllBytes(file, data);
        return file;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string ReadPasswordHandOff(string file)
    {
        try
        {
            byte[] data = File.ReadAllBytes(file);
            return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(data,
                HandOffEntropy, System.Security.Cryptography.DataProtectionScope.LocalMachine));
        }
        finally { try { File.Delete(file); } catch { } }
    }
}

/// <summary>One finished run reported by the service.</summary>
public sealed record ServiceEvent(DateTime TimeUtc, string JobId, string JobName, string Summary, bool Problem, bool NothingToDo);

public static class ServiceEvents
{
    private static readonly object Gate = new();

    public static void Append(AppPaths paths, ServiceEvent e)
    {
        lock (Gate)
        {
            string file = ServiceStatus.EventsFileOf(paths);
            // Keep the file small: start over once it passes 256 KB (the app only needs recent events).
            try { if (new FileInfo(file) is { Exists: true, Length: > 256 * 1024 }) File.Delete(file); } catch { }
            using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var w = new StreamWriter(fs);
            w.WriteLine(JsonSerializer.Serialize(e));
        }
    }

    /// <summary>Events written after <paramref name="sinceUtc"/>.</summary>
    public static List<ServiceEvent> ReadSince(AppPaths paths, DateTime sinceUtc)
    {
        var list = new List<ServiceEvent>();
        try
        {
            using var fs = new FileStream(ServiceStatus.EventsFileOf(paths), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            while (r.ReadLine() is { } line)
            {
                try
                {
                    if (JsonSerializer.Deserialize<ServiceEvent>(line) is { } e && e.TimeUtc > sinceUtc) list.Add(e);
                }
                catch (JsonException) { /* a half-written line */ }
            }
        }
        catch (IOException) { }
        return list;
    }
}
