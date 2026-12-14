using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using Xunit;

namespace SyncSamurai.Tests;

public class JobCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ss_cleanup_" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private (JobDefinition job, AppPaths paths) Setup()
    {
        string left = Path.Combine(_root, "L"), right = Path.Combine(_root, "R");
        foreach (var side in new[] { left, right })
        {
            Directory.CreateDirectory(Path.Combine(side, "_ssync", "History", "2026-01-01_000000"));
            File.WriteAllText(Path.Combine(side, "_ssync", "History", "2026-01-01_000000", "old.txt"), "old");
            Directory.CreateDirectory(Path.Combine(side, "_ssync", "Recycle", "2026-01-01_000000"));
            File.WriteAllText(Path.Combine(side, "_ssync", "Recycle", "2026-01-01_000000", "gone.txt"), "gone");
            File.WriteAllText(Path.Combine(side, "keep.txt"), "my file");
        }
        File.WriteAllText(Path.Combine(left, "_ssync", "vault.bin"), "vault");
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var job = new JobDefinition { Name = "Docs", LeftPath = left, RightPath = right };
        Directory.CreateDirectory(JobCleanup.LogsDirOf(paths, job));
        File.WriteAllText(Path.Combine(JobCleanup.LogsDirOf(paths, job), "a.log"), "log");
        return (job, paths);
    }

    [Fact]
    public void Measures_history_and_logs()
    {
        var (job, paths) = Setup();
        Assert.Equal(4, JobCleanup.Measure(JobCleanup.HistoryDirsOf(job)).Files);
        Assert.Equal(1, JobCleanup.Measure(new[] { JobCleanup.LogsDirOf(paths, job) }).Files);
    }

    [Fact]
    public void Deleting_history_keeps_user_files_and_the_vault()
    {
        var (job, _) = Setup();
        Assert.Equal(0, JobCleanup.DeleteHistory(job));
        Assert.Empty(JobCleanup.HistoryDirsOf(job));
        Assert.True(File.Exists(Path.Combine(job.LeftPath, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(job.RightPath, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(job.LeftPath, "_ssync", "vault.bin")));   // not history: untouched
        Assert.False(Directory.Exists(Path.Combine(job.RightPath, "_ssync")));          // empty, so removed
    }

    [Fact]
    public void Deleting_logs_removes_only_that_jobs_logs()
    {
        var (job, paths) = Setup();
        var other = new JobDefinition { Name = "Other" };
        Directory.CreateDirectory(JobCleanup.LogsDirOf(paths, other));
        File.WriteAllText(Path.Combine(JobCleanup.LogsDirOf(paths, other), "b.log"), "x");
        Assert.Equal(0, JobCleanup.DeleteLogs(paths, job));
        Assert.False(Directory.Exists(JobCleanup.LogsDirOf(paths, job)));
        Assert.True(File.Exists(Path.Combine(JobCleanup.LogsDirOf(paths, other), "b.log")));
    }
}
