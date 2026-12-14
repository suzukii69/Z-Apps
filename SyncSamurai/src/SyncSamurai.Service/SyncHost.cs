using System.Diagnostics;
using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Models;
using SyncSamurai.Receiver;

namespace SyncSamurai.Service;

/// <summary>
/// Runs the automatic jobs of one data folder without a desktop: the same scheduler and runner as the app,
/// a heartbeat so the app knows to keep its own scheduler off, and run reports the app turns into notifications.
/// </summary>
public sealed class SyncHost : IDisposable
{
    private readonly AppPaths _paths;
    private readonly Action<string> _log;
    private readonly SyncEngine _engine;
    private readonly ServiceStatus _status;
    private JobScheduler? _scheduler;
    private Timer? _heartbeat;
    private volatile IReadOnlyList<JobDefinition> _jobs = Array.Empty<JobDefinition>();
    private DateTime _jobsLoaded = DateTime.MinValue;
    private DateTime _jobsDirStamp;
    private readonly CancellationTokenSource _stop = new();
    private readonly ReceiverSupervisor _receiver;

    public SyncHost(AppPaths paths, Action<string> log)
    {
        _paths = paths;
        _log = log;
        _engine = new SyncEngine(paths);
        _status = new ServiceStatus
        {
            Pid = Environment.ProcessId,
            StartedUtc = DateTime.UtcNow,
            Account = $@"{Environment.UserDomainName}\{Environment.UserName}",
            Version = SyncSamurai.Protocol.AppVersion.Text,
        };
        _receiver = new ReceiverSupervisor(paths, log);
        _receiver.BackupFinished += (device, summary, problem) =>
        {
            try { ServiceEvents.Append(_paths, new ServiceEvent(DateTime.UtcNow, "device:" + device, device, summary, problem, false)); }
            catch { /* the app just won't show this one */ }
        };
    }

