using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Protocol;

namespace SyncSamurai.Core;

/// <summary>Room on one target: what it needs and what its drive has.</summary>
public sealed record TargetSpace(string Target, long Need, long? Free, string Drive, long? Total = null)
{
    /// <summary>On its own. Unknown free space counts as fitting: the run checks again.</summary>
    public bool Fits => Free is not { } f || Need <= f;

    /// <summary>How full the drive would be afterwards, or null when its size isn't known.</summary>
    public double? Fill => Free is { } f && Total is { } t ? StorageLimit.After(t, f, Need) : null;

    public bool Within(double limit) => Free is not { } f || Total is not { } t || StorageLimit.Allows(t, f, Need, limit);
}

public sealed record SpaceReport(IReadOnlyList<TargetSpace> Targets, double Limit = StorageLimit.Default)
{
    /// <summary>Targets that have room but would end up fuller than the limit, each with how full.</summary>
    public IReadOnlyList<string> OverLimit => Targets.Where(t => t.Fits && !t.Within(Limit))
        .Select(t => $"{t.Target} ({t.Fill:0.#}% full)").ToList();

    public long TotalNeed => Targets.Sum(t => t.Need);

    /// <summary>Drives that hold several targets and can't take all of them together.</summary>
    public IReadOnlyList<string> CrowdedDrives => Targets.GroupBy(t => t.Drive, StringComparer.OrdinalIgnoreCase)
        .Where(g => g.Count() > 1 && g.First().Free is { } free && g.Sum(t => t.Need) > free && g.All(t => t.Fits))
        .Select(g => g.Key).ToList();

    /// <summary>Set for a fill-in-order job, where each target's need is only its own share.</summary>
    public bool FillInOrder { get; init; }

    /// <summary>Fill in order: files that no target has room for.</summary>
    public int UnplacedFiles { get; init; }
    public long UnplacedBytes { get; init; }

    public bool AllFit => UnplacedFiles == 0 && Targets.All(t => t.Fits && t.Within(Limit)) && (FillInOrder || CrowdedDrives.Count == 0);

    public string Summary()
    {
        if (FillInOrder) return UnplacedFiles == 0
            ? $"Filled in order, the targets can hold everything ({Execution.Sizes.Bytes(TotalNeed)} to copy) within the {StorageLimit.Percent(Limit):0.#}% limit."
            : $"NOT ENOUGH ROOM: together these targets can't hold the source within the {StorageLimit.Percent(Limit):0.#}% limit. " +
              $"{UnplacedFiles:N0} file{(UnplacedFiles == 1 ? "" : "s")} ({Execution.Sizes.Bytes(UnplacedBytes)}) won't fit. " +
              "Add a target, use a bigger drive or raise the limit.";

        var bad = Targets.Where(t => !t.Fits).Select(t => t.Target).ToList();
        string whole = $"All {Targets.Count} targets together need {Execution.Sizes.Bytes(TotalNeed)}.";
        if (bad.Count > 0) return $"{whole} NOT ENOUGH SPACE on: {string.Join(", ", bad)}.";
        if (CrowdedDrives.Count > 0) return $"{whole} NOT ENOUGH SPACE: each target fits alone, but not all those on {string.Join(", ", CrowdedDrives)} together.";
        if (OverLimit.Count > 0) return $"{whole} OVER THE {StorageLimit.Percent(Limit):0.#}% STORAGE LIMIT: {string.Join(", ", OverLimit)}.";
        return whole + " There is enough space on every target.";
    }
}

public static class MultiTarget
{
    /// <summary>Every target of a job, the Right folder first.</summary>
    public static IReadOnlyList<string> TargetsOf(JobDefinition job) => new[] { job.RightPath }.Concat(job.ExtraTargets).ToList();

