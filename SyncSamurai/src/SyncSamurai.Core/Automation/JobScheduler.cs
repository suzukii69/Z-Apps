using System.Globalization;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Core.Automation;

/// <summary>
/// Decides when automatic jobs run and runs them (at most <see cref="MaxParallel"/> at a time, never the same job twice).
/// Triggers: every N minutes, daily times, file changes (watchers + quiet period), drive connected, program start.
/// <see cref="Tick"/> is driven by a timer in the app and called directly by tests with a fake clock.
/// </summary>
public sealed class JobScheduler : IDisposable
{
    public sealed record RunRequest(JobDefinition Job, string Trigger);

    private sealed class JobClock
    {
        public DateTime Created;
        public DateTime? LastRun;
        public DateTime? LastChange;
        public bool? WasReachable;
        public DateTime? StartDue;        // when the program-start trigger becomes due (after its delay)
        public string? Pending;          // a due trigger waiting for the folders to be reachable / a free slot
        public List<FileSystemWatcher> Watchers = new();
        public string WatchKey = "";
    }

    private readonly Func<IReadOnlyList<JobDefinition>> _jobs;
    private readonly Func<RunRequest, CancellationToken, Task> _run;
    private readonly Func<string, bool> _reachable;
    private readonly object _lock = new();
    private readonly Dictionary<string, JobClock> _clocks = new();
    private readonly Queue<RunRequest> _queue = new();
    private readonly HashSet<string> _active = new();   // queued, running (auto) or claimed by a manual run
    private readonly List<Task> _runningTasks = new();
    private readonly CancellationTokenSource _cts = new();
    private Timer? _timer;
    private DateTime? _lastTick;
    private bool _firstTick = true;
    private int _running;

    public JobScheduler(Func<IReadOnlyList<JobDefinition>> jobs, Func<RunRequest, CancellationToken, Task> run,
        Func<string, bool>? reachable = null)
    {
        _jobs = jobs;
        _run = run;
        _reachable = reachable ?? new PathProbe().IsReachable;
    }

    public int MaxParallel { get; set; } = 1;

    /// <summary>While paused, due triggers are dropped (not saved up for later).</summary>
    public bool Paused { get; set; }

    /// <summary>Tests turn this off; the app keeps it on.</summary>
    public bool UseFileWatchers { get; init; } = true;

    /// <summary>Gives the ids of jobs the user asked to run that may start now (see <see cref="PendingRuns"/>).</summary>
    public Func<DateTime, IReadOnlyList<string>>? Requested { get; set; }

    public event Action<RunRequest>? RunStarting;

    /// <summary>A job was queued and waits for its turn (it may start straight away). Raised while the scheduler is locked: don't block.</summary>
    public event Action<RunRequest>? Queued;

    public void Start(TimeSpan interval)
    {
        var current = interval;
        _timer = new Timer(_ =>
        {
            SafeTick();
            // Look every second while a job is timed in seconds, so it runs when it says.
            var wanted = TickInterval(interval);
            if (wanted != current) _timer?.Change(current = wanted, wanted);
        }, null, TimeSpan.FromSeconds(2), interval);
    }

    /// <summary>How often to look: the usual interval, or every second when an enabled job is timed in seconds.</summary>
    public TimeSpan TickInterval(TimeSpan usual)
    {
        try
        {
            return _jobs().Any(j => j.Automation is { Enabled: true, Every: > 0, EveryUnit: IntervalUnit.Seconds })
                ? TimeSpan.FromSeconds(1) : usual;
        }
        catch { return usual; } // the job list could not be read just now
    }

    private void SafeTick()
    {
        try { Tick(DateTime.Now); } catch { /* a bad tick must never kill the timer */ }
    }

    public void Tick(DateTime now)
    {
        lock (_lock)
        {
            var jobs = _jobs();
            var live = new HashSet<string>(jobs.Select(j => j.Id));
            foreach (var gone in _clocks.Keys.Where(k => !live.Contains(k)).ToList())
            {
                DisposeWatchers(_clocks[gone]);
                _clocks.Remove(gone);
            }

            foreach (var job in jobs)
            {
                var a = job.Automation;
                if (!_clocks.TryGetValue(job.Id, out var clock))
                    _clocks[job.Id] = clock = new JobClock { Created = now };

                if (!a.Enabled || !a.HasAnyTrigger)
                {
                    DisposeWatchers(clock);
                    clock.Pending = null;
                    continue;
                }

                string? due = Due(job, clock, now);
                if (due is null) continue;
                if (Paused) { clock.Pending = null; clock.LastChange = null; continue; }
                if (_active.Contains(job.Id)) continue; // already running; daily/start triggers stay in Pending
                Enqueue(job, clock, due, now);
            }
            _lastTick = now;
            _firstTick = false;
        }
        // Asked for by hand: these start even while automatic runs are paused, without waiting for a free slot.
        foreach (var id in Requested?.Invoke(now) ?? Array.Empty<string>())
            if (_jobs().FirstOrDefault(j => j.Id == id) is { } asked) RunNow(asked, "asked for", atOnce: true);
        Pump();
    }

