using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>
/// Counts what a running backup is doing and tells the PC about once a second, for its Device Monitor. Telling the PC
/// must never get in the way of the backup: failures (an older SyncSamurai, a network hiccup) are ignored.
/// </summary>
public sealed class ProgressTracker : IAsyncDisposable
{
    public sealed class Job(string name)
    {
        public string Name = name;
        public string State = JobProgress.Waiting;
        public int Files, FilesToSend, FilesSent, Errors;
        public long Bytes, BytesToSend, BytesSent;
        public DateTime? Started, Ended;
    }

    private readonly object _gate = new();
    private readonly ServerClient _client;
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private string _state = BackupProgress.Running, _current = "", _message = "";
    private DateTime? _ended;
    private long _told;   // how far the PC has heard about single files
    private const int FilesAReport = 1500;

    public List<Job> Jobs { get; }

    public ProgressTracker(ServerClient client, IEnumerable<string> jobs)
    {
        _client = client;
        Jobs = jobs.Select(n => new Job(n)).ToList();
        _loop = LoopAsync();
    }

    /// <summary>Changes the counters (safe while the report is being made).</summary>
    public void Update(Action change) { lock (_gate) change(); }

    public void File(string name) { lock (_gate) _current = name; }

    public void Finish(string state, string message)
    {
        lock (_gate)
        {
            _state = state;
            _message = message;
            _current = "";
            _ended = DateTime.UtcNow;
            foreach (var j in Jobs.Where(j => j.State is JobProgress.Scanning or JobProgress.Sending))
            {
                j.State = JobProgress.Failed;
                j.Ended = _ended;
            }
        }
    }

    public BackupProgress Snapshot()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            return new BackupProgress(_runId, _state, Api.ToUnixMs(_started), (long)((_ended ?? now) - _started).TotalMilliseconds,
                _current, _message,
                Jobs.Select(j => new JobProgress(j.Name, j.State, j.Files, j.Bytes, j.FilesToSend, j.BytesToSend, j.FilesSent, j.BytesSent, j.Errors,
                    j.Started is { } s ? (long)((j.Ended ?? now) - s).TotalMilliseconds : 0)).ToList());
        }
    }

    private async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await SendAsync();
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>True when the report got through and there are more files to tell about.</summary>
    private async Task<bool> SendAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // The answer carries a Stop pressed on the PC, so it takes effect at once.
            var (files, seq) = RunMonitor.Changes(this, _told, FilesAReport);
            var answer = await _client.ProgressAsync(Snapshot() with { Files = files.Count > 0 ? files : null }, limit.Token);
            _told = seq;
            if (_ended is null) PcCommands.Take(answer.Commands?.Where(c => c.Action == DeviceCommand.Stop).ToList());
            return files.Count == FilesAReport;
        }
        catch (Exception) { return false; /* only the monitor misses out */ }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _loop;
        for (int i = 0; i < 100 && await SendAsync(); i++) { }   // how it ended, and any files still to tell about
        _stop.Dispose();
    }
}