    public void Start()
    {
        ReloadJobs(force: true);
        var (maxParallel, paused, keepLogs) = ReadAppSettings();
        _engine.KeepLogsDays = keepLogs;
        _scheduler = new JobScheduler(Jobs, RunAsync) { MaxParallel = maxParallel, Paused = paused };
        _scheduler.Requested = Requested;
        _scheduler.Start(TimeSpan.FromSeconds(15));
        _heartbeat = new Timer(_ => Beat(), null, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        _log($"Started for {_paths.DataDir} as {_status.Account}: {_jobs.Count(j => j.Automation.Enabled)} automatic job(s).");
    }

    private IReadOnlyList<JobDefinition> Jobs()
    {
        ReloadJobs(force: false);
        return _jobs;
    }

    /// <summary>Picks up jobs edited in the app (checked at most every 20 seconds, only when the jobs folder changed).</summary>
    private void ReloadJobs(bool force)
    {
        if (!force && DateTime.UtcNow - _jobsLoaded < TimeSpan.FromSeconds(20)) return;
        _jobsLoaded = DateTime.UtcNow;
        try
        {
            var stamp = Directory.Exists(_paths.JobsDir)
                ? Directory.EnumerateFiles(_paths.JobsDir).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max()
                  .AddTicks(Directory.EnumerateFiles(_paths.JobsDir).Count())
                : DateTime.MinValue;
            if (!force && stamp == _jobsDirStamp) return;
            _jobsDirStamp = stamp;
            var store = new JobStore(_paths);
            _jobs = store.List();
            if (store.Unreadable.Count > 0) _log("Damaged job file(s), not loaded: " + string.Join(", ", store.Unreadable));
            if (!force) _log($"Jobs reloaded: {_jobs.Count(j => j.Automation.Enabled)} automatic job(s).");
        }
        catch (Exception ex) { _log("Could not read the jobs: " + ex.Message); }
    }

    private readonly object _statusLock = new();
    private int _running;

    /// <summary>Keeps service.json's RunningJobs current at once, not just at the next heartbeat.</summary>
    private void CountRunning(int delta)
    {
        lock (_statusLock)
        {
            _running = Math.Max(0, _running + delta);
            _status.RunningJobs = _running;
            if (_stop.IsCancellationRequested) return;
            try { _status.HeartbeatUtc = DateTime.UtcNow; _status.Write(_paths); }
            catch (Exception ex) { _log("Could not update service.json: " + ex.Message); }
        }
    }

    private void Beat()
    {
        try
        {
            lock (_statusLock)
            {
                _status.HeartbeatUtc = DateTime.UtcNow;
                _status.Write(_paths);
            }
            var (maxParallel, paused, keepLogs) = ReadAppSettings();
            if (_scheduler is { } s) { s.MaxParallel = maxParallel; s.Paused = paused; }
            _engine.KeepLogsDays = keepLogs;
        }
        catch (Exception ex) { _log("Heartbeat failed: " + ex.Message); }
        // Device backups: the service hosts the receiver while it runs, so phones can back up with nobody signed in.
        _receiver.CheckAsync(allowed: !_stop.IsCancellationRequested).GetAwaiter().GetResult();
    }

    /// <summary>The app's settings.json: the service follows "pause all automatic jobs" and the parallel limit.</summary>
    private (int MaxParallel, bool Paused, int KeepLogs) ReadAppSettings()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_paths.DataDir, "settings.json")));
            var r = doc.RootElement;
            int Get(string name, int fallback) =>
                r.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.Number } p
                    ? p.Value.GetInt32() : fallback;
            bool paused = r.EnumerateObject().FirstOrDefault(p => p.Name.Equals("AutomationPaused", StringComparison.OrdinalIgnoreCase))
                .Value.ValueKind == JsonValueKind.True;
            return (Math.Clamp(Get("MaxParallelJobs", 1), 1, 8), paused, Math.Clamp(Get("KeepLogsDays", 60), 1, 3650));
        }
        catch { return (1, false, 60); }
    }

    /// <summary>Runs the user asked for, once the folders they need are free.</summary>
    private IReadOnlyList<string> Requested(DateTime now) => PendingRuns.Take(_paths, now.ToUniversalTime(), id =>
    {
        if (_jobs.FirstOrDefault(j => j.Id == id) is not { } job) return true; // deleted since: forget it
        if (_scheduler!.IsActive(id)) return false;
        using var free = FolderGuard.TryClaim(_paths, job, out _);
        return free is not null;
    });

    private async Task RunAsync(JobScheduler.RunRequest req, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        _log($"[{req.Job.Name}] starting ({req.Trigger})");
        CountRunning(+1);
        AutoRunReport report;
        try
        {
            report = await Task.Run(() => AutoRunner.Run(_engine, req.Job, req.Trigger, linked.Token));
        }
        catch (Exception ex)
        {
            report = new AutoRunReport(req.Job, req.Trigger, DateTime.Now, TimeSpan.Zero, 0, 0, null, null, null, ex.Message);
        }
        finally { CountRunning(-1); }
        _log($"[{req.Job.Name}] {report.Summary}");
        try
        {
            ServiceEvents.Append(_paths, new ServiceEvent(DateTime.UtcNow, req.Job.Id, req.Job.Name, report.Summary,
                report.HasProblem, report.NothingToDo));
        }
        catch (Exception ex) { _log("Could not report the run to the app: " + ex.Message); }

        if (req.Job.ShutdownWhenDone && !_stop.IsCancellationRequested && !report.Busy)
            ScheduleShutdown(req.Job.Name);
    }

    /// <summary>Windows' own shutdown countdown: anyone signed in sees it and can cancel with "shutdown /a".</summary>
    private void ScheduleShutdown(string jobName)
    {
        try
        {
            if (_scheduler is { } s && _jobs.Any(j => s.IsActive(j.Id))) { _log("Shutdown skipped: other jobs are still running."); return; }
            string msg = $"SyncSamurai Pro finished '{jobName}' and will shut down the computer. To cancel, run: shutdown /a";
            Process.Start(new ProcessStartInfo("shutdown.exe", ["/s", "/t", "120", "/c", msg]) { CreateNoWindow = true, UseShellExecute = false });
            _log("Shutdown scheduled in 2 minutes (job setting 'shut down when done').");
        }
        catch (Exception ex) { _log("Could not schedule the shutdown: " + ex.Message); }
    }

    public void Stop()
    {
        _stop.Cancel();
        _scheduler?.Dispose(); // waits briefly for running jobs to notice the cancellation
        _heartbeat?.Dispose();
        _receiver.DisposeAsync().AsTask().GetAwaiter().GetResult();
        ServiceStatus.Remove(_paths);
        _log("Stopped.");
    }

    public void Dispose()
    {
        if (!_stop.IsCancellationRequested) Stop();
        _stop.Dispose();
    }
}
