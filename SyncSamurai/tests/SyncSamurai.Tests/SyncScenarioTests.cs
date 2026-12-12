using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Tests;

public class SyncScenarioTests
{
    [Fact]
    public void FirstTwoWaySync_CopiesBothWays_ThenNothingToDo()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "a.txt", "A");
        t.Write(Side.Left, @"sub\deep\b.txt", "B");
        t.Write(Side.Right, "c.txt", "C");

        var (_, r) = t.Sync();

        Assert.Equal("A", t.Read(Side.Right, "a.txt"));
        Assert.Equal("B", t.Read(Side.Right, @"sub\deep\b.txt"));
        Assert.Equal("C", t.Read(Side.Left, "c.txt"));
        Assert.Equal(3, r.Copied);

        var again = t.Analyze();
        Assert.Empty(again.Plan.Actions);
        Assert.Empty(again.Plan.Conflicts);
    }

    [Fact]
    public void ChangeOnEitherSide_FlowsToTheOther_AndOldVersionGoesToHistory()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "doc.txt", "v1");
        t.Sync();

        t.Write(Side.Left, "doc.txt", "v2-left", 10);
        t.Sync();
        Assert.Equal("v2-left", t.Read(Side.Right, "doc.txt"));
        Assert.Single(t.FilesUnder(Side.Right, @"_ssync\History"));

        t.Write(Side.Right, "doc.txt", "v3-right!", 20);
        t.Sync();
        Assert.Equal("v3-right!", t.Read(Side.Left, "doc.txt"));
    }

    [Fact]
    public void DeleteOnOneSide_PropagatesIntoRecycle()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "keep.txt", "k");
        t.Write(Side.Left, "gone.txt", "g");
        t.Sync();

        t.Delete(Side.Left, "gone.txt");
        var (_, r) = t.Sync();

        Assert.Equal(1, r.Deleted);
        Assert.False(t.Exists(Side.Right, "gone.txt"));
        Assert.True(t.Exists(Side.Right, "keep.txt"));
        var recycled = Assert.Single(t.FilesUnder(Side.Right, @"_ssync\Recycle"));
        Assert.EndsWith("gone.txt", recycled);
    }

    [Fact]
    public void ChangeBeatsDelete_NoDataLoss()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "f.txt", "v1");
        t.Sync();

        t.Delete(Side.Left, "f.txt");
        t.Write(Side.Right, "f.txt", "edited on right", 5);
        t.Sync();

        Assert.Equal("edited on right", t.Read(Side.Left, "f.txt"));
    }

    [Fact]
    public void ConflictWithSkipPolicy_LeavesBothFilesAlone()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "c.txt", "base");
        t.Sync();

        t.Write(Side.Left, "c.txt", "left edit", 5);
        t.Write(Side.Right, "c.txt", "right edit!!", 6);
        var (analysis, _) = t.Sync();

        Assert.Single(analysis.Plan.Conflicts);
        Assert.Equal("left edit", t.Read(Side.Left, "c.txt"));
        Assert.Equal("right edit!!", t.Read(Side.Right, "c.txt"));
    }

    [Fact]
    public void ConflictWithNewerWins_KeepsLoserAsRenamedCopy()
    {
        using var t = new TestBed();
        t.Job.Conflicts = ConflictPolicy.NewerWins;
        t.Write(Side.Left, "c.txt", "base");
        t.Sync();

        t.Write(Side.Left, "c.txt", "older left edit", 5);
        t.Write(Side.Right, "c.txt", "newer right edit", 30);
        t.Sync();

        Assert.Equal("newer right edit", t.Read(Side.Left, "c.txt"));
        var loser = Assert.Single(Directory.GetFiles(t.Left, "c (conflict *Left).txt"));
        Assert.Equal("older left edit", File.ReadAllText(loser));

        // Next run carries the renamed loser copy over to the other side too.
        t.Sync();
        Assert.Single(Directory.GetFiles(t.Right, "c (conflict *Left).txt"));
    }

    [Fact]
    public void RenamedFile_IsMovedOnOtherSide_NotCopiedAgain()
    {
        using var t = new TestBed();
        t.Write(Side.Left, @"movies\big.mkv", new string('x', 5000));
        t.Sync();

        t.Rename(Side.Left, @"movies\big.mkv", @"archive\big-renamed.mkv");
        Directory.Delete(Path.Combine(t.Left, "movies"));  // the whole folder was reorganized
        var (analysis, r) = t.Sync();

        Assert.Equal(1, analysis.Plan.MoveCount);
        Assert.Equal(1, r.Moved);
        Assert.Equal(0, r.Copied);
        Assert.True(t.Exists(Side.Right, @"archive\big-renamed.mkv"));
        Assert.False(t.Exists(Side.Right, @"movies\big.mkv"));
        Assert.False(Directory.Exists(Path.Combine(t.Right, "movies")));  // emptied folder removed too
        Assert.Empty(t.Analyze().Plan.Actions);
    }

    [Fact]
    public void MissingSide_StopsBeforeAnything_NothingDeleted()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "a.txt", "A");
        t.Sync();

        t.Job.RightPath = Path.Combine(t.Root, "unplugged-drive");
        Assert.Throws<SideUnavailableException>(() => t.Analyze());
        Assert.True(t.Exists(Side.Left, "a.txt"));
    }

    [Fact]
    public void MassDelete_TripsSafetyStop_UnlessForced()
    {
        using var t = new TestBed();
        for (int i = 0; i < 20; i++) t.Write(Side.Left, $"f{i}.txt", "x");
        t.Sync();

        foreach (var f in Directory.GetFiles(t.Left)) File.Delete(f);
        var analysis = t.Analyze();
        Assert.NotNull(analysis.Plan.SafetyBlock);
        using (var log = new Core.Logging.JobLogger(null))
            Assert.Throws<SafetyLimitException>(() => t.Engine.Sync(analysis, force: false, log));
        Assert.Equal(20, Directory.GetFiles(t.Right).Length);

        var (_, r) = t.Sync(force: true);
        Assert.Equal(20, r.Deleted);
    }

    [Fact]
    public void Filters_ExcludePatternsAndSystemFolders()
    {
        using var t = new TestBed();
        t.Job.Filters.Exclude.Add("*.iso");
        t.Job.Filters.Exclude.Add("cache/");
        t.Write(Side.Left, "keep.txt", "k");
        t.Write(Side.Left, "disk.iso", "big");
        t.Write(Side.Left, @"cache\x.bin", "c");
        t.Write(Side.Left, @"$RECYCLE.BIN\junk.txt", "j");
        t.Write(Side.Left, "~$report.docx", "lock");

        t.Sync();

        Assert.True(t.Exists(Side.Right, "keep.txt"));
        Assert.False(t.Exists(Side.Right, "disk.iso"));
        Assert.False(t.Exists(Side.Right, @"cache\x.bin"));
        Assert.False(t.Exists(Side.Right, @"$RECYCLE.BIN\junk.txt"));
        Assert.False(t.Exists(Side.Right, "~$report.docx"));
    }

    [Fact]
    public void OneWayBackup_LeavesBackupOnlyFiles_AndRestoresMissingCopies()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "src.txt", "S");
        t.Write(Side.Right, "only-in-backup.txt", "B");
        t.Sync();

        Assert.Equal("S", t.Read(Side.Right, "src.txt"));
        Assert.False(t.Exists(Side.Left, "only-in-backup.txt"));
        Assert.True(t.Exists(Side.Right, "only-in-backup.txt"));

        t.Delete(Side.Right, "src.txt");
        t.Sync();
        Assert.Equal("S", t.Read(Side.Right, "src.txt"));
    }

    [Fact]
    public void FileChangedAfterAnalyze_IsSkippedNotClobbered()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "f.txt", "v1");
        t.Sync();

        t.Write(Side.Left, "f.txt", "v2", 5);
        var analysis = t.Analyze();
        t.Write(Side.Right, "f.txt", "someone edited right meanwhile", 7);

        using var log = new Core.Logging.JobLogger(null);
        var r = t.Engine.Sync(analysis, force: false, log);

        Assert.Equal(1, r.Skipped);
        Assert.Equal("someone edited right meanwhile", t.Read(Side.Right, "f.txt"));
        Assert.Single(t.Analyze().Plan.Conflicts);
    }

    [Fact]
    public void NestedFolders_AreRejected()
    {
        using var t = new TestBed();
        t.Job.RightPath = Path.Combine(t.Left, "inside");
        Directory.CreateDirectory(t.Job.RightPath);
        Assert.Throws<InvalidOperationException>(() => t.Analyze());
    }

    [Fact]
    public void ChecksumMode_TreatsSameContentWithDifferentTimesAsInSync()
    {
        using var t = new TestBed();
        t.Job.CompareChecksums = true;
        t.Write(Side.Left, "same.txt", "identical", 0);
        t.Write(Side.Right, "same.txt", "identical", 90);

        var analysis = t.Analyze();
        Assert.Empty(analysis.Plan.Actions);
        Assert.Empty(analysis.Plan.Conflicts);
        Assert.Single(analysis.Plan.RecordInSync);
    }

    [Fact]
    public void FolderCreateAndDelete_AreSynced()
    {
        using var t = new TestBed();
        Directory.CreateDirectory(Path.Combine(t.Left, @"empty\nested"));
        t.Sync();
        Assert.True(Directory.Exists(Path.Combine(t.Right, @"empty\nested")));

        Directory.Delete(Path.Combine(t.Left, "empty"), recursive: true);
        t.Sync();
        Assert.False(Directory.Exists(Path.Combine(t.Right, "empty")));
    }
}
