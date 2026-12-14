using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>Takes on the jobs set up in the SyncSamurai app, but only when this computer's user allowed it.</summary>
public static class PcJobs
{
    /// <summary>What the PC is told about its jobs (filled by <see cref="Apply"/>).</summary>
    public static List<PcJobState> States { get; private set; } = new();

    /// <summary>
    /// Makes the jobs from the PC match <paramref name="jobs"/>. Jobs made on this computer are never touched.
    /// Returns the names of the jobs that are new or changed, so that they can run right away.
    /// </summary>
    public static List<string> Apply(IReadOnlyList<PcJob> jobs)
    {
        var states = new List<PcJobState>();
        var changed = new List<string>();
        var before = AgentConfig.Load();
        var next = before.Resources.Where(r => r.PcJobId.Length == 0 || jobs.Any(j => j.Id == r.PcJobId)).ToList();
        bool removed = next.Count != before.Resources.Count;
        if (!before.AllowPcJobs) { States = states; return changed; }

        foreach (var job in jobs.Take(100))
        {
            if (before.DeclinedPcJobs.Contains(job.Id)) { states.Add(new(job.Id, "declined", "deleted on the device")); continue; }
            if (Refuse(job) is { } why) { states.Add(new(job.Id, "problem", why)); next.RemoveAll(r => r.PcJobId == job.Id); continue; }
            var mine = next.FirstOrDefault(r => r.PcJobId == job.Id);
            if (mine is not null && mine.PcRevision == job.Revision && mine.Name == Unique(job, next) && mine.MirrorDeletes == job.MirrorDeletes)
            {
                states.Add(new(job.Id, mine.Enabled ? "ready" : "problem", mine.Enabled ? "" : "paused on the device"));
                continue;
            }
            if (mine is null) next.Add(mine = new ResourceConfig { PcJobId = job.Id, Exclude = new() { "*.tmp", "~$*", "Thumbs.db", ".DS_Store" } });
            mine.Name = Unique(job, next);
            mine.Path = job.DevicePath;
            mine.Type = job.Type == PcJob.Backup ? "" : job.Type;
            mine.MirrorDeletes = job.MirrorDeletes;
            mine.PcRevision = job.Revision;
            changed.Add(mine.Name);
            states.Add(new(job.Id, "ready", ""));
            AgentLog.Write($"The PC set up the job '{mine.Name}' ({Describe(job.Type)}): {mine.Path}");
        }
        if (changed.Count > 0 || removed || next.Count != before.Resources.Count) AgentConfig.Update(c => c.Resources = next);
        States = states;
        return changed;
    }

    /// <summary>Changes taken since the last check-in, so the PC can stop sending them.</summary>
    public static List<string> Applied { get; private set; } = new();

    /// <summary>What the PC is shown of the jobs made here; nothing unless this computer's user lets the PC set up jobs.</summary>
    public static List<LocalJob>? Local(AgentConfig cfg) => !cfg.AllowPcJobs ? null : cfg.Resources.Where(r => r.PcJobId.Length == 0)
        .Select(r => new LocalJob(r.Name, r.Path, new DeviceJobSettings(r.Enabled, r.MirrorDeletes, r.Exclude.ToList(),
            r.ScheduleUnit, r.ScheduleEvery, r.SpeedLimitKBps, r.WatchChanges, r.Auto)))
        .ToList();

    /// <summary>Takes the new settings the PC chose for jobs made here, when that is allowed.</summary>
    public static void Change(IReadOnlyList<JobChange> changes)
    {
        var taken = new List<string>();
        if (changes.Count > 0 && AgentConfig.Load().AllowPcJobs)
            AgentConfig.Update(c =>
            {
                foreach (var change in changes.Take(100))
                {
                    if (change?.Settings is not { } s || change.Id is not { Length: > 0 }) continue;
                    taken.Add(change.Id);   // also when the job is gone, so the PC stops asking
                    if (c.Resources.FirstOrDefault(r => r.PcJobId.Length == 0 && r.Name == change.Name) is not { } r) continue;
                    r.Enabled = s.Enabled;
                    r.MirrorDeletes = s.MirrorDeletes;
                    r.Exclude = (s.Exclude ?? new()).Where(e => e is { Length: > 0 and <= 200 }).Select(e => e.Trim()).Take(200).ToList();
                    r.ScheduleUnit = Schedule.Units.Contains(s.ScheduleUnit) ? s.ScheduleUnit : "";
                    r.ScheduleEvery = r.ScheduleUnit.Length > 0 ? Schedule.Clamp(r.ScheduleUnit, s.ScheduleEvery) : 0;
                    r.SpeedLimitKBps = s.SpeedLimitKBps is { } limit ? Math.Max(0, limit) : null;
                    r.WatchChanges = s.WatchChanges;
                    if (s.Auto is not null) r.Auto = JobAuto.Clean(s.Auto);
                    AgentLog.Write($"The PC changed the settings of the job '{r.Name}'.");
                }
            });
        Applied = taken;
    }

    public static string Describe(string type) => type switch
    {
        PcJob.ToDevice => "PC to this computer",
        PcJob.TwoWay => "two-way sync",
        _ => "backup to the PC",
    };

    private static string? Refuse(PcJob job)
    {
        if (!PcJob.IsType(job.Type) || job.Id.Length is 0 or > 64 || !job.Id.All(char.IsAsciiLetterOrDigit)) return "this agent doesn't know that kind of job";
        if (!JobsBackup.ValidName(job.Name)) return "the name can't be used";
        if (string.IsNullOrWhiteSpace(job.DevicePath) || !Path.IsPathFullyQualified(job.DevicePath)) return "the folder isn't a full path on this computer";
        if (job.Type == PcJob.Backup) return Directory.Exists(job.DevicePath) ? null : "that folder doesn't exist on this computer";
        if (SyncNames.WhyNotWritable(job.DevicePath, AgentConfig.Folder) is { } why) return why;
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(job.DevicePath));
        return Directory.Exists(job.DevicePath) || Directory.Exists(parent) ? null : "neither that folder nor the one around it exists on this computer";
    }

    /// <summary>A job made here keeps its name; the PC's gets "(PC)" added if they clash.</summary>
    private static string Unique(PcJob job, List<ResourceConfig> all)
    {
        string name = job.Name;
        for (int n = 1; all.Any(r => r.PcJobId != job.Id && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); n++)
            name = n == 1 ? $"{job.Name} (PC)" : $"{job.Name} (PC {n})";
        return name;
    }
}
