using System.Collections.Concurrent;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

[Collection("fake volumes")]
public class SchedulerTests
{
    private static readonly DateTime Mon9 = new(2026, 12, 7, 9, 0, 0); // a Monday

    private sealed class Harness : IDisposable
    {
        public readonly List<JobDefinition> Jobs = new();
        public readonly ConcurrentQueue<JobScheduler.RunRequest> Runs = new();
        public readonly HashSet<string> Offline = new();
        public TaskCompletionSource? Gate;
        public readonly JobScheduler S;

        public Harness()
        {
            S = new JobScheduler(() => Jobs, async (r, ct) =>
            {
                Runs.Enqueue(r);
                if (Gate is { } g) await g.Task;
            }, path => !Offline.Contains(path)) { UseFileWatchers = false };
        }

        public JobDefinition AddJob(Action<AutomationOptions> setup)
        {
            var j = new JobDefinition { Name = "j" + Jobs.Count, LeftPath = $@"X:\L{Jobs.Count}", RightPath = $@"X:\R{Jobs.Count}" };
            j.Automation.Enabled = true;
            setup(j.Automation);
            Jobs.Add(j);
            return j;
        }

        /// <summary>Ticks, then waits for started runs to finish so the job is free again.</summary>
        public int TickAndCount(DateTime now)
        {
            S.Tick(now);
            SpinWait.SpinUntil(() => Jobs.All(j => !S.IsActive(j.Id)), 2000);
            return Runs.Count;
        }

        public void Dispose() => S.Dispose();
    }

