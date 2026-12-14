using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>"Run every N seconds, minutes or hours", and jobs saved when it could only be minutes.</summary>
public sealed class EveryIntervalTests
{
    [Theory]
    [InlineData(30, IntervalUnit.Seconds, 30, "every 30 s")]
    [InlineData(15, IntervalUnit.Minutes, 900, "every 15 min")]
    [InlineData(120, IntervalUnit.Minutes, 7200, "every 2 h")]
    [InlineData(3, IntervalUnit.Hours, 10800, "every 3 h")]
    public void EachUnitGivesItsIntervalAndText(int every, IntervalUnit unit, int seconds, string text)
    {
        var a = new AutomationOptions { Enabled = true, Every = every, EveryUnit = unit };
        Assert.Equal(TimeSpan.FromSeconds(seconds), a.Interval());
        Assert.Equal(text, a.Describe());
    }

    [Fact]
    public void AJobSavedWithMinutesKeepsItsTimerAndIsRewrittenInTheNewForm()
    {
        var old = JsonSerializer.Deserialize<AutomationOptions>("""{"Enabled":true,"EveryMinutes":45}""", JobStore.Json)!;
        Assert.Equal((45, IntervalUnit.Minutes), (old.Every, old.EveryUnit));
        string saved = JsonSerializer.Serialize(old, JobStore.Json);
        Assert.DoesNotContain("EveryMinutes", saved);
        var again = JsonSerializer.Deserialize<AutomationOptions>(saved, JobStore.Json)!;
        Assert.Equal((45, IntervalUnit.Minutes), (again.Every, again.EveryUnit));
    }

    [Fact]
    public void SecondsSurviveSavingAndReading()
    {
        var a = new AutomationOptions { Every = 20, EveryUnit = IntervalUnit.Seconds };
        var back = JsonSerializer.Deserialize<AutomationOptions>(JsonSerializer.Serialize(a, JobStore.Json), JobStore.Json)!;
        Assert.Equal((20, IntervalUnit.Seconds), (back.Every, back.EveryUnit));
    }
}
