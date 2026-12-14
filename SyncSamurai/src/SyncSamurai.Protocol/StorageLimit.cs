namespace SyncSamurai.Protocol;

/// <summary>
/// How full a sync or backup may leave a target drive: 85% unless the job says otherwise, and never past 99.5%.
/// The PC app, its device receiver and the agents all go by this one rule.
/// </summary>
public static class StorageLimit
{
    public const double Default = 85, Ceiling = 99.5, Floor = 50;

    /// <summary>The limit a saved setting means. 0 (not set) is the default.</summary>
    public static double Percent(double setting) => setting > 0 ? Math.Clamp(setting, Floor, Ceiling) : Default;

    /// <summary>How full the drive would be, 0 to 100, after writing <paramref name="need"/> more bytes.</summary>
    public static double After(long total, long free, long need) =>
        total <= 0 ? 0 : Math.Min(100, 100.0 * ((double)total - free + need) / total);

    /// <summary>May that much be written? Writing nothing always is, and so is a drive whose size isn't known.</summary>
    public static bool Allows(long total, long free, long need, double setting) =>
        total <= 0 || need <= 0 || After(total, free, need) <= Percent(setting);

    /// <summary>Why a run was stopped, and what can be done about it.</summary>
    public static string Refusal(string where, long total, long free, long need, double setting) =>
        $"Storage limit: {where} would be {After(total, free, need):0.#}% full, over this job's limit of {Percent(setting):0.#}%. " +
        (Percent(setting) < Ceiling
            ? $"Free some space, choose another target, or raise the limit in the job's options (at most {Ceiling}%)."
            : "Free some space or choose another target.");
}
