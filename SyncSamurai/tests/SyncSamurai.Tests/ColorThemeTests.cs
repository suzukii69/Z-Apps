using SyncSamurai.Core;

namespace SyncSamurai.Tests;

/// <summary>No theme may put light text on a light background or dark text on a dark one, anywhere along a gradient.</summary>
public sealed class ColorThemeTests
{
    public static IEnumerable<object[]> Themes => ColorThemes.All.Select(t => new object[] { t.Id });

    [Theory, MemberData(nameof(Themes))]
    public void EveryTextColourIsReadableOnEveryBackground(string id)
    {
        var t = ColorThemes.Find(id)!;
        var backgrounds = new[] { t.Window, t.Header, t.Sidebar }.SelectMany(b => new[] { b.From, b.To })
            .Concat(new[] { t.Panel, t.Hover, t.Selection }).ToList();
        var texts = new Dictionary<string, string> { ["Text"] = t.Text, ["Dim"] = t.Dim, ["Accent"] = t.Accent };
        foreach (var (name, colour) in ColorThemes.StatusColors(t.Dark)) texts[name] = colour;

        var poor = from text in texts
                   from bg in backgrounds
                   let ratio = ColorThemes.Contrast(text.Value, bg)
                   where ratio < (text.Key is "Text" or "Dim" ? 4.5 : bg == t.Selection ? 3.0 : 4.5)
                   select $"{text.Key} {text.Value} on {bg}: {ratio:0.0}";
        Assert.Empty(poor);
        Assert.All(new[] { t.Button.From, t.Button.To }, c => Assert.True(ColorThemes.Contrast("#FFFFFF", c) >= 4.5, $"white on {c}"));
    }

    [Fact]
    public void BarColoursThatWouldVanishAreNotOffered()
    {
        Assert.DoesNotContain(BarColors.For(dark: false), c => c.Id == "White");
        Assert.DoesNotContain(BarColors.For(dark: true), c => c.Id == "Black");
        Assert.Contains(BarColors.For(dark: false), c => c.Id == "Black");
        foreach (var id in new[] { "", "Green", "NeonGreen", "Yellow", "Orange", "Blue", "Gray", "DarkGray" })
        {
            Assert.Contains(BarColors.For(false), c => c.Id == id);
            Assert.Contains(BarColors.For(true), c => c.Id == id);
        }
    }

    [Fact]
    public void ThemesAreDistinctAndCoverBothLightAndDark()
    {
        Assert.Equal(ColorThemes.All.Count, ColorThemes.All.Select(t => t.Id).Distinct().Count());
        Assert.Contains(ColorThemes.All, t => t.Dark);
        Assert.Contains(ColorThemes.All, t => !t.Dark);
    }
}