    /// <summary>
    /// The job as one-target jobs, which is how it runs. The first keeps the job's id (and so its history); the others
    /// get an id made from their folder, so reordering or removing a target never mixes up what each one has synced.
    /// </summary>
    /// <remarks>For a fill-in-order job this first looks through the source and the targets to give each file its place.</remarks>
    public static IReadOnlyList<JobDefinition> Parts(JobDefinition job, AppPaths? paths = null, CancellationToken ct = default)
    {
        var layout = job.FillInOrder && job.IsMultiTarget ? TargetLayout.Build(job, paths, ct) : null;
        string json = JsonSerializer.Serialize(job, JobStore.Json);
        return TargetsOf(job).Select((target, i) =>
        {
            var part = JsonSerializer.Deserialize<JobDefinition>(json, JobStore.Json)!;
            part.ExtraTargets = new();
            part.RightPath = target;
            part.OwnerJobId = job.Id;
            if (i > 0) part.Id = job.Id + "-" + HashOf(target);
            if (layout is not null) (part.Layout, part.TargetIndex, part.StateKey) = (layout, i, TargetLayout.StateKeyOf(job, target));
            return part;
        }).ToList();
    }

    internal static string HashOf(string target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())))[..8];

    /// <summary>Why these targets can't go with this source, or null.</summary>
    public static string? Check(string source, IReadOnlyList<string> targets)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            if (JobRules.CheckFolders(source, targets[i]) is { } problem) return problem.Replace("Right", $"target {i + 1}").Replace("Left", "the source");
            for (int j = 0; j < i; j++)
                if (JobRules.CheckFolders(targets[j], targets[i]) is not null)
                    return $"Targets {j + 1} and {i + 1} must be different folders, and neither may be inside the other.";
        }
        return null;
    }

    public static TargetSpace Space(string target, long need)
    {
        string real = VolumePath.TryResolve(target) ?? target;
        string drive;
        try { drive = Path.GetPathRoot(FolderClaim.Normalize(real)) ?? real; }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { drive = real; }
        string? there = real;
        while (there is not null && !Directory.Exists(there)) there = Path.GetDirectoryName(there);
        var volume = there is null ? null : Execution.FreeSpace.Volume(there);
        return new TargetSpace(target, need, there is null ? null : volume?.Free ?? Execution.FreeSpace.Available(there), drive, volume?.Total);
    }

    /// <summary>What each target still needs: the source's files it doesn't already hold at the same size.</summary>
    public static SpaceReport Estimate(string source, IReadOnlyList<string> targets, FilterOptions filters,
        CancellationToken ct = default, bool vault = false)
    {
        string root = Path.GetFullPath(VolumePath.Resolve(source));
        var files = Files(root, filters, ct, false);
        return new SpaceReport(targets.Select(target =>
        {
            string real = VolumePath.TryResolve(target) ?? target;
            var there = Directory.Exists(real) ? Files(Path.GetFullPath(real), filters, ct, vault) : new();
            long need = files.Where(f => !there.TryGetValue(f.Key, out long size) || size != f.Value).Sum(f => f.Value);
            return Space(target, need);
        }).ToList());
    }

    /// <summary>The estimate for every folder a job writes into, judged by the job's storage limit.</summary>
    public static SpaceReport ForJob(JobDefinition job, CancellationToken ct = default, AppPaths? paths = null)
    {
        if (job.FillInOrder && job.IsMultiTarget && job.Direction == SyncDirection.LeftToRight)
        {
            var layout = TargetLayout.Build(job, paths, ct);
            return new SpaceReport(TargetsOf(job).Select((t, i) => Space(t, layout.Need[i])).ToList(), job.MaxFillPercent)
            {
                FillInOrder = true, UnplacedFiles = layout.UnplacedFiles, UnplacedBytes = layout.UnplacedBytes,
            };
        }
        bool reverse = job.Direction == SyncDirection.RightToLeft;
        bool vault = Execution.Executor.VaultSideOf(job) is not null;
        var report = Estimate(reverse ? job.RightPath : job.LeftPath, reverse ? new[] { job.LeftPath } : TargetsOf(job), job.Filters, ct, vault);
        var targets = report.Targets.ToList();
        if (job.Direction == SyncDirection.TwoWay) targets.AddRange(Estimate(job.RightPath, new[] { job.LeftPath }, job.Filters, ct).Targets);
        return new SpaceReport(targets, job.MaxFillPercent);
    }

    private static Dictionary<string, long> Files(string root, FilterOptions filters, CancellationToken ct, bool vault) =>
        Scanner.Scan(Side.Left, root, new PathFilter(filters), ct, new ScanOptions(LinkHandling.Skip, vault, false))
            .Entries.Where(e => !e.Value.IsDir).ToDictionary(e => e.Key, e => e.Value.Size, StringComparer.OrdinalIgnoreCase);
}
