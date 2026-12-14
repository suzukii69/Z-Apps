using System.Text.Json;

namespace SyncSamurai.Agent;

/// <summary>
/// Saved copies of the jobs (the folders chosen, the schedule, what happens afterwards, which PC), kept in
/// Documents\SyncSamurai Agent Jobs so they outlive an uninstall or reinstall and can be imported again.
/// The secret device token is never written, so a copy can't be used to impersonate this device.
/// SSAGENT_JOBS_DIR puts them somewhere else (for testing).
/// </summary>
public static class JobsBackup
{
    public sealed record Saved(string File, DateTime SavedAt, string DeviceName, string PcName, List<string> Jobs);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static string Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } d
        ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");

    public static string Folder => Environment.GetEnvironmentVariable("SSAGENT_JOBS_DIR") is { Length: > 0 } custom
        ? custom : Path.Combine(Documents, "SyncSamurai Agent Jobs");

    /// <summary>Where versions before 6.3 put their copies; they can still be imported.</summary>
    private static string OldFolder => Path.Combine(Documents, "SyncSamurai Agent Settings Backup");

    /// <summary>Writes a copy of the current jobs and returns its file, or null if there are none to save.</summary>
    public static string? Save()
    {
        var c = AgentConfig.Load();
        if (c.Resources.Count == 0) return null;
        c.ProtectedToken = "";
        c.DeviceId = "";
        Directory.CreateDirectory(Folder);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string file = Path.Combine(Folder, $"jobs_{stamp}.json");
        for (int n = 2; File.Exists(file); n++) file = Path.Combine(Folder, $"jobs_{stamp}_{n}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(c, Json));
        AgentLog.Write($"Saved {c.Resources.Count} job(s) to {file}");
        return file;
    }

    /// <summary>The saved copies that can be imported, newest first.</summary>
    public static List<Saved> List()
    {
        var files = new List<string>();
        try
        {
            if (Directory.Exists(Folder)) files.AddRange(Directory.GetFiles(Folder, "*.json"));
            if (Environment.GetEnvironmentVariable("SSAGENT_JOBS_DIR") is not { Length: > 0 } && Directory.Exists(OldFolder))
                files.AddRange(Directory.GetFiles(OldFolder, "agent-settings.json", SearchOption.AllDirectories));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var list = new List<Saved>();
        foreach (var f in files)
        {
            if (Read(f) is { Resources.Count: > 0 } c)
                list.Add(new Saved(f, File.GetLastWriteTime(f), c.DeviceName, c.ServerName, c.Resources.Select(r => r.Name).ToList()));
        }
        return list.OrderByDescending(s => s.SavedAt).ThenByDescending(s => s.File).Take(20).ToList();
    }

    private static AgentConfig? Read(string file)
    {
        try { return JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(file)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// Brings the jobs of a saved copy back. The pairing is not part of a copy: an agent that is already paired stays
    /// as it is, otherwise the PC's address is filled in ready for pairing. Returns the folders that don't exist here.
    /// </summary>
    public static List<string> Import(string file)
    {
        var from = Read(file) ?? throw new InvalidOperationException($"'{file}' isn't a saved jobs file");
        var jobs = (from.Resources ?? new())
            .Where(r => r is not null && (r.PcJobId ?? "").Length == 0 && ValidName(r.Name?.Trim() ?? "") && Path.IsPathFullyQualified(r.Path?.Trim() ?? ""))
            .DistinctBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (jobs.Count == 0) throw new InvalidOperationException("that file holds no jobs this computer can use");
        foreach (var r in jobs)
        {
            r.Name = r.Name.Trim(); r.Path = r.Path.Trim(); r.Exclude ??= new(); r.ScheduleUnit ??= "";
            // A file must not be able to make the computer switch itself off by surprise, for one job either.
            r.AfterBackup = "";
            r.LastSuccessUtc = null;
            r.Auto = Protocol.JobAuto.Clean(r.Auto);
        }
        AgentConfig.Update(c =>
        {
            c.Resources = jobs;
            var (unit, every) = Schedule.Of(from);
            Schedule.Set(c, unit, every);
            c.SpeedLimitKBps = Math.Max(0, from.SpeedLimitKBps);
            c.ShowStartTip = from.ShowStartTip;
            c.WatchChanges = from.WatchChanges;
            // A file must not be able to make the computer switch itself off by surprise.
            c.AfterBackup = PowerControl.None;
            c.SkipPowerIfSignedIn = true;
            if (!c.IsPaired)
            {
                c.Server = from.Server ?? "";
                if (!string.IsNullOrWhiteSpace(from.DeviceName)) c.DeviceName = from.DeviceName.Trim();
            }
        });
        var missing = jobs.Where(r => !Directory.Exists(r.Path)).Select(r => r.Path).ToList();
        AgentLog.Write($"Imported {jobs.Count} job(s) from {file}" + (missing.Count > 0 ? $"; not found on this computer: {string.Join(", ", missing)}" : ""));
        return missing;
    }

    /// <summary>Deletes one saved copy. Only files that <see cref="List"/> offers can be deleted this way.</summary>
    public static void Delete(string file)
    {
        var known = List().FirstOrDefault(s => s.File == file) ?? throw new InvalidOperationException("that saved copy isn't there");
        File.Delete(known.File);
        AgentLog.Write("Deleted the saved jobs copy " + known.File);
    }

    public static bool ValidName(string name) =>
        name.Length > 0 && name.Length <= 100 && !name.Contains('/') && !name.Contains('\\') && name is not ("." or ".." or "_ssync");

    /// <summary>Saves a copy, then starts over with no jobs. The pairing with the PC is kept.</summary>
    public static string? StartFresh()
    {
        string? file = Save();
        AgentConfig.Update(c =>
        {
            c.Resources = new();
            c.AfterBackup = PowerControl.None;
            c.LastRunUtc = c.LastSuccessUtc = null;
            c.LastResult = "";
        });
        return file;
    }
}
