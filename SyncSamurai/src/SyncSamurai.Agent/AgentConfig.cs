using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>One thing to back up: a folder on this machine, under a name the PC shows (e.g. "Documents").</summary>
public sealed class ResourceConfig
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Multi-target backup: further folders on this computer that get a copy too (the PC is the first target).</summary>
    public List<string> ExtraTargets { get; set; } = new();
    /// <summary>Patterns to leave out: "*.tmp", "node_modules/", "Cache/".</summary>
    public List<string> Exclude { get; set; } = new();
    /// <summary>Files deleted here are moved to the PC's Recycle folder too (they're kept there for a while).</summary>
    public bool MirrorDeletes { get; set; } = true;
    /// <summary>Set for a job made in the SyncSamurai app (see <see cref="PcJobs"/>).</summary>
    public string PcJobId { get; set; } = "";
    /// <summary>"" is a backup to the PC; "todevice" and "twoway" are jobs from the PC.</summary>
    public string Type { get; set; } = "";
    public string PcRevision { get; set; } = "";
    /// <summary>This computer's drives are never filled beyond this by the job, in percent (see <see cref="StorageLimit"/>).</summary>
    public double MaxFillPercent { get; set; } = StorageLimit.Default;

    // The job's own settings. Empty or null means: as set for all jobs in the agent's settings.
    public string ScheduleUnit { get; set; } = "";
    public int ScheduleEvery { get; set; }
    public int? SpeedLimitKBps { get; set; }
    public bool? WatchChanges { get; set; }
    public string AfterBackup { get; set; } = "";
    /// <summary>What else starts the job by itself (see <see cref="JobAuto"/>).</summary>
    public JobAuto Auto { get; set; } = new();
    /// <summary>When this job was last backed up on its schedule or on request; its own schedule counts from here.</summary>
    public DateTime? LastSuccessUtc { get; set; }

    public bool Watches(AgentConfig c) => Auto?.Off != true && (WatchChanges ?? c.WatchChanges);
}

public sealed class AgentConfig
{
    public string DeviceName { get; set; } = Environment.MachineName;
    /// <summary>"host:port" of the SyncSamurai PC.</summary>
    public string Server { get; set; } = "";
    public string ServerName { get; set; } = "";
    /// <summary>SHA-256 of the PC's certificate, pinned at pairing.</summary>
    public string Fingerprint { get; set; } = "";
    public string DeviceId { get; set; } = "";
    /// <summary>The device token, protected (Windows: DPAPI; elsewhere the file is readable only by this user).</summary>
    public string ProtectedToken { get; set; } = "";
    public List<ResourceConfig> Resources { get; set; } = new();
    /// <summary>Hours between backups, as saved by agents before 7.0; see <see cref="Schedule"/>.</summary>
    public int EveryHours { get; set; } = 6;
    /// <summary>One of <see cref="Schedule.Units"/>; empty means EveryHours.</summary>
    public string ScheduleUnit { get; set; } = "";
    public int ScheduleEvery { get; set; }
    public int UiPort { get; set; } = 47322;
    public int SpeedLimitKBps { get; set; }
    /// <summary>Show a notice (tray bubble on Windows, desktop notification elsewhere) when the agent starts.</summary>
    public bool ShowStartTip { get; set; } = true;
    /// <summary>Which notices the agent's window shows by the tray: "all" (runs that changed something), "problems" or "never".</summary>
    public string Notify { get; set; } = "all";
    /// <summary>Lines of the activity log older than this are dropped.</summary>
    public int KeepLogsDays { get; set; } = 60;
    /// <summary>Sync a job shortly after its files change (as well as any schedule).</summary>
    public bool WatchChanges { get; set; }
    /// <summary>"Pause all": no job starts by itself. Backups asked for by hand (here or on the PC) still run.</summary>
    public bool AutomationPaused { get; set; }
    /// <summary>Let the SyncSamurai PC ask this device to back up, and to stop.</summary>
    public bool AllowPcRequests { get; set; } = true;
    /// <summary>Let the SyncSamurai app set up jobs here, which can read and change files. Off until the user turns it on.</summary>
    public bool AllowPcJobs { get; set; }
    /// <summary>Jobs from the PC that were deleted here and must not come back.</summary>
    public List<string> DeclinedPcJobs { get; set; } = new();
    /// <summary>"none", "shutdown" or "restart": what the computer does after a backup that completed cleanly.</summary>
    public string AfterBackup { get; set; } = "none";
    /// <summary>Leave the computer on when somebody is signed in, whatever AfterBackup says.</summary>
    public bool SkipPowerIfSignedIn { get; set; } = true;
    public DateTime? LastRunUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public string LastResult { get; set; } = "";

