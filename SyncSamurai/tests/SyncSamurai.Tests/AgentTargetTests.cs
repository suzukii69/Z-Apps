using SyncSamurai.Agent;
using SyncSamurai.Protocol;
using Xunit;

namespace SyncSamurai.Tests;

/// <summary>Extra targets of a device's backup job: copies on this computer, deletions, the note and restoring.</summary>
[Collection("agent-folders")]
public sealed class AgentTargetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sstargets").FullName;

    public AgentTargetTests() => Environment.SetEnvironmentVariable("SSAGENT_HOME", Path.Combine(_root, "home"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SSAGENT_HOME", null);
        Directory.Delete(_root, recursive: true);
    }

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static Task<MirrorReport> Run(ResourceConfig res)
    {
        var (files, errors) = BackupRunner.Scan(res);
        return ExtraTargets.RunAsync(res, files, errors == 0, null, _ => { }, CancellationToken.None);
    }

    [Fact]
    public async Task TargetsAreCopiedDeletionsAreKeptAndForeignFilesAreLeftAlone()
    {
        string src = Dir("src"), one = Dir("one"), two = Dir("two");
        File.WriteAllText(Path.Combine(src, "a.txt"), "a");
        File.WriteAllText(Path.Combine(src, "b.txt"), "bb");
        File.WriteAllText(Path.Combine(one, "mine.txt"), "was here before");
        var res = new ResourceConfig { Name = "Docs", Path = src, ExtraTargets = { one, two } };

        var first = await Run(res);
        Assert.Equal((4, 0, 0), (first.Copied, first.Removed, first.Errors));
        var set = BackupSet.Read(Path.Combine(two, BackupSet.FileNameOf(ExtraTargets.IdOf(res))));
        Assert.Equal(src, set.Source.Path);
        Assert.Equal(new[] { one, two }, set.Targets.Select(t => t.Path));

        File.Delete(Path.Combine(src, "b.txt"));
        var second = await Run(res);
        Assert.Equal((0, 2), (second.Copied, second.Removed));
        Assert.False(File.Exists(Path.Combine(one, "b.txt")));
        Assert.Single(Directory.GetFiles(Path.Combine(one, "_ssync"), "b.txt", SearchOption.AllDirectories));
        Assert.True(File.Exists(Path.Combine(one, "mine.txt")));

        string back = Path.Combine(_root, "back");
        var restored = await ExtraTargets.RestoreAsync(Path.Combine(two, BackupSet.FileNameOf(ExtraTargets.IdOf(res))), back, false, CancellationToken.None);
        Assert.Equal(1, restored.Restored);
        Assert.Equal("a", File.ReadAllText(Path.Combine(back, "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(back, "_ssync")));
    }

    [Fact]
    public async Task AMissingTargetIsLeftForNextTime()
    {
        string src = Dir("src");
        File.WriteAllText(Path.Combine(src, "a.txt"), "a");
        var res = new ResourceConfig { Name = "Docs", Path = src, ExtraTargets = { Path.Combine(_root, "unplugged"), Dir("two") } };
        var report = await Run(res);
        Assert.Equal(1, report.Copied);
        Assert.Single(report.Warnings);
        Assert.False(Directory.Exists(res.ExtraTargets[0]));
    }

    [Fact]
    public void TargetsMustNotOverlapAndSpaceCountsAsAWhole()
    {
        string src = Dir("src");
        Assert.Null(ExtraTargets.Check(src, new[] { Dir("one") }));
        Assert.NotNull(ExtraTargets.Check(src, new[] { Path.Combine(src, "in") }));
        Assert.NotNull(ExtraTargets.Check(src, new[] { Dir("one"), Dir("one") }));
        var answer = ExtraTargets.Space(new[] { ("PC", 600L, (long?)null, (long?)null, "", 99.5), ("a", 600L, (long?)1000, (long?)100_000, "E:\\", 99.5), ("b", 600L, (long?)1000, (long?)100_000, "E:\\", 99.5) });
        Assert.False(answer.AllFit);
        Assert.Contains("together", answer.Summary);
    }
}
