using SyncSamurai.Core;
using SyncSamurai.Core.Import;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using Xunit;

namespace SyncSamurai.Tests;

public class GoodSyncImportTests
{
    // A small export in GoodSync's own layout (Tools -> Export Selected Jobs), covering the settings we map.
    private const string Sample = """
        <GoodSyncSettings>
        ProgOptions = <ProgramOptions>
          TimeStamp = 1767885993
        GlobalFilterExcluded = <FileMask>
        Matches = (
            "Thumbs.db"
            "path /$RECYCLE.BIN"
            "G:\\other\\Torrents\\"
        ) </FileMask>
        </ProgramOptions>
        Jobs = { | <Job>
        Name = "(AUTO) E to NAS"
        Side1 = <SideOptions>
          AcctKey = "file://@"
          ServerDir = "/E:"
        </SideOptions>
        Side2 = <SideOptions>
          AcctKey = "smbd://alex@MYNAS-n1"
          ServerDir = "/BigStore-Vol1/WORKDATA-E_Drv"
        </SideOptions>
        Direction = 1
        SavePreviousVersion = No
        SavePastVersions = Yes
        SaveDaysPastVersions = 15
        CleanupPastVersions = Yes
        WorkerThreads = 3
        ReconnectSeconds = 60
        CreateFolderIfNotFound = Yes
        LimitChanges = No
        ShutdownAfterRun = Yes
        UberUnlockedUpload = Yes
        LinksOption = 1
        AutoResolveConflicts = 3
        Filters = <Filters>
        Included = <FileMask>
        Matches = (
            "path /Docs"
        ) </FileMask>
        Excluded = <FileMask>
        Matches = (
            "name *.bak"
            "\\Recovery"
            "Torrents Incompletes\\"
            "E:\\Docs\\Old\\"
            "D:\\elsewhere\\"
        ) </FileMask>
        </Filters>
        OnStartAction = 2
        OnFolderConnectAction = 2
        AutoStartDelay = 160
        </Job>
         | <Job>
        Name = "USB by label"
        Side1 = <SideOptions>
          AcctKey = "smb://"
          ServerDir = "BigStore1/Share/sub dir"
        </SideOptions>
        Side2 = <SideOptions>
          AcctKey = "file://@"
          ServerDir = "/=Media-Disk-3-BKUP 28TB:/Backups"
        </SideOptions>
        PropagateDeletions = No
        OnTimerAction = 2
        Schedule = <TimeSchedule>
        Minute = <RangeList>
        ObjList = (  | <IntRange>
            from = 30
            to = 30
            step = 1
        </IntRange>
         ) </RangeList>
        Hour = <RangeList>
        ObjList = (  | <IntRange>
            from = 2
            to = 2
            step = 1
        </IntRange>
         ) </RangeList>
        DayOfWeek = <RangeList>
        ObjList = (  | <IntRange>
            from = 1
            to = 5
            step = 2
        </IntRange>
         ) </RangeList>
        </TimeSchedule>
        </Job>
         | <Job>
        Name = "Phone"
        Side1 = <SideOptions>
          AcctKey = "mtp://"
          ServerDir = "BatPhone/Internal storage/DCIM"
        </SideOptions>
        Side2 = <SideOptions>
          AcctKey = "file://@"
          ServerDir = "/E:/Phone"
        </SideOptions>
        </Job>
         } Groups = { } </GoodSyncSettings>
        """;

    private static GoodSyncImportedJob Get(GoodSyncImportResult r, string name) => r.Jobs.Single(j => j.SourceName == name);

