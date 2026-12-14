using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>Multi-target "fill in order": each target takes files until it is full, then the next one.</summary>
[Collection("fake volumes")]
public sealed class FillInOrderTests : IDisposable
{
    private const long MB = 1024 * 1024, Total = 100_000 * MB;
    private static readonly DateTime T0 = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Directory.CreateTempSubdirectory("ssfill").FullName;
    private readonly string _source;
    private readonly string[] _targets;
    private readonly SyncEngine _engine;
    private readonly JobDefinition _job;

    /// <summary>Megabytes each pretend drive can still take before the 85% limit, when empty.</summary>
    private readonly double[] _room = { 3.5, 3.5, 3.5 };

    public FillInOrderTests()
    {
        _source = Dir("src");
        _targets = new[] { Dir("one"), Dir("two"), Dir("three") };
        _engine = new SyncEngine(new AppPaths(Path.Combine(_root, "data")));
        _job = new JobDefinition
        {
            Name = "spill", LeftPath = _source, RightPath = _targets[0], ExtraTargets = { _targets[1], _targets[2] },
            Direction = SyncDirection.LeftToRight, FillInOrder = true, UseRecycle = false, MaxChangePercent = 0, MaxDeletePercent = 0,
        };
        // Every folder is its own drive, getting fuller as files land in it.
        FreeSpace.VolumeOverride = folder =>
        {
            for (int i = 0; i < _targets.Length; i++)
                if (folder.StartsWith(_targets[i], StringComparison.OrdinalIgnoreCase))
                {
                    long used = Directory.Exists(_targets[i])
                        ? new DirectoryInfo(_targets[i]).EnumerateFiles("f*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
                    long total = Total + i * 100 * MB;
                    return ((long)Math.Ceiling(total * 0.15) + (long)(_room[i] * MB) - used, total);
                }
            return null;
        };
    }

    public void Dispose()
    {
        FreeSpace.VolumeOverride = null;
        Directory.Delete(_root, recursive: true);
    }

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private void Write(string rel, double mb = 1, int minute = 0)
    {
        string full = Path.Combine(_source, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[(int)(mb * MB)]);
        File.SetLastWriteTimeUtc(full, T0.AddMinutes(minute));
    }

    private AutoRunReport Run() => AutoRunner.Run(_engine, _job, "test", CancellationToken.None);

    /// <summary>The numbers of the targets holding the file, such as "1" or "12".</summary>
    private string On(string rel) =>
        string.Concat(Enumerable.Range(0, 3).Where(i => File.Exists(Path.Combine(_targets[i], rel))).Select(i => i + 1));

    [Fact]
    public void EachTargetTakesWhatTheOneBeforeCannot()
    {
        for (int i = 1; i <= 7; i++) Write($"f{i}.bin");
        var report = Run();
        Assert.False(report.HasProblem, report.Summary);
        Assert.Equal(new[] { "1", "1", "1", "2", "2", "2", "3" }, Enumerable.Range(1, 7).Select(i => On($"f{i}.bin")));
        var again = Run();
        Assert.False(again.HasProblem, again.Summary);
        Assert.Equal(0, again.PlannedChanges);
    }

    [Fact]
    public void FoldersAreOnlyMadeWhereTheirFilesGo()
    {
        for (int i = 1; i <= 3; i++) Write($@"first\f{i}.bin");
        Write(@"second\f4.bin");
        Directory.CreateDirectory(Path.Combine(_source, "empty"));
        Run();
        Assert.False(Directory.Exists(Path.Combine(_targets[1], "first")));
        Assert.False(Directory.Exists(Path.Combine(_targets[0], "second")));
        Assert.True(Directory.Exists(Path.Combine(_targets[0], "empty")));
        Assert.False(Directory.Exists(Path.Combine(_targets[2], "second")));
    }

    [Fact]
    public void WhatNoTargetCanHoldIsSaidAndTheRestIsCopied()
    {
        for (int i = 1; i <= 11; i++) Write($"f{i:00}.bin");
        var space = MultiTarget.ForJob(_job);
        Assert.False(space.AllFit);
        Assert.Equal(2, space.UnplacedFiles);
        Assert.Contains("NOT ENOUGH ROOM", space.Summary());

        var report = Run();
        Assert.True(report.HasProblem);
        Assert.Contains("won't fit", report.Summary);
        Assert.Equal("1", On("f01.bin"));
        Assert.Equal("", On("f11.bin"));
    }

    [Fact]
    public void AChangedFileThatOutgrowsItsDriveMovesOnAndTheOldCopyGoesAfterwards()
    {
        for (int i = 1; i <= 3; i++) Write($"f{i}.bin");
        Run();
        Write("f2.bin", 2, minute: 5);
        var report = Run();
        Assert.False(report.HasProblem, report.Summary);
        Assert.Equal("12", On("f2.bin")); // the old copy stays until the new one is safely there
        Run();
        Assert.Equal("2", On("f2.bin"));
        Assert.Equal("1", On("f1.bin"));
    }

    [Fact]
    public void FilesOfAMissingTargetWaitForIt()
    {
        for (int i = 1; i <= 5; i++) Write($"f{i}.bin");
        _job.CreateMissingFolders = false;
        Run();
        Assert.Equal("2", On("f4.bin"));
        Directory.Move(_targets[1], _targets[1] + "-away");
        Write("f6.bin");
        var report = Run();
        Assert.True(report.HasProblem);
        Assert.Equal("", On("f4.bin"));
        Assert.Equal("", On("f5.bin"));
        Assert.Equal("3", On("f6.bin")); // target 1 is full and target 2 is away
        Directory.Move(_targets[1] + "-away", _targets[1]);
        var back = Run();
        Assert.False(back.HasProblem, back.Summary);
        Assert.Equal("2", On("f4.bin"));
    }

    [Fact]
    public void ADeletedSourceFileIsDeletedFromWhicheverTargetHasIt()
    {
        for (int i = 1; i <= 5; i++) Write($"f{i}.bin");
        Run();
        File.Delete(Path.Combine(_source, "f4.bin"));
        Run();
        Assert.Equal("", On("f4.bin"));
        Assert.Equal("2", On("f5.bin"));
    }

    [Fact]
    public void ARenamedFileStaysOnItsDrive()
    {
        for (int i = 1; i <= 3; i++) Write($"f{i}.bin", 1, minute: i);
        Run();
        File.Move(Path.Combine(_source, "f2.bin"), Path.Combine(_source, "f9.bin"));
        var report = Run();
        Assert.False(report.HasProblem, report.Summary);
        Assert.Equal("1", On("f9.bin"));
        Assert.Equal("", On("f2.bin"));
    }

    [Fact]
    public void AFullCopyJobSwitchedToFillInOrderDeletesNothing()
    {
        _room[0] = _room[1] = _room[2] = 10;
        Write("f1.bin");
        _job.FillInOrder = false;
        Run();
        Assert.Equal("123", On("f1.bin"));
        _job.FillInOrder = true;
        Run();
        Run();
        Assert.Equal("123", On("f1.bin"));
    }

    [Fact]
    public void JobsSavedBeforeThisKeepGivingEveryTargetACopy() =>
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<JobDefinition>("{}", JobStore.Json)!.FillInOrder);
}
