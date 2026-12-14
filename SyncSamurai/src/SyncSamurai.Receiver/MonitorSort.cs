using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>The orders the Device Monitor can list a device's jobs in.</summary>
public static class MonitorSort
{
    public sealed record Choice(string Key, string Name);

    public static readonly Choice[] Choices =
    [
        new("", "As the device runs them"),
        new("new", "Newest to oldest backup"),
        new("old", "Oldest to newest backup"),
        new("az", "Name: A to Z"),
        new("za", "Name: Z to A"),
        new("large", "Size: largest first"),
        new("small", "Size: smallest first"),
        new("problems", "Problems first"),
    ];

    /// <summary>A new list in the chosen order; jobs that tie keep their names in A to Z order.</summary>
    public static List<JobProgress> Order(IEnumerable<JobProgress> jobs, string sort, Func<JobProgress, DateTime?> backedUp)
    {
        var byName = jobs.OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase);
        return sort switch
        {
            "new" => byName.OrderByDescending(j => backedUp(j) ?? DateTime.MinValue).ToList(),
            // Never backed up counts as the oldest of all.
            "old" => byName.OrderBy(j => backedUp(j) ?? DateTime.MinValue).ToList(),
            "az" => byName.ToList(),
            "za" => byName.Reverse().ToList(),
            "large" => byName.OrderByDescending(j => j.Bytes).ToList(),
            "small" => byName.OrderBy(j => j.Bytes).ToList(),
            "problems" => byName.OrderByDescending(j => j.State is JobProgress.Failed or JobProgress.Skipped ? 2 : j.Errors > 0 ? 1 : 0).ToList(),
            _ => jobs.ToList(),
        };
    }
}
