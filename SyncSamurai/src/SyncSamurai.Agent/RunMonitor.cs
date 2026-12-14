using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>One file of the run in progress (or the last one), as the agent's window lists it.</summary>
public sealed class RunItem
{
    public const string Waiting = "waiting", Copying = "copying", Done = "done", Failed = "failed";

    public int Id { get; init; }
    public string Job { get; init; } = "";
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public long MtimeMs { get; init; }
    /// <summary>"send", "get", "conflict", "delete" or "delete-pc".</summary>
    public string Action { get; init; } = "send";
    public string State { get; set; } = Waiting;
    public int Percent { get; set; }
    public string Message { get; set; } = "";
    /// <summary>When it last changed, so the window only asks for what is new.</summary>
    public long Seq { get; set; }
}

/// <summary>Everything the window needs to draw the run: the totals always, the files only where they changed.</summary>
public sealed record RunView(string RunId, string State, bool Paused, long ElapsedMs, string Current, string Message,
    List<JobProgress> Jobs, List<RunItem> Items, long Seq);

/// <summary>A message for the person at this computer (the window shows it as a bubble by the tray).</summary>
public sealed record Notice(long Id, string Kind, string Title, string Text)
{
    public const string Info = "info", Problem = "problem", Important = "important";
}

/// <summary>
/// What the backup is doing right now, file by file, for the agent's window, with pause and stop. The window is a
/// separate program, so it asks over the local address (see <see cref="LocalApi"/>).
/// </summary>
public static class RunMonitor
{
    private static readonly object Gate = new();
    private static readonly List<RunItem> Items = new();
    private static readonly Dictionary<(string, string), RunItem> Index = new();
    private static readonly List<Notice> NoticeList = new();
    private static ProgressTracker? _tracker;
    private static CancellationTokenSource? _stop;
    private static long _seq, _noticeId;
    private static string _runId = "";
    private static volatile bool _paused;
    private static CancellationTokenSource? _job;
    private static string _jobName = "";
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase);

    public static bool Paused { get => _paused; set => _paused = value; }

    /// <summary>The run in progress (or the last one) was ended with "Stop".</summary>
    public static bool StoppedByUser { get; private set; }

    /// <summary>A new run begins: the list starts over. The returned token also ends when "Stop" is pressed.</summary>
    public static CancellationToken Start(ProgressTracker tracker, CancellationToken outer)
    {
        lock (Gate)
        {
            Items.Clear();
            Index.Clear();
            _tracker = tracker;
            _runId = Guid.NewGuid().ToString("N");
            _paused = false;
            StoppedByUser = false;
            Skip.Clear();
            _job = null;
            _jobName = "";
            _stop = CancellationTokenSource.CreateLinkedTokenSource(outer);
            return _stop.Token;
        }
    }

    public static void Stop()
    {
        lock (Gate) { _paused = false; StoppedByUser = true; _stop?.Cancel(); }
    }

    /// <summary>Stops one job of the run: now if it is being worked on, otherwise it is passed over.</summary>
    public static void StopJob(string job)
    {
        lock (Gate)
        {
            Skip.Add(job);
            if (!job.Equals(_jobName, StringComparison.OrdinalIgnoreCase)) return;
            _paused = false;
            _job?.Cancel();
        }
    }

    /// <summary>The token for one job's share of the run; already ended if that job was stopped.</summary>
    public static CancellationTokenSource BeginJob(string job, CancellationToken run)
    {
        lock (Gate)
        {
            var own = CancellationTokenSource.CreateLinkedTokenSource(run);
            if (Skip.Contains(job)) own.Cancel();
            (_job, _jobName) = (own, job);
            return own;
        }
    }

    public static void EndJob() { lock (Gate) (_job, _jobName) = (null, ""); }

    public static async Task WaitWhilePausedAsync(CancellationToken ct)
    {
        while (_paused) await Task.Delay(200, ct);
    }

    public static void Plan(string job, IEnumerable<(string Path, long Size, long MtimeMs, string Action)> files)
    {
        lock (Gate)
            foreach (var f in files)
            {
                var item = new RunItem { Id = Items.Count, Job = job, Path = f.Path, Size = f.Size, MtimeMs = f.MtimeMs, Action = f.Action, Seq = ++_seq };
                Items.Add(item);
                Index[(job, f.Path)] = item;
            }
    }

    public static void Copying(string job, string path, long done)
    {
        lock (Gate)
        {
            if (!Index.TryGetValue((job, path), out var item)) return;
            int percent = item.Size <= 0 ? 0 : (int)Math.Clamp(done * 100 / item.Size, 0, 100);
            if (item.State == RunItem.Copying && item.Percent == percent) return;
            item.State = RunItem.Copying;
            item.Percent = percent;
            item.Seq = ++_seq;
        }
    }

    public static void Finished(string job, string path, bool ok, string message = "")
    {
        lock (Gate)
        {
            if (!Index.TryGetValue((job, path), out var item)) return;
            item.State = ok ? RunItem.Done : RunItem.Failed;
            item.Percent = ok ? 100 : item.Percent;
            item.Message = message;
            item.Seq = ++_seq;
        }
    }

    /// <param name="runId">The run the caller already has, with <paramref name="since"/> the change it has seen.</param>
    public static RunView View(string runId, long since, int max = 2000)
    {
        lock (Gate)
        {
            if (runId != _runId) since = 0;
            var changed = Items.Where(i => i.Seq > since).OrderBy(i => i.Seq).Take(max)
                .Select(i => new RunItem { Id = i.Id, Job = i.Job, Path = i.Path, Size = i.Size, MtimeMs = i.MtimeMs, Action = i.Action, State = i.State, Percent = i.Percent, Message = i.Message, Seq = i.Seq })
                .ToList();
            var snap = _tracker?.Snapshot();
            return new RunView(_runId, snap?.State ?? "", _paused, snap?.DurationMs ?? 0, snap?.CurrentFile ?? "", snap?.Message ?? "",
                snap?.Jobs.ToList() ?? new(), changed, changed.Count > 0 ? changed[^1].Seq : since);
        }
    }

    /// <summary>
    /// What the PC hasn't heard of yet: the files that changed after <paramref name="since"/>, oldest change first, and
    /// how far that goes. Nothing once a newer run has taken over from <paramref name="tracker"/>.
    /// </summary>
    public static (List<FileProgress> Files, long Seq) Changes(ProgressTracker tracker, long since, int max)
    {
        lock (Gate)
        {
            if (_tracker != tracker) return (new(), since);
            var changed = Items.Where(i => i.Seq > since).OrderBy(i => i.Seq).Take(max).ToList();
            return (changed.Select(i => new FileProgress(i.Id, i.Job, i.Path, i.Size, i.MtimeMs, i.Action, i.State, i.Percent, i.Message)).ToList(),
                changed.Count > 0 ? changed[^1].Seq : since);
        }
    }

    public static void Notify(string kind, string title, string text)
    {
        lock (Gate)
        {
            NoticeList.Add(new Notice(++_noticeId, kind, title, text));
            if (NoticeList.Count > 50) NoticeList.RemoveAt(0);
        }
    }

    public static List<Notice> Notices(long after)
    {
        lock (Gate) return NoticeList.Where(n => n.Id > after).ToList();
    }

    public static long LastNotice { get { lock (Gate) return _noticeId; } }
}
