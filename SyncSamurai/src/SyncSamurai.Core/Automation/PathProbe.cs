namespace SyncSamurai.Core.Automation;

/// <summary>
/// Answers "is this folder reachable?" without ever blocking for long.
/// Windows can take 20+ seconds to give up on an offline NAS (measured: 21 s for a dead IP),
/// and the scheduler asks about every job every tick. Each check runs in the background:
/// a fast answer (local disks, a NAS that's up) is used right away; a slow one keeps the
/// last known answer until the background check finishes. Only one check per folder runs at a time.
/// </summary>
public sealed class PathProbe
{
    private sealed class Entry
    {
        public bool? Known;
        public Task? InFlight;
    }

    private readonly Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, bool> _check;
    private readonly TimeSpan _wait;

    public PathProbe(Func<string, bool>? check = null, TimeSpan? wait = null)
    {
        _check = check ?? Directory.Exists;
        _wait = wait ?? TimeSpan.FromMilliseconds(300);
    }

    public bool IsReachable(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        Entry e;
        Task? started = null;
        lock (_map)
        {
            if (!_map.TryGetValue(path, out e!)) _map[path] = e = new Entry();
            if (e.InFlight is null || e.InFlight.IsCompleted)
            {
                var entry = e;
                e.InFlight = started = Task.Run(() =>
                {
                    bool ok;
                    try { ok = _check(path); } catch { ok = false; }
                    lock (_map) entry.Known = ok;
                });
            }
        }

        // Wait briefly only for a check this call started; a check that is already hanging is not waited on again.
        started?.Wait(_wait);
        lock (_map) return e.Known ?? false;
    }
}