    [Fact]
    public void AppStart_WaitsForItsDelay()
    {
        using var h = new Harness();
        h.AddJob(a => { a.OnAppStart = true; a.StartDelaySeconds = 120; });
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddSeconds(60)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddSeconds(125)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(10))); // only once
    }

    [Fact]
    public void EveryNMinutes_RunsOnSchedule()
    {
        using var h = new Harness();
        h.AddJob(a => a.EveryMinutes = 30);
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddMinutes(29)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(30)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(45)));
    }

    [Fact]
    public void EveryNSeconds_RunsOnSchedule_AndIsLookedAtEverySecond()
    {
        using var h = new Harness();
        var usual = TimeSpan.FromSeconds(15);
        var job = h.AddJob(a => { a.Every = 20; a.EveryUnit = IntervalUnit.Seconds; });
        Assert.Equal(TimeSpan.FromSeconds(1), h.S.TickInterval(usual));
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddSeconds(19)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddSeconds(20)));
        job.Automation.Enabled = false;
        Assert.Equal(usual, h.S.TickInterval(usual));
    }

    [Fact]
    public void DailyTime_RunsOnce_EvenIfComputerWasAsleepAtThatTime()
    {
        using var h = new Harness();
        h.AddJob(a => a.DailyTimes.Add("02:00"));
        Assert.Equal(0, h.TickAndCount(Mon9));
        // Next tick is the following morning at 08:00 (PC slept through 02:00): run once to catch up.
        Assert.Equal(1, h.TickAndCount(Mon9.AddHours(23)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddHours(23).AddMinutes(1)));
        Assert.Equal("scheduled time", h.Runs.Last().Trigger);
    }

    [Fact]
    public void DailyTime_RespectsChosenDays()
    {
        using var h = new Harness();
        h.AddJob(a => { a.DailyTimes.Add("10:00"); a.Days.Add(DayOfWeek.Tuesday); });
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddHours(2)));       // Monday 11:00: not a chosen day
        Assert.Equal(1, h.TickAndCount(Mon9.AddDays(1).AddHours(2))); // Tuesday 11:00
    }

    [Fact]
    public void ScheduledRun_WaitsForOfflineDrive_ThenRuns()
    {
        using var h = new Harness();
        var job = h.AddJob(a => a.DailyTimes.Add("09:30"));
        h.Offline.Add(job.RightPath);
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddMinutes(40)));   // due, but the NAS is offline
        h.Offline.Clear();
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(50)));   // runs once it's back
    }

    [Fact]
    public void DriveConnect_RunsWhenBothSidesAppear()
    {
        using var h = new Harness();
        var job = h.AddJob(a => a.OnDriveConnect = true);
        h.Offline.Add(job.RightPath);
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddMinutes(1)));
        h.Offline.Clear();                                       // USB drive plugged in
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(2)));
        Assert.Equal("folders connected", h.Runs.Last().Trigger);
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(3)));    // still connected: no repeat
    }

    [Fact]
    public void FileChange_WaitsForQuietPeriod()
    {
        using var h = new Harness();
        var job = h.AddJob(a => { a.OnFileChange = true; a.FileChangeDelaySeconds = 30; });
        Assert.Equal(0, h.TickAndCount(Mon9));
        h.S.NotifyChange(job.Id, Mon9.AddSeconds(5));
        Assert.Equal(0, h.TickAndCount(Mon9.AddSeconds(20)));
        h.S.NotifyChange(job.Id, Mon9.AddSeconds(25));          // still changing: timer restarts
        Assert.Equal(0, h.TickAndCount(Mon9.AddSeconds(40)));
        Assert.Equal(1, h.TickAndCount(Mon9.AddSeconds(60)));
    }

    [Fact]
    public void AppStart_RunsOnFirstTickOnly()
    {
        using var h = new Harness();
        h.AddJob(a => a.OnAppStart = true);
        Assert.Equal(1, h.TickAndCount(Mon9));
        Assert.Equal(1, h.TickAndCount(Mon9.AddHours(1)));
    }

    [Fact]
    public void DisabledOrPaused_NeverRuns()
    {
        using var h = new Harness();
        h.AddJob(a => { a.EveryMinutes = 1; a.Enabled = false; });
        h.AddJob(a => a.EveryMinutes = 1);
        h.S.Paused = true;
        Assert.Equal(0, h.TickAndCount(Mon9));
        Assert.Equal(0, h.TickAndCount(Mon9.AddMinutes(5)));
        h.S.Paused = false;
        Assert.Equal(1, h.TickAndCount(Mon9.AddMinutes(10)));   // only the enabled job
    }

    [Fact]
    public void ManualRun_BlocksAutomaticRunOfSameJob()
    {
        using var h = new Harness();
        var job = h.AddJob(a => a.EveryMinutes = 1);
        h.S.Tick(Mon9);
        Assert.True(h.S.TryClaim(job.Id));
        h.S.Tick(Mon9.AddMinutes(5));
        Assert.Empty(h.Runs);
        Assert.False(h.S.RunNow(job, "manual"));
        h.S.Release(job.Id);
    }

    [Fact]
    public void MaxParallel_LimitsConcurrentRuns()
    {
        using var h = new Harness();
        h.Gate = new TaskCompletionSource();
        for (int i = 0; i < 3; i++) h.AddJob(a => a.OnAppStart = true);
        h.S.MaxParallel = 1;
        h.S.Tick(Mon9);
        SpinWait.SpinUntil(() => h.Runs.Count >= 1, 1000);
        Thread.Sleep(100);
        Assert.Single(h.Runs);                                  // others wait in the queue
        h.Gate.SetResult();
        SpinWait.SpinUntil(() => h.Runs.Count == 3, 2000);
        Assert.Equal(3, h.Runs.Count);
    }

    [Fact]
    public void AutoRunner_SyncsUnattended_AndHonoursSafetyStop()
    {
        using var t = new TestBed();
        for (int i = 0; i < 12; i++) t.Write(Side.Left, $"f{i}.txt", "x");
        var first = AutoRunner.Run(t.Engine, t.Job, "test", CancellationToken.None);
        Assert.Equal(12, first.Result!.Copied);
        Assert.False(first.HasProblem);

        foreach (var f in Directory.GetFiles(t.Left)) File.Delete(f);
        var second = AutoRunner.Run(t.Engine, t.Job, "test", CancellationToken.None);
        Assert.NotNull(second.SafetyBlock);
        Assert.True(second.HasProblem);
        Assert.Equal(12, Directory.GetFiles(t.Right).Length);   // nothing deleted without a human

        t.Job.RightPath = Path.Combine(t.Root, "unplugged");
        var third = AutoRunner.Run(t.Engine, t.Job, "test", CancellationToken.None);
        Assert.NotNull(third.NotConnected);
    }

    [Fact]
    public void NextTimedRun_PicksEarliest()
    {
        using var h = new Harness();
        var job = h.AddJob(a => { a.DailyTimes.Add("09:20"); a.EveryMinutes = 60; });
        h.S.Tick(Mon9);
        Assert.Equal(Mon9.AddMinutes(20), h.S.NextTimedRun(job, Mon9));
    }

    // ---------- boot-time ("AUTO") jobs and drives found by label ----------
    // (Kept in this class: the tests share VolumePath.FindOverride, and tests in one class never run in parallel.)

    [Fact]
    public void BootJob_OnLabelledDrive_WaitsForTheDrive_ThenRunsOnce()
    {
        string? mounted = null;
        VolumePath.FindOverride = label => label.Equals("WORKDATA", StringComparison.OrdinalIgnoreCase) ? mounted : null;
        try
        {
            using var h = new Harness();
            var job = h.AddJob(a => { a.OnAppStart = true; a.StartDelaySeconds = 160; });
            job.LeftPath = @"[WORKDATA]:\Data";
            Assert.Equal(0, h.TickAndCount(Mon9));                      // service just started
            Assert.Equal(0, h.TickAndCount(Mon9.AddSeconds(170)));      // delay over, but the USB drive isn't there yet
            mounted = @"X:\";                                            // Windows mounts it (any letter)
            Assert.Equal(1, h.TickAndCount(Mon9.AddSeconds(200)));
            Assert.Equal("program start", h.Runs.Single().Trigger);
            Assert.Equal(1, h.TickAndCount(Mon9.AddHours(2)));          // once per start
        }
        finally { VolumePath.FindOverride = null; }
    }

    [Fact]
    public void LabelPath_ResolvesToWhicheverDriveHasTheLabel()
    {
        VolumePath.FindOverride = label => label == "Media-Disk-3" ? @"G:\" : null;
        try
        {
            Assert.True(VolumePath.IsLabelPath(@"[Media-Disk-3]:\Movies", out var l));
            Assert.Equal("Media-Disk-3", l);
            Assert.Equal(@"G:\Movies", VolumePath.TryResolve(@"[Media-Disk-3]:\Movies"));
            Assert.Equal(@"G:\", VolumePath.TryResolve(@"[Media-Disk-3]:\"));
            Assert.Equal(@"D:\x", VolumePath.TryResolve(@"D:\x"));                  // ordinary paths untouched
            Assert.Null(VolumePath.TryResolve(@"[Missing]:\x"));
            var ex = Assert.Throws<DirectoryNotFoundException>(() => VolumePath.Resolve(@"[Missing]:\x"));
            Assert.Contains("Missing", ex.Message);
            Assert.False(VolumePath.IsLabelPath(@"\\nas\[share]", out _));
        }
        finally { VolumePath.FindOverride = null; }
    }

    [Fact]
    public void LabelPath_EngineSyncsThroughIt()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, @"a\b.txt", "hello");
        string driveRoot = Path.GetDirectoryName(t.Right)!;
        VolumePath.FindOverride = label => label == "USBTEST" ? driveRoot : null;
        try
        {
            t.Job.RightPath = $@"[USBTEST]:\{Path.GetFileName(t.Right)}";
            var analysis = t.Engine.Analyze(t.Job);
            using var log = new SyncSamurai.Core.Logging.JobLogger(null);
            var r = t.Engine.Sync(analysis, false, log, null);
            Assert.Equal(0, r.Errors);
            Assert.Equal("hello", File.ReadAllText(Path.Combine(t.Right, "a", "b.txt")));
        }
        finally { VolumePath.FindOverride = null; }
    }
}