    private string? Due(JobDefinition job, JobClock clock, DateTime now)
    {
        var a = job.Automation;

        // Triggers that are remembered until they can actually run.
        if (_firstTick && a.OnAppStart) clock.StartDue = now.AddSeconds(Math.Max(0, a.StartDelaySeconds));
        if (clock.StartDue is { } startDue && now >= startDue)
        {
            clock.Pending ??= "program start";
            clock.StartDue = null;
        }
        if (DailyTimePassed(a, _lastTick ?? clock.Created, now)) clock.Pending ??= "scheduled time";

        string? left = VolumePath.TryResolve(job.LeftPath);
        // A multi-target job runs as soon as any of its targets is there.
        bool reachable = left is not null && _reachable(left) &&
            job.ExtraTargets.Prepend(job.RightPath).Select(VolumePath.TryResolve).Any(t => t is not null && _reachable(t));
        bool justConnected = clock.WasReachable == false && reachable;
        clock.WasReachable = reachable;

        if (UseFileWatchers && a.OnFileChange && reachable) EnsureWatchers(job, clock);
        if (!reachable) return null;

        if (a.OnDriveConnect && justConnected) return "folders connected";
        if (clock.Pending is { } p) return p;
        if (a.Every > 0 && now - (clock.LastRun ?? clock.Created) >= a.Interval())
            return "every " + a.EveryText();
        if (a.OnFileChange && clock.LastChange is { } lc && now - lc >= TimeSpan.FromSeconds(Math.Max(1, a.FileChangeDelaySeconds)))
            return "files changed";
        return null;
    }

    private void Enqueue(JobDefinition job, JobClock clock, string trigger, DateTime now, bool atOnce = false)
    {
        _active.Add(job.Id);
        clock.LastRun = now;
        clock.Pending = null;
        clock.LastChange = null;
        var request = new RunRequest(job, trigger);
        if (atOnce) Launch(request);
        else _queue.Enqueue(request);
        Queued?.Invoke(request);
    }

    private void Pump()
    {
        lock (_lock)
        {
            while (_running < Math.Max(1, MaxParallel) && _queue.Count > 0)
            {
                Launch(_queue.Dequeue());
            }
        }
    }

    /// <summary>Starts one run. Called with the lock held.</summary>
    private void Launch(RunRequest req)
    {
                _running++;
                RunStarting?.Invoke(req);
                var task = Task.Run(async () =>
                {
                    try { await _run(req, _cts.Token); }
                    catch { /* the runner reports its own failures */ }
                    finally
                    {
                        lock (_lock)
                        {
                            _running--;
                            _active.Remove(req.Job.Id);
                            if (_clocks.TryGetValue(req.Job.Id, out var c))
                            {
                                c.LastRun = DateTime.Now;
                                c.LastChange = null; // our own copying fired the watchers; don't run again because of it
                            }
                        }
                        Pump();
                    }
                });
                _runningTasks.Add(task);
                _runningTasks.RemoveAll(t => t.IsCompleted);
    }

    /// <summary>Queues a job right now (e.g. "Run automatic jobs now"). False if it's already queued or running.</summary>
    public bool RunNow(JobDefinition job, string trigger, bool atOnce = false)
    {
        lock (_lock)
        {
            if (_active.Contains(job.Id)) return false;
            if (!_clocks.TryGetValue(job.Id, out var clock)) _clocks[job.Id] = clock = new JobClock { Created = DateTime.Now };
            Enqueue(job, clock, trigger, DateTime.Now, atOnce);
        }
        Pump();
        return true;
    }

    /// <summary>A manual run takes the job so automation leaves it alone. False if automation has it.</summary>
    public bool TryClaim(string jobId)
    {
        lock (_lock) return _active.Add(jobId);
    }

    public void Release(string jobId)
    {
        lock (_lock)
        {
            _active.Remove(jobId);
            if (_clocks.TryGetValue(jobId, out var c)) { c.LastRun = DateTime.Now; c.LastChange = null; }
        }
    }

