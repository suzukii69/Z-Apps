using SyncSamurai.Core;

namespace SyncSamurai.Tests;

public class JobRulesTests
{
    [Theory]
    [InlineData(@"D:\Photos", @"\\NAS\Backups\Photos")]
    [InlineData(@"[WORKDATA]:\Backups", @"E:\Data")]
    [InlineData(@"G:\", @"[Media-Disk-BKUP-20TB]:\")]
    [InlineData(@"D:\Photos", @"D:\Photos2")]                  // a similar name isn't "inside"
    public void GoodFolderPairsPass(string left, string right) => Assert.Null(JobRules.CheckFolders(left, right));

    [Theory]
    [InlineData(@"D:\Photos", @"D:\Photos")]                   // same folder
    [InlineData(@"D:\Photos", @"D:\Photos\Backup")]            // right inside left
    [InlineData(@"D:\Photos\2024", @"d:\photos")]              // left inside right, any case
    [InlineData(@"Photos", @"D:\Backup")]                      // not a full path
    [InlineData(@"", @"D:\Backup")]                            // missing
    public void BadFolderPairsAreRefused(string left, string right) => Assert.NotNull(JobRules.CheckFolders(left, right));

    [Fact]
    public void PastedPathsAreTidied() => Assert.Equal(@"\\NAS\Share\Folder", JobRules.CleanPath("  \"\\\\NAS\\Share\\Folder\" "));
}
