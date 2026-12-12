using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Core;

/// <summary>What a job has left behind besides the job itself, and ways to remove it.</summary>
public static class JobCleanup
{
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
        foreach (var root in new[] { job.LeftPath, job.RightPath })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string real;
            try { real = VolumePath.TryResolve(root) ?? root; } catch { real = root; }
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