    public bool IsActive(string jobId)
    {
        lock (_lock) return _active.Contains(jobId);
    }

    /// <summary>Called by the file watchers (and tests).</summary>
    public void NotifyChange(string jobId, DateTime when)
    {
        lock (_lock)
        {
            if (_active.Contains(jobId)) return; // changes made while the job itself is running are its own
            if (_clocks.TryGetValue(jobId, out var c)) c.LastChange = when;
        }
    }

    /// <summary>When the next timed run is expected (for display). Null if only event-based.</summary>
    public DateTime? NextTimedRun(JobDefinition job, DateTime now)
    {
        var a = job.Automation;
        if (!a.Enabled) return null;
        DateTime? next = null;
        lock (_lock)
        {
            if (a.Every > 0)
            {
                var basis = _clocks.TryGetValue(job.Id, out var c) ? c.LastRun ?? c.Created : now;
                var t = basis + a.Interval();
                next = t < now ? now : t;
            }
        }
        for (int d = 0; d < 8; d++)
        {
            var day = now.Date.AddDays(d);
            if (a.Days.Count > 0 && !a.Days.Contains(day.DayOfWeek)) continue;
            foreach (var time in ParseTimes(a.DailyTimes).OrderBy(x => x))
            {
                var t = day + time;
                if (t > now) return next is { } n && n < t ? n : t;
            }
        }
        return next;
    }

    private static bool DailyTimePassed(AutomationOptions a, DateTime from, DateTime to)
    {
        if (a.DailyTimes.Count == 0 || to <= from) return false;
        var times = ParseTimes(a.DailyTimes).ToList();
        if (to - from > TimeSpan.FromDays(8)) from = to.AddDays(-8);
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            if (a.Days.Count > 0 && !a.Days.Contains(day.DayOfWeek)) continue;
            foreach (var t in times)
            {
                var at = day + t;
                if (at > from && at <= to) return true;
            }
        }
        return false;
    }

    public static IEnumerable<TimeSpan> ParseTimes(IEnumerable<string> times)
    {
        foreach (var s in times)
            if (TimeSpan.TryParseExact(s.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t)
                && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                yield return t;
    }

    // ---------- file watchers ----------

    private void EnsureWatchers(JobDefinition job, JobClock clock)
    {
        string? left = VolumePath.TryResolve(job.LeftPath), right = VolumePath.TryResolve(job.RightPath);
        if (left is null || right is null) return;
        string key = left + "|" + right + "|" + job.Automation.OnFileChange;
        if (clock.WatchKey == key && clock.Watchers.Count > 0 && clock.Watchers.All(w => w.EnableRaisingEvents)) return;
        DisposeWatchers(clock);
        clock.WatchKey = key;
        foreach (var root in new[] { left, right })
        {
            try
            {
                var w = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                string id = job.Id;
                FileSystemEventHandler onChange = (_, e) => OnWatcherEvent(id, e.FullPath);
                w.Changed += onChange;
                w.Created += onChange;
                w.Deleted += onChange;
                w.Renamed += (_, e) => OnWatcherEvent(id, e.FullPath);
                w.Error += (_, _) => NotifyChange(id, DateTime.Now); // buffer overflow: assume something changed
                w.EnableRaisingEvents = true;
                clock.Watchers.Add(w);
            }
            catch
            {
                // Network shares sometimes refuse change notifications; timed triggers still work.
            }
        }
    }

    private void OnWatcherEvent(string jobId, string fullPath)
    {
        if (fullPath.Contains("\\" + PathFilter.DataFolderName + "\\", StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith("\\" + PathFilter.DataFolderName, StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith(PathFilter.TempSuffix, StringComparison.OrdinalIgnoreCase))
            return;
        NotifyChange(jobId, DateTime.Now);
    }

    private static void DisposeWatchers(JobClock clock)
    {
        foreach (var w in clock.Watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { /* ignore */ }
        }
        clock.Watchers.Clear();
        clock.WatchKey = "";
    }

    /// <summary>Stops the timer, asks running jobs to stop, and waits a little for them to finish their current file.</summary>
    public void Shutdown(TimeSpan wait)
    {
        _timer?.Dispose();
        _cts.Cancel();
        Task[] tasks;
        lock (_lock) tasks = _runningTasks.ToArray();
        try { Task.WaitAll(tasks, wait); } catch { /* ignore */ }
    }

    public void Dispose()
    {
        Shutdown(TimeSpan.FromSeconds(5));
        lock (_lock) foreach (var c in _clocks.Values) DisposeWatchers(c);
        _cts.Dispose();
    }
}