    [Fact]
    public void Sides_MapToDrives_Labels_AndShares()
    {
        var r = GoodSyncImporter.Convert(Sample);
        Assert.Equal(3, r.Jobs.Count);
        Assert.Equal(2, r.Importable);

        var a = Get(r, "(AUTO) E to NAS").Job!;
        Assert.Equal(@"E:\", a.LeftPath);
        Assert.Equal(@"\\MYNAS\BigStore-Vol1\WORKDATA-E_Drv", a.RightPath);

        var b = Get(r, "USB by label").Job!;
        Assert.Equal(@"\\BigStore1\Share\sub dir", b.LeftPath);
        Assert.Equal(@"[Media-Disk-3-BKUP 28TB]:\Backups", b.RightPath);
        Assert.True(VolumePath.IsLabelPath(b.RightPath, out string label));
        Assert.Equal("Media-Disk-3-BKUP 28TB", label);

        var phone = Get(r, "Phone");
        Assert.False(phone.CanImport);
        Assert.Contains("Android agent", phone.SkipReason);
    }

    [Fact]
    public void Options_AreCarriedOver()
    {
        var a = Get(GoodSyncImporter.Convert(Sample), "(AUTO) E to NAS").Job!;
        Assert.Equal(SyncDirection.LeftToRight, a.Direction);
        Assert.False(a.UseRecycle);
        Assert.True(a.UseHistory);
        Assert.Equal(15, a.HistoryKeepDays);
        Assert.Equal(3, a.ParallelCopies);
        Assert.Equal(60, a.ReconnectSeconds);
        Assert.True(a.CreateMissingFolders);
        Assert.True(a.ShutdownWhenDone);
        Assert.True(a.CopyLockedFiles);
        Assert.Equal(LinkHandling.CopyLink, a.Links);
        Assert.Equal(ConflictPolicy.NewerWins, a.Conflicts);
        Assert.Equal(50, a.MaxDeletePercent); // our safety stop stays on

        var b = Get(GoodSyncImporter.Convert(Sample), "USB by label").Job!;
        Assert.Equal(SyncDirection.TwoWay, b.Direction);
        Assert.False(b.PropagateDeletes);
        Assert.True(b.UseRecycle);       // GoodSync's default
        Assert.Equal(30, b.RecycleKeepDays);
        Assert.False(b.UseHistory);      // GoodSync's default
    }

    [Fact]
    public void Automation_IsCopied_ButOffUnlessAsked()
    {
        var a = Get(GoodSyncImporter.Convert(Sample), "(AUTO) E to NAS").Job!.Automation;
        Assert.False(a.Enabled);
        Assert.True(a.OnAppStart);
        Assert.Equal(160, a.StartDelaySeconds);
        Assert.True(a.OnDriveConnect);
        Assert.False(a.OnFileChange);

        var on = GoodSyncImporter.Convert(Sample, new GoodSyncImportOptions { EnableAutomation = true });
        Assert.True(Get(on, "(AUTO) E to NAS").Job!.Automation.Enabled);

        var s = Get(on, "USB by label").Job!.Automation;
        Assert.Equal(new[] { "02:30" }, s.DailyTimes);
        Assert.Equal(new[] { DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday }, s.Days);
    }

    [Fact]
    public void Filters_BehaveLikeGoodSyncs()
    {
        var job = Get(GoodSyncImporter.Convert(Sample), "(AUTO) E to NAS").Job!;
        Assert.False(job.Filters.ExcludeTemp);
        Assert.Contains("*.bak", job.Filters.Exclude);
        Assert.Contains("/Docs/Old/", job.Filters.Exclude);           // drive path inside the left folder
        Assert.DoesNotContain(job.Filters.Exclude, p => p.Contains("elsewhere"));
        Assert.DoesNotContain(job.Filters.Exclude, p => p.Contains("other")); // global mask for another drive
        Assert.Contains("Thumbs.db", job.Filters.Exclude);           // global filter merged

        var f = new PathFilter(job.Filters);
        Assert.True(f.IsExcluded("Docs/a.bak", false, FileAttributes.Normal));
        Assert.True(f.IsExcluded("Recovery", true, FileAttributes.Directory));
        Assert.False(f.IsExcluded("Docs/Recovery", true, FileAttributes.Directory)); // "\Recovery" is root-only
        Assert.True(f.IsExcluded("Docs/x/Torrents Incompletes", true, FileAttributes.Directory));
        Assert.True(f.IsExcluded("Docs/Old", true, FileAttributes.Directory));
        Assert.True(f.IsExcluded("$RECYCLE.BIN", true, FileAttributes.Directory));
        // include "path /Docs" keeps everything below Docs and nothing else
        Assert.False(f.IsExcluded("Docs/deep/file.txt", false, FileAttributes.Normal));
        Assert.True(f.IsExcluded("Music/song.mp3", false, FileAttributes.Normal));

        var noGlobal = GoodSyncImporter.Convert(Sample, new GoodSyncImportOptions { MergeGlobalFilters = false });
        Assert.DoesNotContain("Thumbs.db", Get(noGlobal, "(AUTO) E to NAS").Job!.Filters.Exclude);
    }

    [Fact]
    public void Save_KeepsBoth_Skips_OrReplaces()
    {
        string dir = Path.Combine(TestBed.BaseDir, "gsimport_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JobStore(new AppPaths(dir));
            var r = GoodSyncImporter.Convert(Sample);
            var first = GoodSyncImporter.Save(store, r.Jobs);
            Assert.Equal(2, first.Count(x => x.SavedAs is not null));
            string oldId = store.Find("USB by label")!.Id;

            var again = GoodSyncImporter.Save(store, GoodSyncImporter.Convert(Sample).Jobs, ExistingJobChoice.KeepBoth);
            Assert.Contains(again, x => x.SavedAs == "USB by label (2)");

            var skip = GoodSyncImporter.Save(store, GoodSyncImporter.Convert(Sample).Jobs, ExistingJobChoice.Skip);
            Assert.All(skip, x => Assert.Null(x.SavedAs));

            GoodSyncImporter.Save(store, GoodSyncImporter.Convert(Sample).Jobs, ExistingJobChoice.Replace);
            Assert.Equal(oldId, store.Find("USB by label")!.Id);
            Assert.Equal(4, store.List().Count);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void NotAGoodSyncFile_IsRefused()
    {
        Assert.Throws<FormatException>(() => GoodSyncImporter.Convert("{ \"Name\": \"x\" }"));
    }

    /// <summary>The user's real exports (kept in the project folder). Read only.</summary>
    [Fact]
    public void RealExports_AllParse()
    {
        string folder = Path.GetFullPath(Path.Combine(TestBed.BaseDir, "..", "..", "Temp_Job_Import_From_GoodSync_Test_Files"));
        if (!Directory.Exists(folder)) return;
        foreach (string file in Directory.GetFiles(folder, "*.tix"))
        {
            var r = GoodSyncImporter.Load(file);
            Assert.True(r.Jobs.Count > 50, file);
            Assert.True(r.Importable >= r.Jobs.Count - 6, file);
            foreach (var j in r.Jobs)
            {
                if (j.Job is null) { Assert.False(string.IsNullOrWhiteSpace(j.SkipReason)); continue; }
                Assert.False(string.IsNullOrWhiteSpace(j.Job.LeftPath));
                Assert.False(string.IsNullOrWhiteSpace(j.Job.RightPath));
                Assert.False(j.Job.Automation.Enabled);
                _ = new PathFilter(j.Job.Filters); // every converted mask must be a valid pattern
            }
            // Every "(AUTO)" job that GoodSync runs on folder connect keeps that trigger.
            Assert.Contains(r.Jobs, j => j.SourceName.Contains("(AUTO)") && j.Job?.Automation.OnDriveConnect == true);
        }
    }
}
