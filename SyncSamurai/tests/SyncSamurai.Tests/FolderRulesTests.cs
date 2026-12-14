using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using Xunit;

namespace SyncSamurai.Tests;

public class FolderRulesTests
{
    [Fact]
    public void Folder_rules_are_recognised_and_other_patterns_are_not()
    {
        Assert.True(FolderRules.IsFolderRule("/Photos/2024/", out var rel));
        Assert.Equal("Photos/2024", rel);
        Assert.False(FolderRules.IsFolderRule("*.iso", out _));
        Assert.False(FolderRules.IsFolderRule("cache/", out _));
        Assert.False(FolderRules.IsFolderRule("/Photos/**", out _));
    }

    [Fact]
    public void Merge_keeps_other_patterns_replaces_old_folder_rules_and_skips_covered_folders()
    {
        var lines = new[] { "*.iso", "/Old/", "cache/" };
        var merged = FolderRules.Merge(lines, new[] { "Games", "Games/Saves", "Docs/Temp" });
        Assert.Equal(new[] { "*.iso", "cache/", "/Docs/Temp/", "/Games/" }, merged);
    }

    [Fact]
    public void A_folder_rule_excludes_that_folder_only_at_the_top_level()
    {
        var f = new PathFilter(new FilterOptions { Exclude = { FolderRules.Rule("Games") } });
        Assert.True(f.IsExcluded("Games", true, FileAttributes.Directory));
        Assert.False(f.IsExcluded("Other/Games", true, FileAttributes.Directory));   // same name deeper down stays
        Assert.False(f.IsExcluded("Docs", true, FileAttributes.Directory));
        var nested = new PathFilter(new FilterOptions { Exclude = { FolderRules.Rule("Docs/Temp") } });
        Assert.True(nested.IsExcluded("Docs/Temp", true, FileAttributes.Directory));
        Assert.False(nested.IsExcluded("Docs/Keep", true, FileAttributes.Directory));
    }
}
