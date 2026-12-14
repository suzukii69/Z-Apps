using System.Net;
using System.Net.Sockets;
using SyncSamurai.Agent;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;
using Xunit;

namespace SyncSamurai.Tests;

/// <summary>A real agent talking to a real receiver on this computer: pairing, a backup and a job made on the PC.</summary>
[Collection("agent-folders")]
public sealed class ReceiverConnectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssconnect").FullName;

    public ReceiverConnectionTests()
    {
        Environment.SetEnvironmentVariable("SSAGENT_HOME", Path.Combine(_root, "agent"));
        Environment.SetEnvironmentVariable("SYNCSAMURAI_RECEIVER_LOOPBACK", "1");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SSAGENT_HOME", null);
        Environment.SetEnvironmentVariable("SYNCSAMURAI_RECEIVER_LOOPBACK", null);
        Directory.Delete(_root, recursive: true);
    }

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void EachJobKeepsItsOwnScheduleAndTheOthersFollowTheOneForAll()
    {
        var earlier = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var c = new AgentConfig
        {
            ScheduleUnit = "hours", ScheduleEvery = 6, LastSuccessUtc = earlier,
            Resources = { new ResourceConfig { Name = "Often", ScheduleUnit = "minutes", ScheduleEvery = 10 }, new ResourceConfig { Name = "Usual" },
                          new ResourceConfig { Name = "Never", ScheduleUnit = "none" } },
        };

        var later = earlier.AddMinutes(15);
        Assert.Equal("Often", Assert.Single(Schedule.Due(c, later)).Name);

        // Backing up the quick one must not put off the others.
        Schedule.Record(c, new[] { "Often" }, later);
        Assert.Empty(Schedule.Due(c, later));
        Assert.Equal(new[] { "Often", "Usual" }, Schedule.Due(c, earlier.AddHours(6)).Select(r => r.Name));
    }

    [Fact]
    public void OneJobCanAskForAShutdownOnItsOwn()
    {
        var c = new AgentConfig { AfterBackup = "none" };
        var jobs = new[] { new ResourceConfig(), new ResourceConfig { AfterBackup = "shutdown" } };
        Assert.Equal("shutdown", PowerControl.Wanted(c, jobs));
        Assert.Equal("none", PowerControl.Wanted(c, jobs[..1]));
    }

    [Fact]
    public async Task ThePcChangesAJobMadeOnTheComputerOnlyWhenThatIsAllowed()
    {
        var paths = new AppPaths(Dir("pc"));
        ReceiverConfig.Update(paths, c => c.BackupRoot = Dir("store"));
        string code = ReceiverConfig.StartPairing(paths);
        await using var host = new ReceiverHost(paths, _ => { });
        await host.StartAsync(FreePort());
        await Pairing.PairAsync($"127.0.0.1:{host.Port}", code, "Laptop", host.Fingerprint, CancellationToken.None);
        AgentConfig.Update(c => c.Resources = new() { new ResourceConfig { Name = "Docs", Path = Dir("docs") } });
        string id = ReceiverConfig.Load(paths).Devices[0].Id;
        var change = new JobChange("c1", "Docs", new DeviceJobSettings(true, false, new() { "*.iso" }, "days", 2, 500, true));
        ReceiverConfig.Update(paths, c => c.Devices[0].Changes.Add(change));

        async Task CheckIn()
        {
            var cfg = AgentConfig.Load();
            using var client = ServerClient.ForConfig(cfg);
            var answer = await client.CheckInAsync(Daemon.Status(cfg), CancellationToken.None);
            PcJobs.Change(answer.Changes ?? new());
        }

        await CheckIn();   // not allowed yet: nothing is shown to the PC and nothing changes
        Assert.Empty(DeviceMonitor.Load(paths, id)!.LocalJobs);
        Assert.True(AgentConfig.Load().Resources[0].MirrorDeletes);

        AgentConfig.Update(c => c.AllowPcJobs = true);
        await CheckIn();
        var job = AgentConfig.Load().Resources[0];
        Assert.Equal((false, "days", 2, 500, true), (job.MirrorDeletes, job.ScheduleUnit, job.ScheduleEvery, job.SpeedLimitKBps, job.WatchChanges));
        Assert.Equal("*.iso", Assert.Single(job.Exclude));

        await CheckIn();   // the computer says it has taken it, and the PC stops sending
        Assert.Empty(ReceiverConfig.Load(paths).Devices[0].Changes);
        Assert.Equal("days", Assert.Single(DeviceMonitor.Load(paths, id)!.LocalJobs).Settings.ScheduleUnit);
    }

    [Fact]
    public async Task APairedComputerBacksUpAndRunsAJobFromThePc()
    {
        var paths = new AppPaths(Dir("pc"));
        string store = Dir("store");
        ReceiverConfig.Update(paths, c => c.BackupRoot = store);
        string code = ReceiverConfig.StartPairing(paths);
        await using var host = new ReceiverHost(paths, _ => { });
        await host.StartAsync(FreePort());

        await Pairing.PairAsync($"127.0.0.1:{host.Port}", code, "Laptop", host.Fingerprint, CancellationToken.None);
        Assert.True(AgentConfig.Load().IsPaired);

        // A backup made on the computer, with a second target on the same computer.
        string docs = Dir("docs"), second = Dir("second");
        File.WriteAllText(Path.Combine(docs, "a.txt"), "first");
        File.WriteAllText(Path.Combine(docs, "b.txt"), "second file");
        AgentConfig.Update(c => c.Resources = new() { new ResourceConfig { Name = "Docs", Path = docs, ExtraTargets = { second } } });
        var backup = await BackupRunner.RunAsync(AgentConfig.Load(), null, CancellationToken.None);

        Assert.Equal((0, 4), (backup.Errors, backup.Sent)); // two files to the PC, two to the second target
        Assert.Empty(backup.Warnings);
        var device = Assert.Single(ReceiverConfig.Load(paths).Devices);
        string there = Path.Combine(store, device.Folder, "Docs");
        Assert.Equal("first", File.ReadAllText(Path.Combine(there, "a.txt")));
        Assert.Equal("second file", File.ReadAllText(Path.Combine(second, "b.txt")));
        Assert.Contains("Docs", device.LastResult);

        // Deleted or cut short on the PC: the next backup notices and sends those again.
        File.Delete(Path.Combine(there, "a.txt"));
        File.WriteAllText(Path.Combine(there, "b.txt"), "cut");
        var again = await BackupRunner.RunAsync(AgentConfig.Load(), null, CancellationToken.None);
        Assert.Equal((0, 2), (again.Errors, again.Sent));
        Assert.Equal("first", File.ReadAllText(Path.Combine(there, "a.txt")));
        Assert.Equal("second file", File.ReadAllText(Path.Combine(there, "b.txt")));

        // The computer's whole folder on the PC deleted while the PC is running.
        Directory.Delete(Path.Combine(store, device.Folder), recursive: true);
        var all = await BackupRunner.RunAsync(AgentConfig.Load(), null, CancellationToken.None);
        Assert.Equal((0, 2), (all.Errors, all.Sent));
        Assert.Equal("first", File.ReadAllText(Path.Combine(there, "a.txt")));

        // A two-way job set up on the PC.
        string onPc = Dir("shared-pc"), onDevice = Dir("shared-device");
        File.WriteAllText(Path.Combine(onPc, "from-pc.txt"), "pc");
        File.WriteAllText(Path.Combine(onDevice, "from-device.txt"), "device");
        var job = new PcJobRecord { Name = "Shared", Type = PcJob.TwoWay, DevicePath = onDevice, PcPath = onPc };
        ReceiverConfig.Update(paths, c => c.Devices[0].Jobs.Add(job));
        AgentConfig.Update(c => c.AllowPcJobs = true);
        PcJobs.Apply(new[] { job.ForDevice() });
        var run = await BackupRunner.SyncAsync(AgentConfig.Load(), new[] { "Shared" }, CancellationToken.None);

        Assert.Equal((0, 2), (run.Errors, run.Sent));
        Assert.Equal("pc", File.ReadAllText(Path.Combine(onDevice, "from-pc.txt")));
        Assert.Equal("device", File.ReadAllText(Path.Combine(onPc, "from-device.txt")));
    }
}
