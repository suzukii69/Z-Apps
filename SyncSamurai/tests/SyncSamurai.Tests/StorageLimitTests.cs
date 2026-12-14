using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;

namespace SyncSamurai.Tests;

/// <summary>No job may leave a drive fuller than its limit: 85% unless changed, never more than 99.5%.</summary>
[Collection("fake volumes")]
public sealed class StorageLimitTests
{
    private const long Total = 100L << 30;

    /// <summary>Pretends the test's own folders are on a drive this full.</summary>
    private static void Pretend(TestBed t, double percentFull) =>
        FreeSpace.VolumeOverride = folder => folder.StartsWith(t.Root, StringComparison.OrdinalIgnoreCase)
            ? ((long)(Total * (100 - percentFull) / 100), Total) : null;

    [Theory]
    [InlineData(0, 85)]
    [InlineData(90, 90)]
    [InlineData(100, 99.5)]
    [InlineData(500, 99.5)]
    [InlineData(10, 50)]
    public void TheSettingIsKeptInsideItsBounds(double setting, double meant) => Assert.Equal(meant, StorageLimit.Percent(setting));

    [Fact]
    public void NothingToWriteIsAllowedAndSoIsADriveOfUnknownSize()
    {
        Assert.True(StorageLimit.Allows(1000, 0, 0, 85));
        Assert.True(StorageLimit.Allows(0, 0, 500, 85));
        Assert.True(StorageLimit.Allows(1000, 200, 50, 85));
        Assert.False(StorageLimit.Allows(1000, 200, 51, 85));
        Assert.False(StorageLimit.Allows(1000, 200, 196, 100));
    }

    [Fact]
    public void AnUnchangedJobStopsAt85PercentAndForceDoesNotPassIt()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "something");
        Pretend(t, 90);
        try
        {
            var analysis = t.Analyze();
            Assert.True(analysis.Plan.StorageBlocked);
            Assert.StartsWith("Storage limit", analysis.Plan.SafetyBlock);
            using var log = new JobLogger(null);
            Assert.Throws<SafetyLimitException>(() => t.Engine.Sync(analysis, force: true, log));
            Assert.False(t.Exists(Side.Right, "a.txt"));
        }
        finally { FreeSpace.VolumeOverride = null; }
    }

    [Fact]
    public void ARaisedLimitLetsTheJobRunButNeverPast99Point5()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "something");
        t.Job.MaxFillPercent = 95;
        Pretend(t, 90);
        try
        {
            t.Sync();
            Assert.True(t.Exists(Side.Right, "a.txt"));

            t.Write(Side.Left, "b.txt", "more", 5);
            t.Job.MaxFillPercent = 100;
            Pretend(t, 99.6);
            Assert.True(t.Analyze().Plan.StorageBlocked);
        }
        finally { FreeSpace.VolumeOverride = null; }
    }

    [Fact]
    public void FreeingSpaceDoesNotEraseAnotherSafetyStop()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "1");
        t.Write(Side.Left, "b.txt", "2");
        t.Job.ChangeLimit = 1;
        Pretend(t, 90);
        try
        {
            var analysis = t.Analyze();
            Assert.True(analysis.Plan.StorageBlocked);
            Pretend(t, 10);
            SyncEngine.ApplyStorageLimit(t.Job, analysis.Plan, t.Left, t.Right);
            Assert.False(analysis.Plan.StorageBlocked);
            Assert.Contains("limit of 1", analysis.Plan.SafetyBlock);
        }
        finally { FreeSpace.VolumeOverride = null; }
    }

    [Fact]
    public void RemovingFilesStillWorksOnADriveThatIsAlreadyFull()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "1");
        t.Write(Side.Left, "keep.txt", "2");
        t.Sync();
        t.Delete(Side.Left, "a.txt");
        Pretend(t, 97);
        try
        {
            t.Sync();
            Assert.False(t.Exists(Side.Right, "a.txt"));
        }
        finally { FreeSpace.VolumeOverride = null; }
    }

    [Fact]
    public void TheEstimateCountsOnlyWhatATargetDoesNotHaveYet()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "have.txt", "12345");
        t.Write(Side.Left, "new.txt", "123");
        t.Write(Side.Right, "have.txt", "12345");
        Assert.Equal(3, MultiTarget.ForJob(t.Job).Targets.Single().Need);
    }

    [Fact]
    public void ADeviceCannotFillTheBackupDrivePastThePcsLimit()
    {
        using var t = new TestBed();
        var store = new Receiver.DeviceStore(t.Right, new Receiver.DeviceRecord { Folder = "phone" });
        var upload = new UploadStart("session", "Photos", "a.jpg", 10, 0, new string('A', 64));
        Pretend(t, 90);
        try
        {
            var refused = Assert.Throws<Receiver.ReceiverException>(() => store.StartUpload(upload));
            Assert.StartsWith("Storage limit", refused.Message);
            Assert.False(store.StartUpload(upload, 95).Done);
        }
        finally { FreeSpace.VolumeOverride = null; }
    }
}
