using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Tests;

/// <summary>Offering "[LABEL]:\folder" for removable drives, and keeping a job's history when the letter changes.</summary>
[Collection("fake volumes")]
public sealed class PortablePathTests : IDisposable
{
    public PortablePathTests() => PortableDrives.ListOverride = () => new[]
    {
        new PortableDrives.Drive(@"C:\", "System", false),
        new PortableDrives.Drive(@"Q:\", "Test-Backup", true),
        new PortableDrives.Drive(@"R:\", "", true),
        new PortableDrives.Drive(@"S:\", "Twin", true),
        new PortableDrives.Drive(@"T:\", "twin", true),
    };

    public void Dispose()
    {
        PortableDrives.ListOverride = null;
        VolumePath.FindOverride = null;
    }

    [Theory]
    [InlineData(@"Q:\Backups\Photos", @"[Test-Backup]:\Backups\Photos")]
    [InlineData(@"q:\", @"[Test-Backup]:\")]
    [InlineData(@"C:\Backups", null)]   // stays put
    [InlineData(@"R:\Backups", null)]   // no volume name
    [InlineData(@"S:\Backups", null)]   // two drives share the name
    [InlineData(@"\\nas\share", null)]
    [InlineData(@"[Test-Backup]:\x", null)]
    public void OnlyARemovableDriveWithItsOwnNameIsOffered(string path, string? expected) =>
        Assert.Equal(expected, PortableDrives.FormOf(path));

    [Fact]
    public void HistorySurvivesSwitchingToAPortablePathAndANewDriveLetter()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        string first = t.Right, second = Path.Combine(t.Root, "moved");
        t.Write(Side.Left, "a.txt", "one");
        t.Sync();

        // The same folder, now written by its drive's name.
        string at = first;
        VolumePath.FindOverride = _ => at;
        t.Job.RightPath = @"[Stick]:\";
        Assert.False(t.Analyze().StateWasReset);

        // The drive comes back under another letter: the delete is still understood.
        Directory.Move(first, second);
        at = second;
        File.Delete(Path.Combine(t.Left, "a.txt"));
        var analysis = t.Analyze();
        Assert.False(analysis.StateWasReset);
        Assert.Equal(1, analysis.Plan.DeleteCount);
    }

    [Fact]
    public void AnUnpluggedPortableDriveReadsAsNotConnected()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        VolumePath.FindOverride = _ => null;
        t.Job.RightPath = @"[Gone]:\x";
        Assert.Throws<SideUnavailableException>(() => t.Analyze());
    }
}
