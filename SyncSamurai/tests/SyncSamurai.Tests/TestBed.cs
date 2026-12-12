using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Tests;

/// <summary>
/// A throwaway Left/Right/data folder set under the project's Temp_Test\_unit folder (the agreed safe test area).
/// </summary>
public sealed class TestBed : IDisposable
{
    public static readonly string BaseDir = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Temp_Test", "_unit"));

    private static readonly DateTime T0 = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public TestBed(SyncDirection direction = SyncDirection.TwoWay)
    {
        Root = Path.Combine(BaseDir, Guid.NewGuid().ToString("N")[..8]);
        Left = Path.Combine(Root, "L");
        Right = Path.Combine(Root, "R");
        Directory.CreateDirectory(Left);
        Directory.CreateDirectory(Right);
        Paths = new AppPaths(Path.Combine(Root, "data"));
        Engine = new SyncEngine(Paths);
        Job = new JobDefinition { Name = "test", LeftPath = Left, RightPath = Right, Direction = direction };
    }

    public string Root { get; }
    public string Left { get; }
    public string Right { get; }
    public AppPaths Paths { get; }
    public SyncEngine Engine { get; }
    public JobDefinition Job { get; }

    /// <summary>Writes a file; minutesAfterT0 sets a fixed modified time so tests are deterministic.</summary>
    public void Write(Side side, string rel, string content, int minutesAfterT0 = 0)
    {
        string full = Path.Combine(side == Side.Left ? Left : Right, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        File.SetLastWriteTimeUtc(full, T0.AddMinutes(minutesAfterT0));
    }

    public string? Read(Side side, string rel)
    {
        string full = Path.Combine(side == Side.Left ? Left : Right, rel);
        return File.Exists(full) ? File.ReadAllText(full) : null;
    }

    public void Delete(Side side, string rel) => File.Delete(Path.Combine(side == Side.Left ? Left : Right, rel));

    public void Rename(Side side, string from, string to)
    {
        string root = side == Side.Left ? Left : Right;
        string dest = Path.Combine(root, to);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(Path.Combine(root, from), dest);
    }

    public bool Exists(Side side, string rel) => File.Exists(Path.Combine(side == Side.Left ? Left : Right, rel));

    public IEnumerable<string> FilesUnder(Side side, string relDir)
    {
        string dir = Path.Combine(side == Side.Left ? Left : Right, relDir);
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories) : Enumerable.Empty<string>();
    }

    public AnalysisResult Analyze() => Engine.Analyze(Job);

    public (AnalysisResult Analysis, SyncResult Result) Sync(bool force = false)
    {
        var analysis = Engine.Analyze(Job);
        using var log = new JobLogger(null);
        var result = Engine.Sync(analysis, force, log);
        Assert.Equal(0, result.Errors);
        return (analysis, result);
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { /* leave for inspection */ }
    }
}
