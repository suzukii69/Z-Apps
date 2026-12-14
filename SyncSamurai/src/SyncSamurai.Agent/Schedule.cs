namespace SyncSamurai.Agent;

/// <summary>
/// How often a full backup runs: every so many seconds, minutes, hours or days, or weekly, every two weeks, monthly or
/// yearly. Counted from the last full backup that finished.
/// </summary>
public static class Schedule
{
    public static readonly string[] Units = ["none", "seconds", "minutes", "hours", "days", "weekly", "biweekly", "monthly", "yearly"];
    /// <summary>The shortest wait between two backups: every run lists all the files again.</summary>
    public const int MinimumSeconds = 10;

    /// <summary>The schedule in force. Settings from before 7.0 only have <see cref="AgentConfig.EveryHours"/>.</summary>
    public static (string Unit, int Every) Of(AgentConfig c)
    {
        if (!Units.Contains(c.ScheduleUnit)) return c.EveryHours > 0 ? ("hours", c.EveryHours) : ("none", 0);
        return (c.ScheduleUnit, Clamp(c.ScheduleUnit, c.ScheduleEvery));
    }

    public static int Clamp(string unit, int every) => unit switch
    {
        "seconds" => Math.Clamp(every, MinimumSeconds, 86_400),
        "minutes" => Math.Clamp(every, 1, 10_080),
        "hours" => Math.Clamp(every, 1, 8_760),
        "days" => Math.Clamp(every, 1, 3_650),
        "none" => 0,
        _ => 1,
    };

    public static void Set(AgentConfig c, string unit, int every)
    {
        if (!Units.Contains(unit)) throw new InvalidOperationException("choose seconds, minutes, hours, days, weekly, every two weeks, monthly or yearly");
        c.ScheduleUnit = unit;
        c.ScheduleEvery = Clamp(unit, every);
        c.EveryHours = unit == "hours" ? c.ScheduleEvery : 0;
    }

    /// <summary>A job's schedule: its own, or else the one for all jobs.</summary>
    public static (string Unit, int Every) Of(AgentConfig c, ResourceConfig r) =>
        Units.Contains(r.ScheduleUnit) ? (r.ScheduleUnit, Clamp(r.ScheduleUnit, r.ScheduleEvery)) : Of(c);

    /// <summary>When the next full backup is due, or null when there is no schedule. Never backed up means now.</summary>
    public static DateTime? Next(AgentConfig c) => After(Of(c), c.LastSuccessUtc);

    public static DateTime? Next(AgentConfig c, ResourceConfig r) => After(Of(c, r), r.LastSuccessUtc ?? c.LastSuccessUtc);

    /// <summary>The jobs that can run at all: switched on, and allowed if they came from the PC.</summary>
    private static IEnumerable<ResourceConfig> Active(AgentConfig c) =>
        c.Resources.Where(r => r.Enabled && r.Auto?.Off != true && (r.PcJobId.Length == 0 || c.AllowPcJobs));

    public static List<ResourceConfig> Due(AgentConfig c, DateTime nowUtc) =>
        Active(c).Where(r => Next(c, r) is { } next && nowUtc >= next).ToList();

    /// <summary>The soonest of all the jobs' next backups.</summary>
    public static DateTime? Soonest(AgentConfig c) => Active(c).Select(r => Next(c, r)).Min();

    /// <summary>Notes that these jobs were backed up. The others keep counting from where they were.</summary>
    public static void Record(AgentConfig c, IEnumerable<string> ran, DateTime nowUtc)
    {
        var names = ran.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in c.Resources)
        {
            r.LastSuccessUtc ??= c.LastSuccessUtc;
            if (names.Contains(r.Name)) r.LastSuccessUtc = nowUtc;
        }
        c.LastSuccessUtc = nowUtc;
    }

    private static DateTime? After((string Unit, int Every) schedule, DateTime? lastRun)
    {
        var (unit, every) = schedule;
        if (unit == "none") return null;
        if (lastRun is not { } last) return DateTime.MinValue;
        return unit switch
        {
            "seconds" => last.AddSeconds(every),
            "minutes" => last.AddMinutes(every),
            "hours" => last.AddHours(every),
            "days" => last.AddDays(every),
            "weekly" => last.AddDays(7),
            "biweekly" => last.AddDays(14),
            "monthly" => last.AddMonths(1),
            _ => last.AddYears(1),
        };
    }

    public static bool IsDue(AgentConfig c, DateTime nowUtc) => Next(c) is { } next && nowUtc >= next;

    /// <summary>After a failure: try again in 15 minutes, or sooner when the schedule itself is shorter.</summary>
    public static TimeSpan RetryAfter(AgentConfig c) => Retry(Of(c));

    public static TimeSpan RetryAfter(AgentConfig c, IEnumerable<ResourceConfig> jobs) =>
        jobs.Select(r => Retry(Of(c, r))).DefaultIfEmpty(Retry(Of(c))).Min();

    private static TimeSpan Retry((string Unit, int Every) schedule)
    {
        var (unit, every) = schedule;
        TimeSpan longest = TimeSpan.FromMinutes(15);
        TimeSpan own = unit switch { "seconds" => TimeSpan.FromSeconds(Math.Max(every, 30)), "minutes" => TimeSpan.FromMinutes(every), _ => longest };
        return own < longest ? own : longest;
    }

    public static string Describe(AgentConfig c)
    {
        var (unit, every) = Of(c);
        return unit switch
        {
            "none" => "only when asked",
            "weekly" => "weekly",
            "biweekly" => "every two weeks",
            "monthly" => "monthly",
            "yearly" => "yearly",
            _ => every == 1 ? "every " + unit[..^1] : $"every {every} {unit}",
        };
    }
}
