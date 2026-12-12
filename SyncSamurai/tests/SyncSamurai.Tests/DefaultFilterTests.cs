using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using Xunit;

namespace SyncSamurai.Tests;

public class DefaultFilterTests
{
    [Fact]
    public void Clone_IsIndependentOfTheOriginal()
    {
        var a = new FilterOptions { Exclude = { "*.iso" }, Include = { "*.mp3" }, ExcludeHidden = true, ExcludeEmptyFolders = true, ExcludeTemp = false };
        var b = a.Clone();
        b.Exclude.Add("cache/");
        Assert.Single(a.Exclude);
        Assert.Equal(new[] { "*.iso", "cache/" }, b.Exclude);
        Assert.Equal(new[] { "*.mp3" }, b.Include);
        Assert.True(b.ExcludeHidden && b.ExcludeEmptyFolders && !b.ExcludeTemp);
    }

    [Fact]
    public void CommonClutter_IsExcludedByTheFilter()
    {
        var f = new PathFilter(new FilterOptions { Exclude = FilterOptions.CommonJunk.ToList() });
        Assert.True(f.IsExcluded("Photos/.DS_Store", false, FileAttributes.Normal));
        Assert.True(f.IsExcluded("Share/@eaDir", true, FileAttributes.Directory));
        Assert.True(f.IsExcluded("#recycle", true, FileAttributes.Directory));
        Assert.False(f.IsExcluded("Photos/holiday.jpg", false, FileAttributes.Normal));
    }

    [Fact]
    public void FolderRulesAndPatternsLiveTogether()
    {
        var lines = new List<string> { "*.iso", "/Music/" };
        var merged = FolderRules.Merge(lines, new[] { "Photos/2024" });
        Assert.Contains("*.iso", merged);
        Assert.Contains("/Photos/2024/", merged);
        Assert.DoesNotContain("/Music/", merged);
    }
}

public class GoodSyncStyleLineTests
{
    [Fact]
    public void NameAndPathPrefixes_BehaveLikeGoodSync()
    {
        var f = new PathFilter(new FilterOptions { ExcludeTemp = false, Exclude = { "name *._gstmp", "path /$RECYCLE.BIN", @"\Recovery" } });
        Assert.True(f.IsExcluded("a/b/file.txt._gstmp", false, FileAttributes.Normal));
        Assert.True(f.IsExcluded("$RECYCLE.BIN", true, FileAttributes.Directory));
        Assert.True(f.IsExcluded("Recovery", true, FileAttributes.Directory));
        Assert.False(f.IsExcluded("Docs/Recovery", true, FileAttributes.Directory));
    }
}
