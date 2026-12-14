using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.State;

namespace SyncSamurai.Tests;

public class RunRecordTests
{
    [Fact]
    public void AnalyzeThenSync_SavesStatusAndEachFilesOutcome()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, @"folder\new.txt", "hello");
        t.Write(Side.Left, "same.txt", "x");
        t.Write(Side.Right, "same.txt", "x");

        t.Analyze();
        var status = RunRecords.LoadStatus(t.Paths, t.Job.Id)!;
        Assert.Equal(JobPhase.Analyzed, status.Phase);
        Assert.Contains(RunRecords.LoadItems(t.Paths, t.Job.Id), i => i.P == @"folder\new.txt" && i.K is not null && i.O is null);

        t.Sync();
        status = RunRecords.LoadStatus(t.Paths, t.Job.Id)!;
        Assert.Equal(JobPhase.Synced, status.Phase);
        var items = RunRecords.LoadItems(t.Paths, t.Job.Id);
        Assert.Equal(ActionOutcome.Done, items.Single(i => i.P == @"folder\new.txt").O);
        Assert.Null(items.Single(i => i.P == "same.txt").K);
    }

    [Fact]
    public void LaterCheckWithNothingToDo_KeepsWhatTheLastSyncDid()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        t.Sync();

        t.Analyze();
        Assert.Equal(JobPhase.InSync, RunRecords.LoadStatus(t.Paths, t.Job.Id)!.Phase);
        Assert.Equal(ActionOutcome.Done, RunRecords.LoadItems(t.Paths, t.Job.Id).Single().O);
    }

    [Fact]
    public void MissingFolder_IsSavedAsNotConnected_AndDeleteRemovesTheRecord()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        t.Sync();
        Directory.Delete(t.Right, recursive: true);

        Assert.ThrowsAny<Exception>(() => t.Analyze());
        var status = RunRecords.LoadStatus(t.Paths, t.Job.Id)!;
        Assert.Equal(JobPhase.NotConnected, status.Phase);
        Assert.NotNull(status.ItemsUtc); // the earlier results are still there to look at

        RunRecords.Delete(t.Paths, t.Job.Id);
        Assert.Null(RunRecords.LoadStatus(t.Paths, t.Job.Id));
        Assert.Empty(RunRecords.LoadItems(t.Paths, t.Job.Id));
    }
}
