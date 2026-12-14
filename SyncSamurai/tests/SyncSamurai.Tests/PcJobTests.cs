using SyncSamurai.Agent;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;
using Xunit;

namespace SyncSamurai.Tests;

public class PcJobTests
{
    private static Dictionary<string, JobFile> Side(params (string Path, long Size)[] files) =>
        files.ToDictionary(f => f.Path, f => new JobFile(f.Path, f.Size, 1_000_000), StringComparer.OrdinalIgnoreCase);

    private static string Steps(SyncPlan p) => string.Join(",", p.Actions.Select(a => $"{a.Step}:{a.Path}"));

    [Fact]
    public void TwoWayCopiesNewFilesAndTellsDeletionsFromAdditions()
    {
        var last = Side(("kept", 1), ("gonehere", 1), ("gonepc", 1));
        var plan = SyncPlanner.Plan(PcJob.TwoWay, true, Side(("kept", 1), ("gonepc", 1), ("newhere", 2)), true,
            Side(("kept", 1), ("gonehere", 1), ("newpc", 3)), true, last);
        Assert.Equal("DeleteOnPc:gonehere,DeleteHere:gonepc,Upload:newhere,Download:newpc", Steps(plan));
        Assert.Equal(["kept"], plan.Same);
        Assert.Null(plan.Warning);
    }

    [Fact]
    public void TwoWayFirstRunNeverDeletesAndDifferentFilesAreAConflict()
    {
        var plan = SyncPlanner.Plan(PcJob.TwoWay, true, Side(("a", 1), ("same", 5)), true, Side(("b", 1), ("same", 6)), true, Side());
        Assert.Equal("Upload:a,Download:b,Conflict:same", Steps(plan));
    }

    [Fact]
    public void TwoWaySendsTheSideThatChanged()
    {
        var last = Side(("here", 1), ("pc", 1));
        var plan = SyncPlanner.Plan(PcJob.TwoWay, true, Side(("here", 2), ("pc", 1)), true, Side(("here", 1), ("pc", 3)), true, last);
        Assert.Equal("Upload:here,Download:pc", Steps(plan));
    }

    [Fact]
    public void WithoutMirrorAMissingFileIsPutBack()
    {
        var plan = SyncPlanner.Plan(PcJob.TwoWay, false, Side(("x", 1)), true, Side(("y", 1)), true, Side(("x", 1), ("y", 1)));
        Assert.Equal("Upload:x,Download:y", Steps(plan));
    }

    [Fact]
    public void ToDeviceLeavesTheDevicesOwnFilesAndNeverUploads()
    {
        var plan = SyncPlanner.Plan(PcJob.ToDevice, true, Side(("mine", 1), ("changed", 9), ("old", 1)), true,
            Side(("changed", 2), ("new", 2)), true, Side(("changed", 2), ("old", 1)));
        Assert.Equal("Download:changed,Download:new,DeleteHere:old", Steps(plan));
    }

    [Fact]
    public void NothingIsDeletedWhenASideLooksEmptiedOrUnreadable()
    {
        var last = Side(("a", 1), ("b", 1));
        var emptied = SyncPlanner.Plan(PcJob.TwoWay, true, Side(), true, Side(("a", 1), ("b", 1)), true, last);
        Assert.Empty(emptied.Actions);
        Assert.Contains("Nothing was deleted", emptied.Warning);

        var partial = SyncPlanner.Plan(PcJob.ToDevice, true, Side(("a", 1), ("b", 1)), true, Side(("a", 1)), false, last);
        Assert.Empty(partial.Actions);
        Assert.NotNull(partial.Warning);
    }

    [Theory]
    [InlineData("photos/a.jpg", true)]
    [InlineData("../a", false)]
    [InlineData("a/CON.txt", false)]
    [InlineData("file:stream", false)]
    [InlineData("name.", false)]
    public void OnlyPortablePathsAreAccepted(string path, bool ok) => Assert.Equal(ok, SyncNames.IsPortable(path));

    [Fact]
    public async Task JobFolderStaysInsideAndKeepsReplacedFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "ss-job-" + Guid.NewGuid().ToString("N"));
        try
        {
            string share = Path.Combine(root, "share"), recycle = Path.Combine(root, "recycle");
            Directory.CreateDirectory(share);
            File.WriteAllText(Path.Combine(share, "a.txt"), "old");
            var folder = new JobFolder(share, recycle);

            Assert.Throws<ReceiverException>(() => folder.Resolve("../outside.txt"));
            Assert.Throws<ReceiverException>(() => folder.Resolve("C:/Windows/x"));

            byte[] data = "new text"u8.ToArray();
            string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            var state = await folder.ReceiveAsync("a.txt", 0, data.Length, 1_700_000_000_000, sha, new MemoryStream(data), default);
            Assert.True(state.Done);
            Assert.Equal("new text", File.ReadAllText(Path.Combine(share, "a.txt")));
            Assert.Equal("old", File.ReadAllText(Directory.GetFiles(recycle, "a.txt", SearchOption.AllDirectories).Single()));

            folder.Remove("a.txt");
            Assert.Empty(folder.List().Files);

            await Assert.ThrowsAsync<ReceiverException>(() => folder.ReceiveAsync("b.txt", 0, data.Length, 0, new string('0', 64), new MemoryStream(data), default));
            Assert.False(File.Exists(Path.Combine(share, "b.txt")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void JobsAreCheckedBeforeTheyAreSaved()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "ss-job-data-" + Guid.NewGuid().ToString("N")));
        PcJobRecord Job(string type, string device, string pc) => new() { Name = "n", Type = type, DevicePath = device, PcPath = pc };
        string folder = Path.Combine(Path.GetTempPath(), "ss-job-share");

        Assert.Null(Job(PcJob.Backup, @"D:\", "").Problem([], paths));
        Assert.Null(Job(PcJob.TwoWay, "/home/ann/Documents", folder).Problem([], paths));
        Assert.NotNull(Job(PcJob.TwoWay, @"D:\", folder).Problem([], paths));
        Assert.NotNull(Job(PcJob.ToDevice, "Documents", folder).Problem([], paths));
        Assert.NotNull(Job(PcJob.ToDevice, "/home/ann/x", @"C:\").Problem([], paths));
        Assert.NotNull(Job(PcJob.TwoWay, "/home/ann/x", paths.DataDir).Problem([], paths));
        Assert.NotNull(Job(PcJob.Backup, "/home/ann/x", "").Problem([new PcJobRecord { Name = "N" }], paths));
    }
}
