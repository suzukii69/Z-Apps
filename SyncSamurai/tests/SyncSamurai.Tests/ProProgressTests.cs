using System.Collections.Concurrent;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>The percentage on each file, and the "1.0(Beta)" version numbering.</summary>
public class ProProgressTests
{
    private static (SyncResult Result, List<long> Seen) CopyOne(TestBed t, CancellationTokenSource? stop = null)
    {
        var seen = new ConcurrentQueue<long>();
        var hooks = new ExecutionHooks { FileProgress = (_, done) => { seen.Enqueue(done); if (done > 0) stop?.Cancel(); } };
        var analysis = t.Engine.Analyze(t.Job);
        using var log = new JobLogger(null);
        var result = t.Engine.Sync(analysis, false, log, null, stop?.Token ?? default, hooks);
        return (result, seen.ToList());
    }

    private static string Big() => new('x', 8 * 1024 * 1024);

    [Theory]
    [InlineData(0)]          // the normal Windows copy
    [InlineData(1_000_000)]  // the speed-limited copy, which reads the file itself
    public void CopyReportsBytesAsTheyGo(int speedLimitKBps)
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Job.SpeedLimitKBps = speedLimitKBps;
        string content = Big();
        t.Write(Side.Left, "big.bin", content);

        var (result, seen) = CopyOne(t);

        Assert.Equal(0, result.Errors);
        Assert.Equal(1, result.Copied);
        Assert.Equal(content.Length, seen.Max());
        Assert.True(seen.Count > 2);                       // more than just "start" and "end"
        Assert.Equal(content, t.Read(Side.Right, "big.bin"));
    }

    [Fact]
    public void LongPathsStillCopyWithProgress()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        string rel = Path.Combine(new string('a', 120), new string('b', 120), "big.bin");
        t.Write(Side.Left, rel, Big());

        var (result, _) = CopyOne(t);

        Assert.Equal(0, result.Errors);
        Assert.True(t.Exists(Side.Right, rel));
    }

    [Fact]
    public void StopDuringACopyLeavesNoHalfFile()
    {
        using var t = new TestBed(SyncDirection.LeftToRight);
        t.Write(Side.Left, "big.bin", Big());
        using var stop = new CancellationTokenSource();

        var (result, _) = CopyOne(t, stop);

        Assert.True(result.Cancelled);
        Assert.Empty(t.FilesUnder(Side.Right, ""));
    }

    [Fact]
    public void BetaVersionsReadAndCompare()
    {
        Assert.Equal("1.1.0(Beta)", Updater.Display(Updater.Parse("1.1.0(Beta)")!));
        Assert.Equal("1.4.9(Beta)", Updater.Display(Updater.Parse("1.4.9-Beta")!));
        Assert.True(Updater.Parse("1.1.1(Beta)") > Updater.Parse("1.1.0(Beta)"));
        Assert.True(Updater.Parse("2.0.0(Beta)") > Updater.Parse("1.4.9(Beta)"));
        Assert.True(Updater.Parse("1.1.0(Beta)") > Updater.Parse("1.0(Beta)"));   // the two-part numbers that came before
        Assert.True(Updater.Parse("1.4.9") > Updater.Parse("1.4.9(Beta)"));       // the finished release replaces the beta
        Assert.Null(Updater.Parse("nonsense"));
    }
}
