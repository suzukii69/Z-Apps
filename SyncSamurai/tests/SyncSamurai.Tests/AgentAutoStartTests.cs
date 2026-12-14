using SyncSamurai.Agent;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

/// <summary>What starts and holds an agent job, and the starts and stops the PC sends.</summary>
public class AgentAutoStartTests
{
    private static readonly DateTime Start = new DateTime(2026, 3, 2, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();   // a Monday

    private static AgentConfig Config(JobAuto auto) => new() { Resources = { new ResourceConfig { Name = "Docs", Path = "x", Auto = auto } } };

    [Fact]
    public void A_time_of_day_is_due_once_it_passes_and_until_the_job_ran()
    {
        var cfg = Config(new JobAuto { DailyTimes = { "12:10" } });
        var t = new Triggers(Start);
        Assert.Empty(t.Due(cfg, Start, true, _ => true));
        Assert.Empty(t.Due(cfg, Start.AddMinutes(11), false, _ => true));   // the PC is away: owed, not started
        Assert.Equal(["Docs"], t.Due(cfg, Start.AddMinutes(30), true, _ => true));
        t.Ran(["Docs"]);
        Assert.Empty(t.Due(cfg, Start.AddMinutes(31), true, _ => true));
    }

    [Fact]
    public void Pause_all_drops_starts_instead_of_saving_them_up()
    {
        var cfg = Config(new JobAuto { OnStart = true, OnConnect = true });
        cfg.AutomationPaused = true;
        var t = new Triggers(Start);
        Assert.Empty(t.Due(cfg, Start.AddSeconds(1), true, _ => true));
        cfg.AutomationPaused = false;
        Assert.Empty(t.Due(cfg, Start.AddSeconds(2), true, _ => true));
    }

    [Fact]
    public void Coming_back_starts_a_job_but_the_first_look_does_not()
    {
        var cfg = Config(new JobAuto { OnConnect = true });
        var t = new Triggers(Start);
        Assert.Empty(t.Due(cfg, Start, null, _ => true));
        Assert.Empty(t.Due(cfg, Start.AddSeconds(5), true, _ => true));
        Assert.Empty(t.Due(cfg, Start.AddSeconds(10), true, _ => false));
        Assert.Equal(["Docs"], t.Due(cfg, Start.AddSeconds(15), true, _ => true));
    }

    [Fact]
    public void A_job_switched_off_is_never_due()
    {
        var cfg = Config(new JobAuto { Off = true, OnStart = true });
        cfg.ScheduleUnit = "hours";
        cfg.ScheduleEvery = 1;
        Assert.Empty(new Triggers(Start).Due(cfg, Start.AddSeconds(1), true, _ => true));
        Assert.Empty(Schedule.Due(cfg, Start));
    }

    [Theory]
    [InlineData(20, 100, 10, true)]
    [InlineData(9, 20, 10, false)]     // fewer than 10 changed files never stop a job
    [InlineData(20, 100, 50, false)]
    [InlineData(20, 100, 0, false)]    // no limit
    public void Too_many_changed_files_hold_a_job_back(int changed, int total, int limit, bool held)
    {
        var res = new ResourceConfig { Name = "Docs", Auto = new JobAuto { MaxChangePercent = limit } };
        var there = Enumerable.Range(0, total).Select(i => new RemoteFile($"f{i}", 10, 1000, "")).ToList();
        var here = Enumerable.Range(0, total).Select(i => new BackupRunner.LocalFile($"f{i}", "", i < changed ? 11 : 10, 1000)).ToList();
        Assert.Equal(held, BackupRunner.TooMuchChanged(res, here, true, there) is not null);
    }

    [Fact]
    public void Removed_files_count_as_changed_only_when_deletes_are_mirrored_and_the_listing_is_whole()
    {
        var res = new ResourceConfig { Name = "Docs", MirrorDeletes = true, Auto = new JobAuto { MaxChangePercent = 10 } };
        var there = Enumerable.Range(0, 20).Select(i => new RemoteFile($"f{i}", 10, 1000, "")).ToList();
        Assert.NotNull(BackupRunner.TooMuchChanged(res, [], true, there));
        Assert.Null(BackupRunner.TooMuchChanged(res, [], false, there));
        res.MirrorDeletes = false;
        Assert.Null(BackupRunner.TooMuchChanged(res, [], true, there));
    }

    [Fact]
    public void Settings_from_outside_are_brought_into_range()
    {
        var a = JobAuto.Clean(new JobAuto { DailyTimes = { "7:05", "99:99", "x", "07:05" }, MaxChangePercent = 500, StartDelaySeconds = -1, Days = { (DayOfWeek)9 } });
        Assert.Equal(["07:05"], a.DailyTimes);
        Assert.Empty(a.Days);
        Assert.Equal(100, a.MaxChangePercent);
        Assert.Equal(0, a.StartDelaySeconds);
    }

    [Fact]
    public void A_newer_command_replaces_the_older_one_and_old_ones_are_not_sent()
    {
        using var bed = new TestBed();
        var paths = bed.Paths;
        ReceiverConfig.Update(paths, c => c.Devices.Add(new DeviceRecord { Id = "d1", Name = "PC", Platform = "Windows" }));
        DeviceMonitor.Send(paths, "d1", DeviceCommand.Start, "Docs");
        DeviceMonitor.Send(paths, "d1", DeviceCommand.Stop, "Docs");
        var device = ReceiverConfig.Load(paths).Devices.Single();
        Assert.Equal(DeviceCommand.Stop, DeviceMonitor.Commands(device, DateTime.UtcNow).Single().Action);
        Assert.Empty(DeviceMonitor.Commands(device, DateTime.UtcNow.AddHours(1)));
    }

    [Theory]
    [InlineData("1.2.6(Beta)", true)]
    [InlineData("1.3.0", true)]
    [InlineData("1.2.5(Beta)", false)]
    [InlineData("", false)]
    public void Only_newer_agents_can_stop_and_start_single_jobs(string version, bool can) =>
        Assert.Equal(can, AgentVersions.CanStartAndStop(version));
}
