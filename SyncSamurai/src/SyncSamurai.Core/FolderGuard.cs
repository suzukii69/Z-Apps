using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;

namespace SyncSamurai.Core;

/// <summary>A job may not run while another one is using its source or destination (or a folder inside them).</summary>
public sealed class FolderBusyException(string jobName, FolderInUse inUse)
    : JobBusyException($"'{jobName}' can't run now: '{inUse.Owner}' is using {inUse.Folder}. Run it again when that has finished.", inner: null)
{
    public FolderInUse InUse { get; } = inUse;
}

public static class FolderGuard
{
    public static string LockDir(AppPaths paths) => Path.Combine(paths.DataDir, "locks", "folders");

    /// <summary>Claims both folders of a job, or returns null and says who is using one of them.</summary>
    public static FolderClaim? TryClaim(AppPaths paths, JobDefinition job, out FolderInUse? inUse) =>
        FolderClaim.TryAcquire(LockDir(paths), "job:" + (job.OwnerJobId ?? job.Id), job.Name, FoldersOf(job), out inUse);

    /// <summary>For deleting a job's saved versions and the like: that also waits its turn, even for the same job.</summary>
    public static FolderClaim? TryClaimForCleanup(AppPaths paths, JobDefinition job, out FolderInUse? inUse) =>
        FolderClaim.TryAcquire(LockDir(paths), "cleanup:" + job.Id, "Cleanup of " + job.Name, FoldersOf(job), out inUse);

    private static IEnumerable<string> FoldersOf(JobDefinition job) =>
        job.ExtraTargets.Prepend(job.RightPath).Prepend(job.LeftPath).Select(VolumePath.TryResolve).OfType<string>();

    public static FolderClaim Claim(AppPaths paths, JobDefinition job) =>
        TryClaim(paths, job, out var inUse) ?? throw new FolderBusyException(job.Name, inUse!);
}
