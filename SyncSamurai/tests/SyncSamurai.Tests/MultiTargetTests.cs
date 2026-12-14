using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;

namespace SyncSamurai.Tests;

/// <summary>One source copied to several targets, the file each target gets, and runs that wait their turn.</summary>
public sealed class MultiTargetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssmulti").FullName;
    private readonly AppPaths _paths;

    public MultiTargetTests() => _paths = new AppPaths(Path.Combine(_root, "data"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private JobDefinition Job()
    {
        var job = new JobDefinition
        {
            Name = "everywhere", LeftPath = Dir("src"), RightPath = Dir("one"), Direction = SyncDirection.LeftToRight,
            ExtraTargets = { Dir("two"), Dir("three") },
        };
        File.WriteAllText(Path.Combine(job.LeftPath, "a.txt"), "hello");
        return job;
    }

    [Fact]
    public void EveryTargetGetsTheFilesAndTheNoteAndRunningAgainChangesNothing()
    {
        var job = Job();
        var engine = new SyncEngine(_paths);
        var report = AutoRunner.Run(engine, job, "test", CancellationToken.None);
        Assert.False(report.HasProblem, report.Summary);
        foreach (var target in MultiTarget.TargetsOf(job))
        {
            Assert.Equal("hello", File.ReadAllText(Path.Combine(target, "a.txt")));
            var set = BackupSet.Read(Path.Combine(target, BackupSet.FileNameOf(job.Id)));
            Assert.Equal(job.LeftPath, set.Source.Path);
            Assert.Equal(MultiTarget.TargetsOf(job), set.Targets.Select(t => t.Path));
        }
        var again = AutoRunner.Run(engine, job, "test", CancellationToken.None);
        Assert.False(again.HasProblem, again.Summary);
        Assert.Equal(0, again.PlannedChanges); // the note is left alone
    }

    [Fact]
    public void OneMissingTargetDoesNotStopTheOthers()
    {
        var job = Job();
        job.ExtraTargets.Insert(0, Path.Combine(_root, "gone", "deeper"));
        job.CreateMissingFolders = false;
        var report = AutoRunner.Run(new SyncEngine(_paths), job, "test", CancellationToken.None);
        Assert.True(report.HasProblem);
        Assert.True(File.Exists(Path.Combine(job.ExtraTargets[2], "a.txt")));
    }

    [Fact]
    public void PiecesKeepTheirOwnHistoryAndDoNotBlockTheirOwnJob()
    {
        var job = Job();
        var parts = MultiTarget.Parts(job);
        Assert.Equal(job.Id, parts[0].Id);
        Assert.Equal(3, parts.Select(p => p.Id).Distinct().Count());
        job.ExtraTargets.Reverse();
        Assert.Equal(parts[1].Id, MultiTarget.Parts(job)[2].Id); // the id goes with the folder, not the position

        using var whole = FolderGuard.TryClaim(_paths, job, out _);
        using var piece = FolderGuard.TryClaim(_paths, parts[1], out _);
        Assert.NotNull(piece);
        var other = new JobDefinition { Name = "other", LeftPath = Dir("elsewhere"), RightPath = job.ExtraTargets[0] };
        Assert.Null(FolderGuard.TryClaim(_paths, other, out var inUse)); // a further target is taken too
        Assert.Equal("job:" + job.Id, inUse!.OwnerId);
    }

    [Fact]
    public void TargetsMustNotOverlap()
    {
        string source = Dir("src");
        Assert.Null(MultiTarget.Check(source, new[] { Dir("one"), Dir("two") }));
        Assert.NotNull(MultiTarget.Check(source, new[] { Dir("one"), Path.Combine(_root, "one", "inside") }));
        Assert.NotNull(MultiTarget.Check(source, new[] { Dir("one"), Path.Combine(source, "inside") }));
    }

    [Fact]
    public void SpaceIsCheckedEachAndAllTogether()
    {
        FreeSpace.Override = _ => 1000;
        try
        {
            Assert.True(new SpaceReport(new[] { MultiTarget.Space(Dir("one"), 400), MultiTarget.Space(Dir("two"), 400) }).AllFit);
            var together = new SpaceReport(new[] { MultiTarget.Space(Dir("one"), 600), MultiTarget.Space(Dir("two"), 600) });
            Assert.False(together.AllFit); // same drive: each fits, both don't
            Assert.Single(together.CrowdedDrives);
            var alone = new SpaceReport(new[] { MultiTarget.Space(Dir("one"), 1001) });
            Assert.Contains("NOT ENOUGH SPACE", alone.Summary());
        }
        finally { FreeSpace.Override = null; }
    }

    [Fact]
    public void RestoreJobsCopyBackAndDeleteNothing()
    {
        var job = Job();
        BackupSets.Write(job, 1);
        var set = BackupSet.Read(Path.Combine(job.ExtraTargets[0], BackupSet.FileNameOf(job.Id)));
        Assert.Equal(2, set.ThisTarget);
        var restore = set.RestoreJobs(Dir("back"));
        Assert.Equal(3, restore.Count);
        Assert.All(restore, r => { Assert.False(r.PropagateDeletes); Assert.False(r.Automation.Enabled); Assert.Equal(Dir("back"), r.RightPath); });
    }

    [Fact]
    public void ARequestedRunIsTakenOnceWhenItIsDue()
    {
        var now = DateTime.UtcNow;
        PendingRuns.Add(_paths, "soon", now);
        PendingRuns.Add(_paths, "later", now.AddHours(1));
        PendingRuns.Add(_paths, "blocked", now);
        Assert.Equal(new[] { "soon" }, PendingRuns.Take(_paths, now, id => id != "blocked"));
        Assert.Empty(PendingRuns.Take(_paths, now, id => id != "blocked"));
        Assert.Equal(new[] { "later", "blocked" }, PendingRuns.List(_paths).Select(r => r.JobId));
    }

    [Fact]
    public async Task AskingARunToStopCancelsIt()
    {
        using var watch = StopRequests.Follow(_paths, "job", CancellationToken.None);
        Assert.False(watch.Token.IsCancellationRequested);
        StopRequests.Ask(_paths, "job");
        for (int i = 0; i < 100 && !watch.Token.IsCancellationRequested; i++) await Task.Delay(50);
        Assert.True(watch.Token.IsCancellationRequested);
    }
}
