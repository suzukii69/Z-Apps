using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

/// <summary>Taking jobs that are gone off the Device Monitor's list.</summary>
public class MonitorListTests
{
    private static JobProgress Job(string name) => new(name, JobProgress.Done, 1, 1, 0, 0, 0, 0, 0, 0);

    private static DeviceRecord Device() => new() { Id = "d1", Name = "PC", Platform = "Windows", Resources = { "Docs", "Photos" } };

    [Fact]
    public void A_job_stays_while_its_connected_computer_still_has_it()
    {
        var now = DateTime.UtcNow;
        var online = new DeviceStatus { Platform = "Windows", SeenUtc = now, Jobs = { new DeviceJob("Docs", false) } };
        Assert.NotNull(DeviceMonitor.WhyKeepJob(Device(), online, null, "Docs", now));
        Assert.Null(DeviceMonitor.WhyKeepJob(Device(), online, null, "Photos", now));            // deleted there
        Assert.Null(DeviceMonitor.WhyKeepJob(Device(), online, null, "Docs", now.AddHours(1)));  // gone away
    }

    [Fact]
    public void Removing_a_job_forgets_it_but_keeps_the_others()
    {
        using var bed = new TestBed();
        ReceiverConfig.Update(bed.Paths, c =>
        {
            var d = Device();
            d.Finished("Docs");
            d.Finished("Photos");
            c.Devices.Add(d);
        });
        DeviceMonitor.RecordProgress(bed.Paths, "d1", new BackupProgress("r", BackupProgress.Done, 0, 0, "", "", [Job("Docs"), Job("Photos")]));
        DeviceMonitor.RemoveJob(bed.Paths, "d1", "Docs");

        var device = ReceiverConfig.Load(bed.Paths).Devices.Single();
        Assert.Equal(["Photos"], device.Resources);
        Assert.Equal(["Photos"], device.JobTimes.Keys);
        Assert.Equal(["Photos"], DeviceMonitor.LoadProgress(bed.Paths, "d1")!.Report.Jobs.Select(j => j.Name));
    }

    [Fact]
    public void Removing_a_device_unpairs_it()
    {
        using var bed = new TestBed();
        ReceiverConfig.Update(bed.Paths, c => c.Devices.Add(Device()));
        DeviceMonitor.RemoveDevice(bed.Paths, "d1");
        Assert.Empty(ReceiverConfig.Load(bed.Paths).Devices);
    }

    [Theory]
    [InlineData("", "b,c,a")]
    [InlineData("az", "a,b,c")]
    [InlineData("za", "c,b,a")]
    [InlineData("new", "c,a,b")]
    [InlineData("old", "b,a,c")]     // never backed up counts as oldest
    public void Jobs_are_listed_in_the_chosen_order(string sort, string expected)
    {
        var at = new Dictionary<string, DateTime> { ["a"] = new(2026, 1, 1), ["c"] = new(2026, 2, 1) };
        var sorted = MonitorSort.Order([Job("b"), Job("c"), Job("a")], sort, j => at.TryGetValue(j.Name, out var t) ? t : null);
        Assert.Equal(expected, string.Join(",", sorted.Select(j => j.Name)));
    }
}
