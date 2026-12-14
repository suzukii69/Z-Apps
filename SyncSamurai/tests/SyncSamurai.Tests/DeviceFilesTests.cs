using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.Tests;

public sealed class DeviceFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ssfiles-" + Guid.NewGuid().ToString("N"));
    private AppPaths Paths => new(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static FileProgress File(int id, string state, int percent = 0, string path = "a/b.txt") =>
        new(id, "Music", path, 100, 1_700_000_000_000, "send", state, percent, "");

    private static BackupProgress Report(string run, params FileProgress[] files) =>
        new(run, BackupProgress.Running, 0, 0, "", "", new(), files.ToList());

    [Fact]
    public void ChangesBuildUpTheListAndANewRunStartsItOver()
    {
        var reader = new DeviceFiles.Reader(Paths, "dev1");
        Assert.False(reader.Read());

        DeviceMonitor.RecordProgress(Paths, "dev1", Report("run1", File(0, "waiting"), File(1, "waiting", path: "c.txt")));
        Assert.True(reader.Read());
        Assert.Equal(2, reader.Files.Count);

        DeviceMonitor.RecordProgress(Paths, "dev1", Report("run1", File(0, "done", 100)));
        Assert.True(reader.Read());
        Assert.Equal("done", reader.Files[0].State);
        Assert.Equal("waiting", reader.Files[1].State);
        Assert.True(reader.Files[0].AtMs > 0);
        Assert.False(reader.Read());

        DeviceMonitor.RecordProgress(Paths, "dev1", Report("run2", File(0, "copying", 5, "new.txt")));
        Assert.True(reader.Read());
        Assert.Equal("new.txt", Assert.Single(reader.Files).Value.Path);

        // The saved report keeps the totals only, not the files.
        Assert.Null(DeviceMonitor.LoadProgress(Paths, "dev1")!.Report.Files);

        DeviceMonitor.Forget(Paths, "dev1");
        Assert.True(reader.Read());
        Assert.Empty(reader.Files);
    }

    [Fact]
    public void WhatADeviceSendsIsHeldToLimits()
    {
        DeviceFiles.Append(Paths, "dev1", "run1",
        [
            File(-1, "done"), File(DeviceFiles.MaxFiles, "done"),
            new(3, new string('j', 999), new string('p', 9999), -5, -5, "send", "done", 900, new string('m', 999)),
        ]);
        var reader = new DeviceFiles.Reader(Paths, "dev1");
        reader.Read();
        var kept = Assert.Single(reader.Files).Value;
        Assert.Equal((3, 120, 500, 200, 100, 0L), (kept.Id, kept.Job.Length, kept.Path.Length, kept.Message.Length, kept.Percent, kept.Size));
        Assert.Throws<ArgumentException>(() => DeviceFiles.Append(Paths, @"..\x", "run1", [File(0, "done")]));
    }

    [Theory]
    [InlineData("1.3.0(Beta)", false)]
    [InlineData("1.3.1(Beta)", true)]
    [InlineData("", false)]
    public void OnlyNewerAgentsSendTheirFileList(string version, bool sends) => Assert.Equal(sends, AgentVersions.ReportsFiles(version));
}
