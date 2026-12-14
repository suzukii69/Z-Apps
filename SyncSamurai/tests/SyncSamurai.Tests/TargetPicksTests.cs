using SyncSamurai.Core;

namespace SyncSamurai.Tests;

public class TargetPicksTests
{
    private static TargetPicks Picks() => new(@"C:\Data\Photos", new[] { @"D:\Backup" });

    [Fact]
    public void Several_drives_are_taken_in_the_order_ticked_and_numbered_after_the_targets_there_already()
    {
        var picks = Picks();
        Assert.True(picks.Tick(@"S:\"));
        Assert.True(picks.Tick(@"Q:\"));
        Assert.Equal(new[] { @"S:\", @"Q:\" }, picks.Chosen);
        Assert.Equal(2, picks.NumberOf(0));
        Assert.Equal(3, picks.NumberOf(1));
    }

    [Theory]
    [InlineData(@"C:\", "Overlaps the source")]
    [InlineData(@"C:\Data\Photos\2026", "Overlaps the source")]
    [InlineData(@"D:\Backup", "Already target 1")]
    [InlineData(@"D:\", "Overlaps target 1")]
    public void The_source_and_existing_targets_cannot_be_ticked(string path, string why)
    {
        var picks = Picks();
        Assert.Equal(why, picks.WhyNot(path));
        Assert.False(picks.Tick(path));
        Assert.Empty(picks.Chosen);
    }

    [Fact]
    public void A_folder_inside_a_ticked_drive_cannot_also_be_ticked_until_the_drive_is_unticked()
    {
        var picks = Picks();
        picks.Tick(@"Q:\");
        Assert.Equal("Overlaps target 2", picks.WhyNot(@"Q:\Photos"));
        Assert.Null(picks.WhyNot(@"Q:\"));   // the ticked one stays enabled, so it can be unticked
        picks.Untick(@"q:\");
        Assert.True(picks.Tick(@"Q:\Photos"));
    }
}
