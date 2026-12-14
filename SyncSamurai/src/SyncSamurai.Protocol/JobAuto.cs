using System.Globalization;

namespace SyncSamurai.Protocol;

/// <summary>
/// What starts an agent job by itself, besides its repeating schedule and "when files change": the choices of the Auto
/// page of a job in the PC app. The agent, its window and the PC's editor all use this one shape.
/// </summary>
public sealed record JobAuto
{
    /// <summary>The job only runs when asked, whatever else is set.</summary>
    public bool Off { get; set; }
    /// <summary>Run at these local times, "HH:mm".</summary>
    public List<string> DailyTimes { get; set; } = new();
    /// <summary>Days the daily times apply to (empty = every day).</summary>
    public List<DayOfWeek> Days { get; set; } = new();
    /// <summary>With syncing as files change: how long things must have been quiet (0 = the usual 30 seconds).</summary>
    public int ChangeDelaySeconds { get; set; }
    /// <summary>Run when the folder and the PC become available again (drive plugged in, PC back on the network).</summary>
    public bool OnConnect { get; set; }
    /// <summary>Run when the agent starts (when the computer's user signs in), after a delay.</summary>
    public bool OnStart { get; set; }
    public int StartDelaySeconds { get; set; }
    /// <summary>Run when the user signs out or shuts down (needs the agent's window program running).</summary>
    public bool OnSignOut { get; set; }
    /// <summary>Wait this long after listing the files, then list again, so files still being written can settle.</summary>
    public int WaitBeforeSyncSeconds { get; set; }
    /// <summary>An automatic backup doesn't run when more than this share of the files changed (0 = never stop).</summary>
    public int MaxChangePercent { get; set; }

    public const int DefaultChangeDelaySeconds = 30;

    public static TimeSpan? ParseTime(string? s) =>
        TimeSpan.TryParseExact((s ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t)
            && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1) ? t : null;

    /// <summary>A copy with every value in range; anything unreadable is dropped. Used on whatever comes from outside.</summary>
    public static JobAuto Clean(JobAuto? a) => a is null ? new() : new JobAuto
    {
        Off = a.Off,
        DailyTimes = (a.DailyTimes ?? new()).Select(ParseTime).OfType<TimeSpan>().Distinct().Order().Take(48)
            .Select(t => t.ToString(@"hh\:mm", CultureInfo.InvariantCulture)).ToList(),
        Days = (a.Days ?? new()).Where(Enum.IsDefined).Distinct().Order().ToList(),
        ChangeDelaySeconds = Math.Clamp(a.ChangeDelaySeconds, 0, 86_400),
        OnConnect = a.OnConnect,
        OnStart = a.OnStart,
        StartDelaySeconds = Math.Clamp(a.StartDelaySeconds, 0, 86_400),
        OnSignOut = a.OnSignOut,
        WaitBeforeSyncSeconds = Math.Clamp(a.WaitBeforeSyncSeconds, 0, 3_600),
        MaxChangePercent = Math.Clamp(a.MaxChangePercent, 0, 100),
    };

    /// <summary>True when one of the daily times lies after <paramref name="from"/> and not after <paramref name="to"/> (local).</summary>
    public bool TimePassed(DateTime from, DateTime to)
    {
        if (DailyTimes.Count == 0 || to <= from) return false;
        if (to - from > TimeSpan.FromDays(8)) from = to.AddDays(-8);
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            if (Days.Count > 0 && !Days.Contains(day.DayOfWeek)) continue;
            if (DailyTimes.Select(ParseTime).OfType<TimeSpan>().Any(t => day + t > from && day + t <= to)) return true;
        }
        return false;
    }

    /// <summary>The parts beyond the repeating schedule, in words.</summary>
    public IEnumerable<string> Describe()
    {
        if (DailyTimes.Count > 0)
            yield return (Days.Count is 0 or 7 ? "daily at " : string.Join("/", Days.Select(d => d.ToString()[..3])) + " at ") + string.Join(", ", DailyTimes);
        if (OnConnect) yield return "when connected again";
        if (OnStart) yield return StartDelaySeconds > 0 ? $"at start +{StartDelaySeconds}s" : "at start";
        if (OnSignOut) yield return "at sign-out";
    }
}

/// <summary>A start or stop the PC asks of a device for one of its jobs ("" = all of them).</summary>
public sealed record DeviceCommand(string Id, string Action, string Job)
{
    public const string Start = "start", Stop = "stop";
}

/// <summary>The PC's answer to a progress report: what it wants stopped while the backup runs.</summary>
public sealed record ProgressAnswer(bool Ok = true, List<DeviceCommand>? Commands = null);
