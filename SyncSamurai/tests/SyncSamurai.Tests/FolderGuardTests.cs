using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

/// <summary>Jobs may share folders, but never run on them at the same time.</summary>
public sealed class FolderGuardTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssguard").FullName;
    private readonly AppPaths _paths;

    public FolderGuardTests() => _paths = new AppPaths(Path.Combine(_root, "data"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private JobDefinition Job(string name, string left, string right) =>
        new() { Name = name, LeftPath = Dir(left), RightPath = Dir(right), Direction = SyncDirection.LeftToRight };

    [Theory]
    [InlineData("src", "other")]        // same source
    [InlineData("other", "dst")]        // same destination
    [InlineData("dst", "other")]        // its destination is the other's source
    [InlineData(@"src\sub", "other")]   // inside the source
    [InlineData("SRC", "other")]        // letter case makes no difference
    public void AFolderInUseKeepsTheOtherJobOut(string left, string right)
    {
        using var first = FolderGuard.Claim(_paths, Job("first", "src", "dst"));
        Assert.Null(FolderGuard.TryClaim(_paths, Job("second", left, right), out var inUse));
        Assert.Equal("first", inUse!.Owner);
    }

    [Fact]
    public void SeparateFoldersRunTogetherAndAFinishedRunLetsGo()
    {
        var first = FolderGuard.Claim(_paths, Job("first", "src", "dst"));
        using var apart = FolderGuard.TryClaim(_paths, Job("apart", "src2", "dst2"), out _);
        Assert.NotNull(apart); // "src2" is not inside "src"
        first.Dispose();
        using var second = FolderGuard.TryClaim(_paths, Job("second", "src", "other"), out _);
        Assert.NotNull(second);
    }

    [Fact]
    public void ALeftOverClaimFileDoesNotBlock()
    {
        Directory.CreateDirectory(FolderGuard.LockDir(_paths));
        File.WriteAllText(Path.Combine(FolderGuard.LockDir(_paths), "dead.claim"), "{}");
        using var claim = FolderGuard.TryClaim(_paths, Job("first", "src", "dst"), out _);
        Assert.NotNull(claim);
    }

    [Fact]
    public void SyncIsRefusedWhileAnotherJobHasTheFolder()
    {
        var engine = new SyncEngine(_paths);
        var job = Job("second", "src", "dst2");
        File.WriteAllText(Path.Combine(job.LeftPath, "a.txt"), "a");
        var analysis = engine.Analyze(job);
        using var log = engine.CreateRunLog(job);
        using (FolderGuard.Claim(_paths, Job("first", "src", "dst")))
        {
            var ex = Assert.Throws<FolderBusyException>(() => engine.Sync(analysis, false, log));
            Assert.Contains("'first' is using", ex.Message);
            Assert.False(File.Exists(Path.Combine(job.RightPath, "a.txt")));
        }
        engine.Sync(analysis, false, log);
        Assert.True(File.Exists(Path.Combine(job.RightPath, "a.txt")));
    }

    [Fact]
    public async Task AnAutomaticRunWaitsAndThenRuns()
    {
        var engine = new SyncEngine(_paths);
        var job = Job("second", "src", "dst2");
        File.WriteAllText(Path.Combine(job.LeftPath, "a.txt"), "a");
        var first = FolderGuard.Claim(_paths, Job("first", "src", "dst"));
        var run = Task.Run(() => AutoRunner.Run(engine, job, "test", CancellationToken.None));
        await Task.Delay(1500);
        Assert.False(run.IsCompleted);
        Assert.False(File.Exists(Path.Combine(job.RightPath, "a.txt")));
        Assert.Contains("'first' is using", LiveRuns.Read(_paths, job.Id)!.Waiting);
        first.Dispose();
        var report = await run;
        Assert.Equal(1, report.Result!.Copied);
        Assert.Null(LiveRuns.Read(_paths, job.Id));
    }

    [Fact]
    public void ADeviceKeepsItsFolderUntilItFinishesOrGoesQuiet()
    {
        var job = Job("desk", "shared", "out");
        using var leases = new FolderLeases(_paths);
        var request = leases.Use("phone", "Phone: Music", job.LeftPath);
        request.Dispose(); // between two requests the folder stays taken
        Assert.Null(FolderGuard.TryClaim(_paths, job, out var inUse));
        Assert.Equal("Phone: Music", inUse!.Owner);
        leases.Finish("phone", job.LeftPath);
        using (var free = FolderGuard.TryClaim(_paths, job, out _)) Assert.NotNull(free);

        using (FolderGuard.Claim(_paths, job)) // now the job has it: the device is told to come back later
            Assert.Throws<ReceiverException>(() => leases.Use("phone", "Phone: Music", job.LeftPath));

        leases.Use("phone", "Phone: Music", job.LeftPath).Dispose();
        leases.Expire(DateTime.UtcNow + FolderLeases.Silence + TimeSpan.FromSeconds(1));
        using var after = FolderGuard.TryClaim(_paths, job, out _);
        Assert.NotNull(after);
    }

    [Fact]
    public void A_folder_on_a_drive_that_is_not_there_is_taken_as_written()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        char free = "ZYXWVUTSR".First(c => !used.Contains(c));
        Assert.Equal($@"{free}:\Photos\2026\", FolderClaim.Normalize($@"{free}:\Photos\2026"));
    }
}
