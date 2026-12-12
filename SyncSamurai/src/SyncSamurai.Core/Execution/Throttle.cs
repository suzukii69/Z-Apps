using System.Diagnostics;

namespace SyncSamurai.Core.Execution;

/// <summary>A shared speed limit: every copy thread asks before writing, and waits if the job is ahead of the allowed rate.</summary>
public sealed class Throttle
{
    private readonly long _bytesPerSecond;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _lock = new();
    private long _granted;

    public Throttle(long bytesPerSecond) => _bytesPerSecond = Math.Max(1024, bytesPerSecond);

    public void Take(int bytes, CancellationToken ct)
    {
        TimeSpan wait;
        lock (_lock)
        {
            _granted += bytes;
            double due = (double)_granted / _bytesPerSecond;
            wait = TimeSpan.FromSeconds(due) - _clock.Elapsed;
        }
        if (wait > TimeSpan.Zero && ct.WaitHandle.WaitOne(wait)) ct.ThrowIfCancellationRequested();
    }
}
