using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;

namespace SyncSamurai.Core;

/// <summary>Writing and using the backup set file (<see cref="BackupSet"/>) for the jobs on this PC.</summary>
public static class BackupSets
{
    /// <summary>Writes the file into one target of the job (index into <see cref="MultiTarget.TargetsOf"/>).</summary>
    public static void Write(JobDefinition job, int index)
    {
        var targets = MultiTarget.TargetsOf(job);
        static BackupSetFolder Describe(string path) =>
            BackupSet.Describe(VolumePath.TryResolve(path) ?? path) with { Path = path };
        var set = new BackupSet(job.Name, job.Id, DateTime.UtcNow, Environment.MachineName,
            Describe(job.LeftPath), targets.Select(Describe).ToList(), index + 1);
        string root = VolumePath.TryResolve(targets[index]) ?? targets[index];
        File.WriteAllText(Path.Combine(root, BackupSet.FileNameOf(job.Id)), set.ToJson());
    }

    /// <summary>One job per target that copies it back to <paramref name="destination"/>. They delete nothing and never run by themselves.</summary>
    public static IReadOnlyList<JobDefinition> RestoreJobs(this BackupSet set, string destination) => set.Targets.Select((t, i) => new JobDefinition
    {
        Name = $"Restore {set.JobName} from target {i + 1}",
        LeftPath = t.Path,
        RightPath = destination,
        Direction = SyncDirection.LeftToRight,
        PropagateDeletes = false,
    }).ToList();
}
