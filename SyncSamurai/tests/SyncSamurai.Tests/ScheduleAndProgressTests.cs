using SyncSamurai.Agent;
using SyncSamurai.App.ViewModels;
using SyncSamurai.Protocol;

namespace SyncSamurai.Tests;

public class ScheduleAndProgressTests
{
    private static readonly DateTime Last = new(2026, 1, 31, 12, 0, 0, DateTimeKind.Utc);

    private static AgentConfig With(string unit, int every)
    {
        var c = new AgentConfig { LastSuccessUtc = Last };
        Schedule.Set(c, unit, every);
        return c;
    }

    [Theory]
    [InlineData("seconds", 45, "2026-01-31T12:00:45")]
    [InlineData("minutes", 5, "2026-01-31T12:05:00")]
    [InlineData("hours", 6, "2026-01-31T18:00:00")]
    [InlineData("days", 3, "2026-02-03T12:00:00")]
    [InlineData("weekly", 9, "2026-02-07T12:00:00")]
    [InlineData("biweekly", 9, "2026-02-14T12:00:00")]
    [InlineData("monthly", 9, "2026-02-28T12:00:00")]
    [InlineData("yearly", 9, "2027-01-31T12:00:00")]
    public void Next_backup_follows_the_unit(string unit, int every, string expected)
    {
        var c = With(unit, every);
        var next = DateTime.Parse(expected);
        Assert.Equal(next, Schedule.Next(c));
        Assert.False(Schedule.IsDue(c, next.AddSeconds(-1)));
        Assert.True(Schedule.IsDue(c, next));
    }

    [Fact]
    public void Settings_from_before_7_0_keep_their_hours()
    {
        Assert.Equal(("hours", 6), Schedule.Of(new AgentConfig()));
        Assert.Equal(("none", 0), Schedule.Of(new AgentConfig { EveryHours = 0 }));
        Assert.Null(Schedule.Next(new AgentConfig { EveryHours = 0 }));
    }

    [Fact]
    public void Very_short_waits_are_raised_to_the_minimum()
    {
        Assert.Equal(("seconds", Schedule.MinimumSeconds), Schedule.Of(With("seconds", 1)));
        Assert.Throws<InvalidOperationException>(() => With("fortnights", 1));
    }

    [Fact]
    public void Monitor_shows_size_progress_and_duration()
    {
        var now = DateTime.UtcNow;
        var job = new JobProgress("Documents", JobProgress.Sending, 10, 4096, 4, 2048, 2, 1024, 0, 65_000);
        var model = new MonitorDevice { Id = "a" };
        var report = new BackupProgress("r", BackupProgress.Running, Api.ToUnixMs(now), 65_000, "a.txt", "", [job]);
        model.Update(new() { Name = "Laptop", Platform = "Windows" }, null, new() { ReceivedUtc = now, Report = report }, now);
        Assert.True(model.IsRunning);
        Assert.Equal(50, model.Percent);
        Assert.Contains("10 files, 4.0 KB", model.Totals);
        Assert.Contains("1 min 5 s", model.Timing);
        Assert.Equal("Sending", Assert.Single(model.Jobs).Status);

        // no word for a while: the backup is not shown as running forever
        model.Update(new() { Name = "Laptop" }, null, new() { ReceivedUtc = now, Report = report }, now + MonitorDevice.LostAfter);
        Assert.False(model.IsRunning);
        Assert.True(model.IsProblem);
        Assert.StartsWith("Lost contact", model.State);
    }
}
