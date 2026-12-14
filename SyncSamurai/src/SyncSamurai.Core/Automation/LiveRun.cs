using System.Collections.Concurrent;
using System.Text.Json;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Planning;

namespace SyncSamurai.Core.Automation;

public sealed record LiveFile(string Path, long Done, long Bytes);

/// <summary>How far an automatic run has got, for the app to draw.</summary>
public sealed record LiveRun(DateTime WhenUtc, int Done, int Total, long BytesDone, long BytesTotal, List<LiveFile> Files)
{
    /// <summary>Set while the run has not started because another job is using its folders.</summary>
    public string Waiting { get; init; } = "";

    /// <summary>"Target 2 of 3" for a multi-target job.</summary>
    public string Target { get; init; } = "";

    public double Percent => BytesTotal > 0 ? Math.Min(100, BytesDone * 100.0 / BytesTotal)
        : Total > 0 ? Math.Min(100, Done * 100.0 / Total) : 0;
}

/// <summary>
/// Automatic runs have no window of their own (the background service has none at all), so while one is syncing it
/// rewrites a small file, results\JobId.live.json, that the app reads. The file goes away when the run ends.
/// </summary>
public sealed class LiveRuns : IDisposable
{
    /// <summary>A file not rewritten for this long was left behind by a run that died.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(500);

    private readonly string _file, _target;
    private readonly int _total;
    private readonly long _bytesTotal;
    private readonly ConcurrentDictionary<SyncAction, long> _copying = new();
    private readonly object _gate = new();
    private readonly Timer _timer;
    private int _done;
    private long _bytesDone;
    private bool _closed;

    public LiveRuns(AppPaths paths, string jobId, SyncPlan plan, string target = "")
    {
        _target = target;
        _file = FileOf(paths, jobId);
        _total = plan.Actions.Count;
        _bytesTotal = plan.BytesToCopy;
        Hooks = new ExecutionHooks
        {
            FileProgress = (a, done) => _copying[a] = done,
            ActionCompleted = (a, _, _) =>
            {
                _copying.TryRemove(a, out _);
                Interlocked.Increment(ref _done);
                Interlocked.Add(ref _bytesDone, a.Bytes);
            },
        };
        Write();
        _timer = new Timer(_ => Write(), null, Every, Every);
    }

    /// <summary>Hand these to the sync so this can follow it.</summary>
    public ExecutionHooks Hooks { get; }

    public static string FileOf(AppPaths paths, string jobId) =>
        Path.Combine(paths.DataDir, "results", JobStore.SafeFileName(jobId) + ".live.json");

    /// <summary>The run of this job that is syncing now, or null.</summary>
    public static LiveRun? Read(AppPaths paths, string jobId, DateTime? nowUtc = null)
    {
        try
        {
            string file = FileOf(paths, jobId);
            if (!File.Exists(file)) return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var run = JsonSerializer.Deserialize<LiveRun>(stream);
            return run is null || (nowUtc ?? DateTime.UtcNow) - run.WhenUtc > Stale ? null : run;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Waiting(AppPaths paths, string jobId, string why) =>
        Save(FileOf(paths, jobId), new LiveRun(DateTime.UtcNow, 0, 0, 0, 0, new()) { Waiting = why });

    public static void Clear(AppPaths paths, string jobId)
    {
        string file = FileOf(paths, jobId);
        try { File.Delete(file); File.Delete(file + ".tmp"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* goes stale by itself */ }
    }

    private static void Save(string file, LiveRun run)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(run));
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next write will do */ }
    }

    private void Write()
    {
        lock (_gate)
        {
            if (_closed) return;
            var files = _copying.Select(c => new LiveFile(c.Key.RelPath, Math.Min(c.Value, c.Key.Bytes), c.Key.Bytes)).ToList();
            var run = new LiveRun(DateTime.UtcNow, _done, _total, Interlocked.Read(ref _bytesDone) + files.Sum(f => f.Done), _bytesTotal, files) { Target = _target };
            Save(_file, run);
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            _closed = true;
            try { File.Delete(_file); File.Delete(_file + ".tmp"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* goes stale by itself */ }
        }
    }
}
