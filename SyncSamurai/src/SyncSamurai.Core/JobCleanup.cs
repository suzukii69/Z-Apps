using System.Globalization;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Core;

/// <summary>What a job has left behind besides the job itself, and ways to remove it.</summary>
public static class JobCleanup
{
    /// <summary>The folder of log copies inside each of the job's folders ("_ssync\Logs").</summary>
    public const string LogsFolder = "Logs";

    /// <summary>The job's two folders' "_ssync" folders that exist.</summary>
    public static IReadOnlyList<string> DataDirsOf(JobDefinition job) =>
        RootsOf(job).Select(r => Path.Combine(r, PathFilter.DataFolderName))
            .Where(Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>True when one of the "_ssync" folders holds the key of an encrypted backup: deleting it would lose the backup.</summary>
    public static bool HoldsVaultKey(JobDefinition job) =>
        DataDirsOf(job).Any(d => File.Exists(Path.Combine(d, Vault.VaultFile.KeyFileName)));

    /// <summary>Deletes the whole "_ssync" folder on both sides. Refused while it holds an encryption key.</summary>
    public static int DeleteDataFolders(JobDefinition job)
    {
        if (HoldsVaultKey(job)) throw new InvalidOperationException("The _ssync folder holds the key of an encrypted backup.");
        int problems = 0;
        foreach (var dir in DataDirsOf(job))
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems++; }
        }
        return problems;
    }

    /// <summary>
    /// Forgets what the job's folders looked like after the last sync. The next run is treated as a first one,
    /// which never deletes anything.
    /// </summary>
    public static void DeleteState(AppPaths paths, JobDefinition job)
    {
        if (job.Id.Length == 0 || !Directory.Exists(paths.StateDir)) return;
        // A multi-target job keeps one history per target, each named after the job's id.
        foreach (var file in Directory.GetFiles(paths.StateDir, job.Id + "*.db*"))
            File.Delete(file);
    }

    /// <summary>
    /// Removes the Recycle and History snapshots on one side that are older than the job keeps them.
    /// <paramref name="removed"/> and <paramref name="failed"/> are told about each one.
    /// </summary>
    public static void RemoveExpired(JobDefinition job, string root, Action<string, string, int> removed, Action<string, Exception> failed)
    {
        foreach (var (kind, keep, on) in new[]
                 {
                     (Executor.RecycleFolder, job.RecycleKeepDays, job.UseRecycle),
                     (Executor.HistoryFolder, job.HistoryKeepDays, job.UseHistory),
                 })
        {
            if (!on || keep <= 0) continue;
            string dir = Path.Combine(root, PathFilter.DataFolderName, kind);
            if (!Directory.Exists(dir)) continue;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!SyncSamurai.Protocol.SafeFiles.TryParseStamp(Path.GetFileName(sub), out var when)) continue;
                if (when >= DateTime.Now.AddDays(-keep)) continue;
                try
                {
                    Directory.Delete(sub, recursive: true);
                    removed(kind, Path.GetFileName(sub), keep);
                }
                catch (Exception ex) { failed(sub, ex); }
            }
        }
    }

    /// <summary>The job's folders that can be reached, with a drive label turned into its current letter.</summary>
    public static IEnumerable<string> RootsOf(JobDefinition job)
    {
        foreach (var root in job.ExtraTargets.Prepend(job.RightPath).Prepend(job.LeftPath))
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string real;
            try { real = VolumePath.TryResolve(root) ?? root; } catch { real = root; }
            yield return real;
        }
    }

    private static bool Exists(string dir)
    {
        try { return Directory.Exists(dir); } catch { return false; }
    }

    /// <summary>The job's run logs folder (logs\JobName).</summary>
    public static string LogsDirOf(AppPaths paths, JobDefinition job) =>
        Path.Combine(paths.LogsDir, JobStore.SafeFileName(job.Name));

    /// <summary>
    /// The "Recycle" and "History" folders kept inside the job's two folders (the old versions and deleted files).
    /// Only these two are listed: the rest of "_ssync" (such as the vault) is never touched.
    /// </summary>
    public static IReadOnlyList<string> HistoryDirsOf(JobDefinition job)
    {
        var list = new List<string>();
        foreach (var real in RootsOf(job))
        {
            foreach (var kind in new[] { Executor.RecycleFolder, Executor.HistoryFolder })
            {
                string dir = Path.Combine(real, PathFilter.DataFolderName, kind);
                try { if (Directory.Exists(dir) && !list.Contains(dir, StringComparer.OrdinalIgnoreCase)) list.Add(dir); } catch { /* unreachable */ }
            }
        }
        return list;
    }

    public static (int Files, long Bytes) Measure(IEnumerable<string> dirs)
    {
        int files = 0; long bytes = 0;
        foreach (var d in dirs)
        {
            try
            {
                if (!Directory.Exists(d)) continue;
                foreach (var f in new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    files++;
                    bytes += f.Length;
                }
            }
            catch { /* best effort */ }
        }
        return (files, bytes);
    }

    /// <summary>Deletes the job's run logs. Returns the number of problems (0 = all gone).</summary>
    public static int DeleteLogs(AppPaths paths, JobDefinition job)
    {
        string dir = LogsDirOf(paths, job);
        if (!Directory.Exists(dir)) return 0;
        try { Directory.Delete(dir, recursive: true); return 0; }
        catch { return 1; }
    }

    /// <summary>Deletes the Recycle and History folders inside the job's folders (and "_ssync" itself if that leaves it empty).</summary>
    public static int DeleteHistory(JobDefinition job)
    {
        int problems = 0;
        foreach (var dir in HistoryDirsOf(job))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                string parent = Path.GetDirectoryName(dir)!;
                if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
            }
            catch { problems++; }
        }
        return problems;
    }
}
