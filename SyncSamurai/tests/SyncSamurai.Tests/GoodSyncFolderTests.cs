using SyncSamurai.Core;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>GoodSync's "_gsdata_" folders are left out unless a job says otherwise.</summary>
public sealed class GoodSyncFolderTests
{
    [Fact]
    public void TheyAreSkippedAtEveryDepthAndCanBeTurnedBackOn()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "a.txt", "a");
        t.Write(Side.Left, @"_gsdata_\state", "x");
        t.Write(Side.Left, @"Photos\_GSData_\_saved_\old.jpg", "x");
        t.Sync();
        Assert.Equal("a", t.Read(Side.Right, "a.txt"));
        Assert.Null(t.Read(Side.Right, @"_gsdata_\state"));
        Assert.Null(t.Read(Side.Right, @"Photos\_GSData_\_saved_\old.jpg"));

        t.Job.Filters.ExcludeGoodSyncData = false;
        t.Sync();
        Assert.Equal("x", t.Read(Side.Right, @"_gsdata_\state"));
    }

    [Fact]
    public void CopiesMadeBeforeAreLeftWhereTheyAreNotDeleted()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Job.Filters.ExcludeGoodSyncData = false;
        t.Write(Side.Left, @"_gsdata_\state", "x");
        t.Sync();
        t.Job.Filters.ExcludeGoodSyncData = true;
        Assert.Equal(0, t.Analyze().Plan.DeleteCount);
        t.Sync();
        Assert.Equal("x", t.Read(Side.Right, @"_gsdata_\state"));
    }

    [Fact]
    public void JobsSavedBeforeThisSkipThemToo() =>
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<FilterOptions>("{}", JobStore.Json)!.ExcludeGoodSyncData);
}
