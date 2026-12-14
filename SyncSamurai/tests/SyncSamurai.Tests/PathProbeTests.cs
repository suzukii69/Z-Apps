using System.Diagnostics;
using SyncSamurai.Core.Automation;

namespace SyncSamurai.Tests;

/// <summary>An offline NAS can take 20+ s to time out; the scheduler must never wait that long.</summary>
public class PathProbeTests
{
    [Fact]
    public void FastCheck_IsAnsweredRightAway()
    {
        var probe = new PathProbe(_ => true);
        Assert.True(probe.IsReachable(@"\\nas\share"));
    }

    [Fact]
    public void HangingCheck_DoesNotBlock_AndKeepsTheLastAnswer()
    {
        bool slow = false;
        using var release = new ManualResetEventSlim();
        var probe = new PathProbe(_ =>
        {
            if (slow) release.Wait(TimeSpan.FromSeconds(10));
            return !slow;
        }, TimeSpan.FromMilliseconds(100));

        Assert.True(probe.IsReachable(@"\\nas\share"));

        slow = true; // the NAS goes offline: checks now hang
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) Assert.True(probe.IsReachable(@"\\nas\share")); // last known answer
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");

        release.Set(); // the hanging check finally gives up
        SpinWait.SpinUntil(() => !probe.IsReachable(@"\\nas\share"), TimeSpan.FromSeconds(5));
        Assert.False(probe.IsReachable(@"\\nas\share"));
    }

    [Fact]
    public void UnknownAndSlow_CountsAsNotReachable()
    {
        using var never = new ManualResetEventSlim();
        var probe = new PathProbe(_ => { never.Wait(TimeSpan.FromSeconds(10)); return true; }, TimeSpan.FromMilliseconds(50));
        Assert.False(probe.IsReachable(@"\\dead\share"));
        never.Set();
    }
}
