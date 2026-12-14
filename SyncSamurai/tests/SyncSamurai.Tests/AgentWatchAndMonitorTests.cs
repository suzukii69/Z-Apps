using SyncSamurai.Agent;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

/// <summary>Noticing changed files on a device, and the PC deciding when to ask for a backup.</summary>
[Collection("agent-folders")]
public sealed class AgentWatchAndMonitorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ss-watch-" + Guid.NewGuid().ToString("N"));

    public AgentWatchAndMonitorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs", "Cache"));
        Environment.SetEnvironmentVariable("SSAGENT_HOME", Path.Combine(_root, "home"));
        ChangeWatcher.Stop();
    }

    public void Dispose()
    {
        ChangeWatcher.Stop();
        Environment.SetEnvironmentVariable("SSAGENT_HOME", null);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private AgentConfig Paired()
    {
        var c = new AgentConfig { Server = "pc:1", Fingerprint = "ab" };
        c.SetToken("t");
        c.Resources.Add(new ResourceConfig { Name = "Docs", Path = Path.Combine(_root, "docs"), Exclude = { "*.tmp", "Cache/" } });
        return c;
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 100; i++) { if (condition()) return true; await Task.Delay(50); }
        return false;
    }

    [Fact]
    public async Task A_changed_file_marks_its_job_but_left_out_files_do_not()
    {
        ChangeWatcher.Apply(Paired());
        File.WriteAllText(Path.Combine(_root, "docs", "scratch.tmp"), "x");
        File.WriteAllText(Path.Combine(_root, "docs", "Cache", "thumb.jpg"), "x");
        await Task.Delay(600);
        Assert.Empty(ChangeWatcher.Changed);

        File.WriteAllText(Path.Combine(_root, "docs", "letter.txt"), "hello");
        Assert.True(await Eventually(() => ChangeWatcher.Changed.SequenceEqual(new[] { "Docs" })));
    }

    [Fact]
    public void A_job_is_synced_after_a_quiet_moment_and_stays_marked_if_it_changed_meanwhile()
    {
        var t = DateTime.UtcNow;
        TimeSpan quiet = TimeSpan.FromSeconds(30), longest = TimeSpan.FromMinutes(5);
        ChangeWatcher.Mark("Docs", t);
        Assert.Empty(ChangeWatcher.Ready(t.AddSeconds(10), _ => quiet, longest));
        Assert.Single(ChangeWatcher.Ready(t.AddSeconds(31), _ => quiet, longest));
        ChangeWatcher.Mark("Docs", t.AddSeconds(300)); // never quiet, but waiting long enough
        Assert.Single(ChangeWatcher.Ready(t.AddSeconds(301), _ => quiet, longest));

        ChangeWatcher.BackedUp("Docs", t.AddSeconds(100)); // the backup began before the last change
        Assert.Single(ChangeWatcher.Changed);
        ChangeWatcher.BackedUp("Docs", t.AddSeconds(400));
        Assert.Empty(ChangeWatcher.Changed);
    }

    [Fact]
    public void Deleting_or_switching_off_a_job_forgets_its_changes()
    {
        var c = Paired();
        ChangeWatcher.Apply(c);
        ChangeWatcher.Mark("Docs", DateTime.UtcNow);
        c.Resources.Clear();
        ChangeWatcher.Apply(c);
        Assert.Empty(ChangeWatcher.Changed);
    }

    private static DeviceStatus Online(DateTime now, bool changed = false) => new()
    {
        SeenUtc = now, Platform = "Windows", AllowRequests = true, LastBackupUtc = now.AddHours(-1),
        Jobs = new() { new DeviceJob("Docs", changed) },
    };

    [Fact]
    public void The_PC_asks_only_when_there_is_something_to_ask_about()
    {
        var now = DateTime.UtcNow;
        var device = new DeviceRecord { Name = "Laptop" };
        string? Why(DeviceStatus? s) => DeviceMonitor.WhyBackUp(device, s, 24, now);

        Assert.Null(Why(null));
        Assert.Null(Why(Online(now)));
        Assert.Contains("Docs", Why(Online(now, changed: true)));

        var old = Online(now);
        old.LastBackupUtc = now.AddDays(-3);
        Assert.Contains("3 days", Why(old));
        Assert.Null(DeviceMonitor.WhyBackUp(device, old, 0, now));

        old.LastBackupUtc = null;
        Assert.Contains("never", Why(old));

        foreach (var spoil in new Action<DeviceStatus>[]
                 { s => s.SeenUtc = now.AddMinutes(-30), s => s.Running = true, s => s.AllowRequests = false, s => s.Watching = true, s => s.Jobs.Clear() })
        {
            var s = Online(now, changed: true);
            spoil(s);
            Assert.Null(Why(s));
        }
        device.Watch = false;
        Assert.Null(Why(Online(now, changed: true)));
    }

    [Fact]
    public void A_request_is_picked_up_once()
    {
        var paths = new AppPaths(Path.Combine(_root, "pc"));
        string id = Guid.NewGuid().ToString("N");
        Assert.False(DeviceMonitor.TakeRequest(paths, id));
        DeviceMonitor.RequestBackup(paths, id);
        Assert.True(DeviceMonitor.IsRequested(paths, id));
        Assert.True(DeviceMonitor.TakeRequest(paths, id));
        Assert.False(DeviceMonitor.TakeRequest(paths, id));
        Assert.Throws<ArgumentException>(() => DeviceMonitor.RequestBackup(paths, @"..\escape"));
    }

    [Theory]
    [InlineData(30, OverdueUnit.Minutes, 30 * 60)]
    [InlineData(2, OverdueUnit.Hours, 2 * 3600)]
    [InlineData(3, OverdueUnit.Days, 3 * 86400)]
    [InlineData(1, OverdueUnit.Weeks, 7 * 86400)]
    [InlineData(1, OverdueUnit.BiWeekly, 14 * 86400)]
    [InlineData(2, OverdueUnit.Months, 60 * 86400)]
    [InlineData(1, OverdueUnit.SemiAnnual, 182 * 86400)]
    [InlineData(2, OverdueUnit.Years, 730 * 86400)]
    public void The_overdue_period_can_be_given_in_any_unit(int amount, OverdueUnit unit, double seconds)
    {
        Assert.Equal(seconds, OverduePeriods.Span(amount, unit).TotalSeconds);
        Assert.Equal(seconds, new ReceiverConfig { OverdueAmount = amount, OverdueUnit = unit }.OverdueAfter.TotalSeconds);
    }

    [Fact]
    public void An_older_settings_file_with_only_hours_still_works_and_zero_means_never()
    {
        Assert.Equal(TimeSpan.FromHours(48), new ReceiverConfig { OverdueHours = 48 }.OverdueAfter);
        Assert.Equal(TimeSpan.Zero, new ReceiverConfig { OverdueAmount = 0, OverdueUnit = OverdueUnit.Years }.OverdueAfter);
        Assert.Equal(TimeSpan.Zero, OverduePeriods.Span(-5, OverdueUnit.Days));
        Assert.True(OverduePeriods.Span(int.MaxValue, OverdueUnit.Years) < TimeSpan.MaxValue);
    }

    [Fact]
    public void A_long_overdue_period_asks_with_a_readable_age()
    {
        var now = DateTime.UtcNow;
        var device = new DeviceRecord { Name = "Laptop" };
        var s = Online(now);
        s.LastBackupUtc = now.AddDays(-400);
        Assert.Contains("1 year", DeviceMonitor.WhyBackUp(device, s, OverduePeriods.Span(1, OverdueUnit.Years), now));
        s.LastBackupUtc = now.AddDays(-100);
        Assert.Null(DeviceMonitor.WhyBackUp(device, s, OverduePeriods.Span(1, OverdueUnit.SemiAnnual), now));
        Assert.Contains("3 months", DeviceMonitor.WhyBackUp(device, s, OverduePeriods.Span(2, OverdueUnit.Months), now));
        s.LastBackupUtc = now.AddMinutes(-45);
        Assert.Contains("45 minutes", DeviceMonitor.WhyBackUp(device, s, OverduePeriods.Span(30, OverdueUnit.Minutes), now));
    }
}
