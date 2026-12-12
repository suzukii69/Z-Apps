using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>Renames that only change letter case ("notes.txt" -> "NOTES.txt"), found while testing against a NAS.</summary>
public class CaseRenameTests
{
    private static string NameOnDisk(string root, string rel)
    {
        string dir = Path.GetDirectoryName(Path.Combine(root, rel))!;
        return Directory.EnumerateFileSystemEntries(dir)
            .Select(Path.GetFileName)
            .Single(n => string.Equals(n, Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase))!;
    }

    [Theory]
    [InlineData(Side.Left)]
    [InlineData(Side.Right)]
    public void TwoWay_FileCaseRename_FollowsToTheOtherSide(Side renamedOn)
    {
        using var t = new TestBed();
        t.Write(Side.Left, "notes.txt", "n");
        t.Sync();

        string root = renamedOn == Side.Left ? t.Left : t.Right;
        File.Move(Path.Combine(root, "notes.txt"), Path.Combine(root, "NOTES.txt"));
        var (_, r) = t.Sync();

        Assert.Equal(1, r.Moved);
        Assert.Equal(0, r.Copied);
        Assert.Equal("NOTES.txt", NameOnDisk(t.Left, "notes.txt"));
        Assert.Equal("NOTES.txt", NameOnDisk(t.Right, "notes.txt"));
        Assert.False(t.Analyze().Plan.HasWork);
    }

    [Fact]
    public void TwoWay_FolderCaseRename_RenamesOneFolder_NotEachFile()
    {
        using var t = new TestBed();
        t.Write(Side.Left, @"photos\a.jpg", "a");
        t.Write(Side.Left, @"photos\b.jpg", "b");
        t.Sync();

        Directory.Move(Path.Combine(t.Left, "photos"), Path.Combine(t.Left, "Photos"));
        var (_, r) = t.Sync();

        Assert.Equal(1, r.Moved);
        Assert.Equal("Photos", NameOnDisk(t.Right, "photos"));
        Assert.Equal("b", t.Read(Side.Right, @"Photos\b.jpg"));
        Assert.False(t.Analyze().Plan.HasWork);
    }

    [Fact]
    public void Backup_TargetTakesTheSourceCase_EvenOnFirstSync()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "Report.TXT", "same");
        t.Write(Side.Right, "report.txt", "same");

        t.Sync();

        Assert.Equal("Report.TXT", NameOnDisk(t.Right, "report.txt"));
    }

    [Fact]
    public void TwoWay_NeverSynced_DifferentCase_IsLeftAlone()
    {
        using var t = new TestBed();
        t.Write(Side.Left, "Report.txt", "same");
        t.Write(Side.Right, "REPORT.txt", "same");

        var (_, r) = t.Sync();

        Assert.Equal(0, r.Moved);
        Assert.Equal("REPORT.txt", NameOnDisk(t.Right, "report.txt"));
    }
}
