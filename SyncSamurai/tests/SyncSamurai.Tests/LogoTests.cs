using SyncSamurai.Core;

namespace SyncSamurai.Tests;

public class LogoTests
{
    [Fact]
    public void TwentyLogosEachWithItsOwnIdAndName()
    {
        Assert.Equal(20, Logos.All.Count);
        Assert.Equal(20, Logos.All.Select(l => l.Id).Distinct().Count());
        Assert.Equal(20, Logos.All.Select(l => l.Name).Distinct().Count());
        Assert.Contains(Logos.All, l => l.Id == Logos.Default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gone-in-a-later-version")]
    [InlineData(@"..\..\x")]
    public void AnUnknownSavedChoiceFallsBackToTheStandardLogo(string? saved) =>
        Assert.Equal(Logos.Default, Logos.Find(saved));

    [Fact]
    public void EveryLogoHasItsPictureAndIcon()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "assets", "logos"))) root = root.Parent;
        Assert.NotNull(root);
        foreach (var logo in Logos.All)
        {
            Assert.True(File.Exists(Path.Combine(root!.FullName, "assets", "logos", logo.Id + ".png")), logo.Id + ".png");
            Assert.True(File.Exists(Path.Combine(root.FullName, "assets", "logos", logo.Id + ".ico")), logo.Id + ".ico");
        }
    }
}
