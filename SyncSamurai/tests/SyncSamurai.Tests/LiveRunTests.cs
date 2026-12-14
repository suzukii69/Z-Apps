using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>Automatic runs publish their progress in a file while they copy, and take it away afterwards.</summary>
public sealed class LiveRunTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sslive").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ProgressIsReadableWhileCopyingAndGoneAfterwards()
    {
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var engine = new SyncEngine(paths);
        var job = new JobDefinition
        {
            Name = "live", LeftPath = Path.Combine(_root, "L"), RightPath = Path.Combine(_root, "R"),
            Direction = SyncDirection.LeftToRight,
        };
        Directory.CreateDirectory(job.LeftPath);
        Directory.CreateDirectory(job.RightPath);
        File.WriteAllBytes(Path.Combine(job.LeftPath, "big.bin"), new byte[3_000_000]);
        var plan = engine.Analyze(job).Plan;

        using (var live = new LiveRuns(paths, job.Id, plan))
        {
            live.Hooks.FileProgress!(plan.Actions[0], 1_500_000);
            Thread.Sleep(900);
            var run = LiveRuns.Read(paths, job.Id)!;
            Assert.Equal((0, 1, 3_000_000L), (run.Done, run.Total, run.BytesTotal));
            Assert.Equal(50, run.Percent, 3);
            Assert.Equal("big.bin", Assert.Single(run.Files).Path);
            Assert.Null(LiveRuns.Read(paths, job.Id, DateTime.UtcNow.AddMinutes(1))); // left behind by a dead run
        }
        Assert.Null(LiveRuns.Read(paths, job.Id));
        Assert.False(File.Exists(LiveRuns.FileOf(paths, job.Id)));
    }
}
