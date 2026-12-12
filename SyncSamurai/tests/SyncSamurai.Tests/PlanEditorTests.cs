using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;

namespace SyncSamurai.Tests;

public class PlanEditorTests
{
    [Fact]
    public void ResolvingConflictByHand_CopiesChosenVersion()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "c.txt", "base");
        t.Sync();
        t.Write(Side.Left, "c.txt", "left wins", 5);
        t.Write(Side.Right, "c.txt", "right edit", 6);

        var a = t.Analyze();
        Assert.Single(a.Plan.Conflicts);
        PlanEditor.Override(a.Plan, "c.txt", OverrideChoice.UseLeft, a.Left.Entries["c.txt"], a.Right.Entries["c.txt"]);
        Assert.Empty(a.Plan.Conflicts);

        using var log = new JobLogger(null);
        var outcomes = new List<(string, ActionOutcome)>();
        var r = t.Engine.Sync(a, false, log, hooks: new ExecutionHooks
        {
            ActionCompleted = (act, o, _) => { lock (outcomes) outcomes.Add((act.RelPath, o)); },
        });

        Assert.Equal(1, r.Copied);
        Assert.Equal("left wins", t.Read(Side.Right, "c.txt"));
        Assert.Equal(("c.txt", ActionOutcome.Done), Assert.Single(outcomes));
        Assert.Empty(t.Analyze().Plan.Actions);
    }

    [Fact]
    public void SkippingAPlannedDelete_KeepsTheFile_AndAsksAgainNextTime()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "f.txt", "x");
        t.Sync();
        t.Delete(Side.Left, "f.txt");

        var a = t.Analyze();
        PlanEditor.Override(a.Plan, "f.txt", OverrideChoice.Skip, null, a.Right.Entries["f.txt"]);
        using var log = new JobLogger(null);
        t.Engine.Sync(a, false, log);

        Assert.True(t.Exists(Side.Right, "f.txt"));
        Assert.Single(t.Analyze().Plan.Actions);
    }

    [Fact]
    public void UndoingADetectedMove_TracksOldPathAgain()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "old.bin", new string('z', 3000));
        t.Sync();
        t.Rename(Side.Left, "old.bin", "new.bin");

        var a = t.Analyze();
        Assert.Equal(1, a.Plan.MoveCount);
        PlanEditor.Override(a.Plan, "new.bin", OverrideChoice.Skip, a.Left.Entries["new.bin"], null);
        Assert.Empty(a.Plan.Actions);
        Assert.DoesNotContain("old.bin", a.Plan.Forget);
    }
}
