using SyncSamurai.Core;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>The engine behind the job menu: content checks, logs on each side, deleting state and data, templates.</summary>
public sealed class JobMenuTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssmenu").FullName;
    private readonly AppPaths _paths;
    private readonly SyncEngine _engine;
    private readonly JobDefinition _job;

    public JobMenuTests()
    {
        _paths = new AppPaths(Path.Combine(_root, "data"));
        _engine = new SyncEngine(_paths);
        _job = new JobDefinition
        {
            Name = "menu", LeftPath = Path.Combine(_root, "L"), RightPath = Path.Combine(_root, "R"),
            Direction = SyncDirection.LeftToRight,
        };
        Directory.CreateDirectory(_job.LeftPath);
        Directory.CreateDirectory(_job.RightPath);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Put(string root, string name, string text, DateTime? time = null)
    {
        File.WriteAllText(Path.Combine(root, name), text);
        if (time is { } t) File.SetLastWriteTimeUtc(Path.Combine(root, name), t);
    }

    private void Sync()
    {
        var analysis = _engine.Analyze(_job);
        using var log = _engine.CreateRunLog(_job);
        _engine.Sync(analysis, force: false, log);
    }

    [Theory]
    [InlineData(ContentCheck.Checksums)]
    [InlineData(ContentCheck.Bytes)]
    public void ContentCheckFindsAFileThatChangedWithoutItsSizeOrTime(ContentCheck check)
    {
        var time = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        Put(_job.LeftPath, "a.txt", "hello", time);
        Sync();
        Put(_job.RightPath, "a.txt", "HELLO", time); // damaged, but looks untouched

        Assert.Empty(_engine.Analyze(_job).Plan.Actions);
        var found = Assert.Single(_engine.Analyze(_job, check: check).Plan.Actions);
        Assert.Equal((Side.Right, "a.txt"), (found.Target, found.RelPath));
    }

    [Fact]
    public void ARunThatChangesFilesLeavesItsLogOnBothSides_AQuietRunDoesNot()
    {
        Put(_job.LeftPath, "a.txt", "x");
        Sync();
        foreach (var root in new[] { _job.LeftPath, _job.RightPath })
            Assert.Single(Directory.GetFiles(Path.Combine(root, "_ssync", "Logs")));

        Sync(); // nothing to do
        Assert.Single(Directory.GetFiles(Path.Combine(_job.LeftPath, "_ssync", "Logs")));
        Assert.Empty(_engine.Analyze(_job).Plan.Actions); // the log copies are not files to sync
    }

    [Fact]
    public void WithoutStateFiles_AFileDeletedOnTheLeftIsNoLongerDeletedOnTheRight()
    {
        Put(_job.LeftPath, "a.txt", "x");
        Sync();
        File.Delete(Path.Combine(_job.LeftPath, "a.txt"));
        Assert.Single(_engine.Analyze(_job).Plan.Actions);

        JobCleanup.DeleteState(_paths, _job);
        Assert.Empty(_engine.Analyze(_job).Plan.Actions);
    }

    [Fact]
    public void DataFoldersAreDeleted_ButNeverOnesThatHoldAnEncryptionKey()
    {
        Put(_job.LeftPath, "a.txt", "x");
        Sync();
        string key = Path.Combine(_job.RightPath, "_ssync", "vault.json");
        File.WriteAllText(key, "{}");
        Assert.Throws<InvalidOperationException>(() => JobCleanup.DeleteDataFolders(_job));
        Assert.True(File.Exists(key));

        File.Delete(key);
        Assert.Equal(0, JobCleanup.DeleteDataFolders(_job));
        Assert.Empty(JobCleanup.DataDirsOf(_job));
        Assert.True(File.Exists(Path.Combine(_job.RightPath, "a.txt")));
    }

    [Fact]
    public void ExpiredSnapshotsAreRemoved_NewerOnesStay()
    {
        _job.UseRecycle = true;
        _job.RecycleKeepDays = 30;
        string recycle = Path.Combine(_job.RightPath, "_ssync", "Recycle");
        string old = Path.Combine(recycle, DateTime.Now.AddDays(-40).ToString("yyyy-MM-dd_HHmmss"));
        string recent = Path.Combine(recycle, DateTime.Now.AddDays(-2).ToString("yyyy-MM-dd_HHmmss"));
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(recent);
        int removed = 0;
        JobCleanup.RemoveExpired(_job, _job.RightPath, (_, _, _) => removed++, (_, ex) => throw ex);
        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public void ATemplateGivesOptionsButNotFoldersOrAutomaticRuns()
    {
        _job.UseHistory = true;
        _job.ParallelCopies = 7;
        _job.Automation.Enabled = true;
        _job.Automation.Every = 5;
        JobTemplates.Save(_paths, "Films", _job);
        Assert.Equal(new[] { "Films" }, JobTemplates.Names(_paths));

        var fresh = new JobDefinition { Name = "n", LeftPath = @"X:\a", RightPath = @"X:\b", Direction = SyncDirection.TwoWay };
        var made = JobTemplates.Apply(_paths, "Films", fresh);
        Assert.Equal((fresh.Id, "n", @"X:\a", @"X:\b", SyncDirection.TwoWay), (made.Id, made.Name, made.LeftPath, made.RightPath, made.Direction));
        Assert.Equal((true, 7, false, 5), (made.UseHistory, made.ParallelCopies, made.Automation.Enabled, made.Automation.Every));
    }
}