    public bool IsPaired => Server.Length > 0 && ProtectedToken.Length > 0 && Fingerprint.Length > 0;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Gate = new();

    public static string Folder
    {
        get
        {
            if (Environment.GetEnvironmentVariable("SSAGENT_HOME") is { Length: > 0 } custom) return custom;
            if (OperatingSystem.IsWindows())
                return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncSamurai Agent");
            if (OperatingSystem.IsMacOS())
                return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "SyncSamurai Agent");
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return System.IO.Path.Combine(xdg, "syncsamurai-agent");
        }
    }

    public static string FileOf => System.IO.Path.Combine(Folder, "agent.json");
    public static string LogFile => System.IO.Path.Combine(Folder, "agent.log");

    public static AgentConfig Load()
    {
        lock (Gate)
        {
            try { return JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(FileOf)) ?? new(); }
            catch { return new(); }
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            string tmp = FileOf + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, FileOf, overwrite: true);
        }
    }

    public static AgentConfig Update(Action<AgentConfig> change)
    {
        lock (Gate)
        {
            var c = Load();
            change(c);
            c.Save();
            return c;
        }
    }

    // ---------- token protection ----------

    private static readonly byte[] Entropy = "SyncSamurai agent token v1"u8.ToArray();

    public void SetToken(string token)
    {
        if (OperatingSystem.IsWindows())
            ProtectedToken = "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
        else
            ProtectedToken = "plain:" + token; // agent.json is chmod 600, readable only by this user
    }

    public string GetToken()
    {
        if (ProtectedToken.StartsWith("dpapi:") && OperatingSystem.IsWindows())
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedToken[6..]), Entropy, DataProtectionScope.CurrentUser));
        if (ProtectedToken.StartsWith("plain:")) return ProtectedToken[6..];
        throw new InvalidOperationException("this agent isn't paired");
    }
}

public static class AgentLog
{
    private static readonly object Gate = new();
    public static event Action<string>? Line;

    public static void Write(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        Line?.Invoke(line);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AgentConfig.Folder);
                var fi = new FileInfo(AgentConfig.LogFile);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) File.Move(fi.FullName, fi.FullName + ".old", overwrite: true);
                File.AppendAllText(AgentConfig.LogFile, line + Environment.NewLine);
            }
            catch { }
        }
    }

    /// <summary>Drops log lines older than <paramref name="days"/> (each line starts with its date).</summary>
    public static void Prune(int days)
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(AgentConfig.LogFile)) return;
                string oldest = DateTime.Now.AddDays(-Math.Max(1, days)).ToString("yyyy-MM-dd");
                var all = File.ReadAllLines(AgentConfig.LogFile);
                var kept = all.SkipWhile(l => l.Length >= 10 && string.CompareOrdinal(l[..10], oldest) < 0).ToArray();
                if (kept.Length < all.Length) File.WriteAllLines(AgentConfig.LogFile, kept);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static IEnumerable<string> Tail(int lines)
    {
        try { return File.ReadLines(AgentConfig.LogFile).TakeLast(lines).ToList(); }
        catch { return Array.Empty<string>(); }
    }
}
