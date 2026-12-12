using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Tests;

public class PathFilterTests
{
    private static PathFilter Make(string[]? include = null, string[]? exclude = null) =>
        new(new FilterOptions { Include = include?.ToList() ?? new(), Exclude = exclude?.ToList() ?? new() });

    [Theory]
    [InlineData("*.iso", @"a\b\disk.iso", false, true)]
    [InlineData("*.iso", @"a\b\disk.isox", false, false)]
    [InlineData("cache/", @"x\cache", true, true)]
    [InlineData("cache/", @"x\cache", false, false)]          // folder-only rule ignores files named cache
    [InlineData("Photos/2024/**", @"Photos\2024\jan\a.jpg", false, true)]
    [InlineData("Photos/2024/**", @"Old\Photos\2024\a.jpg", false, false)] // anchored at job root
    [InlineData("**/node_modules/", @"src\app\node_modules", true, true)]
    [InlineData("**/node_modules/", @"node_modules", true, true)]
    [InlineData("file?.txt", "file1.txt", false, true)]
    [InlineData("file?.txt", "file12.txt", false, false)]
    public void ExcludePatterns(string pattern, string path, bool isDir, bool excluded)
    {
        Assert.Equal(excluded, Make(exclude: new[] { pattern }).IsExcluded(path, isDir, FileAttributes.Normal));
    }

    [Fact]
    public void IncludeRules_ApplyToFilesOnly()
    {
        var f = Make(include: new[] { "*.jpg" });
        Assert.False(f.IsExcluded(@"pics\a.jpg", false, FileAttributes.Normal));
        Assert.True(f.IsExcluded(@"pics\a.txt", false, FileAttributes.Normal));
        Assert.False(f.IsExcluded("pics", true, FileAttributes.Directory)); // folders still walked
    }

    [Fact]
    public void OwnDataFolderAndTempFiles_AlwaysExcluded()
    {
        var f = Make();
        Assert.True(f.IsExcluded("_ssync", true, FileAttributes.Directory));
        Assert.True(f.IsExcluded(@"a\b.mkv.ssync-tmp", false, FileAttributes.Normal));
        Assert.False(f.IsExcluded(@"sub\_ssync", true, FileAttributes.Directory)); // only at the job root
    }
}
