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

    /// <summary>When the next full backup is due, or null when there is no schedule. Never backed up means now.</summary>
    public static DateTime? Next(AgentConfig c)
    {
        var (unit, every) = Of(c);
        if (unit == "none") return null;
        if (c.LastSuccessUtc is not { } last) return DateTime.MinValue;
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
    public static TimeSpan RetryAfter(AgentConfig c)
    {
        var (unit, every) = Of(c);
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
