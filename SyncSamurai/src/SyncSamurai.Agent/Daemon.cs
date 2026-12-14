using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>
/// What the background agent does while it runs: scheduled backups, syncing as files change, and checking in with the
/// PC so the PC can show this device and ask it to back up.
/// The SSAGENT_*_SECONDS variables shorten the waits for testing.
/// </summary>
public static class Daemon
{
    /// <summary>Jobs asked for by hand (here or on the PC) and waiting for their turn; "" means all of them.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Asked = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>What the last check-in found; null before the first one.</summary>
    private static bool? _pcThere;
    private static Triggers? _triggers;

    public static void Ask(string job) => Asked[job] = true;

    /// <summary>Takes back requests not started yet; "" takes back all of them.</summary>
    public static void Unask(string job)
    {
        if (job.Length == 0) Asked.Clear();
        else Asked.TryRemove(job, out _);
    }
    /// <summary>Jobs the PC just set up or changed, waiting for their first run.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Fresh = new(StringComparer.OrdinalIgnoreCase);

    private static TimeSpan Wait(string variable, int seconds) =>
        TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable(variable), out int s) && s >= 0 ? s : seconds);

    public static async Task RunAsync(CancellationToken ct)
    {
        TimeSpan startDelay = Wait("SSAGENT_START_DELAY_SECONDS", 120);   // let the network come up after sign-in
        TimeSpan quiet = Wait("SSAGENT_QUIET_SECONDS", 30);
        TimeSpan longest = TimeSpan.FromMinutes(5);
        var checkIns = CheckInLoopAsync(ct);
        var notBefore = DateTime.UtcNow + startDelay;
        var syncNotBefore = notBefore;
        var watching = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pruned = DateTime.MinValue;
        var triggers = _triggers = new Triggers(DateTime.UtcNow);
        var holdUntil = DateTime.MinValue;   // after a failure: wait before trying the same start again
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                var cfg = AgentConfig.Load();
                if (DateTime.UtcNow - pruned > TimeSpan.FromDays(1)) { pruned = DateTime.UtcNow; AgentLog.Prune(cfg.KeepLogsDays); }
                ChangeWatcher.Apply(cfg);
                // Just started, or just switched on: changes made meanwhile were not seen, so go through everything once.
                var watched = cfg.Resources.Where(r => cfg.IsPaired && r.Enabled && r.Watches(cfg)).Select(r => r.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var name in watched.Except(watching)) ChangeWatcher.Mark(name, DateTime.UtcNow);
                watching = watched;

                var now = DateTime.UtcNow;
                // Looked at even while busy, so a time of day or a drive plugged in during a run isn't missed.
                var started = triggers.Due(cfg, now, _pcThere, r => r.Type == Protocol.PcJob.ToDevice || Directory.Exists(r.Path));
                if (!cfg.IsPaired || BackupRunner.IsRunning || !cfg.Resources.Any(r => r.Enabled)) continue;
                var asked = Asked.Keys.ToList();
                var due = new List<ResourceConfig>();
                var changed = new List<string>();
                if (!cfg.AutomationPaused)
                {
                    due = now >= notBefore ? Schedule.Due(cfg, now) : new();
                    if (now >= holdUntil)
                        due = due.Union(cfg.Resources.Where(r => started.Contains(r.Name, StringComparer.OrdinalIgnoreCase))).ToList();
                    if (now >= syncNotBefore)
                        changed = ChangeWatcher.Ready(now, n => Quiet(cfg, n, quiet), longest).Where(watching.Contains).ToList();
                }
                var jobs = due.Select(r => r.Name).ToList();
                try
                {
                    if (asked.Count > 0)
                    {
                        foreach (var name in asked) Asked.TryRemove(name, out _);
                        bool all = asked.Contains("");
                        string what = all ? "a backup" : "a backup of " + string.Join(", ", asked);
                        AgentLog.Write($"The PC asked for {what}.");
                        RunMonitor.Notify(Notice.Info, "The PC asked for a backup", $"{cfg.ServerName} asked this computer for {what}.");
                        var report = all ? await BackupRunner.RunAsync(cfg, null, ct) : await BackupRunner.ScheduledAsync(cfg, asked, ct);
                        triggers.Ran(all ? cfg.Resources.Select(r => r.Name) : asked);
                        _ = PowerControl.AfterBackupAsync(report);
                    }
                    else if (jobs.Count > 0)
                    {
                        var report = await BackupRunner.ScheduledAsync(cfg, jobs, ct);
                        triggers.Ran(jobs);
                        notBefore = DateTime.UtcNow;
                        _ = PowerControl.AfterBackupAsync(report);
                    }
                    else if (!Fresh.IsEmpty)
                    {
                        // Only the new jobs, and never followed by a shutdown: that was not what the user was asked about.
                        var names = Fresh.Keys.ToList();
                        Fresh.Clear();
                        await BackupRunner.SyncAsync(cfg, names, ct);
                    }
                    else if (changed.Count > 0)
                    {
                        // A sync of what changed never shuts the computer down: that would happen all day long.
                        AgentLog.Write("Files changed in: " + string.Join(", ", changed));
                        await BackupRunner.SyncAsync(cfg, changed, ct);
                    }
                }
                catch (ServerException ex)
                {
                    // PC off or away from home: try again later. A backup the person stopped is not owed any more.
                    if (RunMonitor.StoppedByUser) triggers.Ran(jobs);
                    holdUntil = notBefore = DateTime.UtcNow + Schedule.RetryAfter(cfg, due);
                    syncNotBefore = DateTime.UtcNow.AddMinutes(5);
                    if (asked.Count > 0) AgentLog.Write("Could not do the backup the PC asked for: " + ex.Message);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    holdUntil = notBefore = DateTime.UtcNow + Schedule.RetryAfter(cfg, due);
                    syncNotBefore = DateTime.UtcNow.AddMinutes(5);
                    AgentLog.Write("Backup problem: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ChangeWatcher.Stop();
            try { await checkIns; } catch (OperationCanceledException) { }
        }
    }

    private static TimeSpan Quiet(AgentConfig cfg, string job, TimeSpan usual) =>
        cfg.Resources.FirstOrDefault(r => r.Name.Equals(job, StringComparison.OrdinalIgnoreCase))?.Auto?.ChangeDelaySeconds is > 0 and var own
            ? TimeSpan.FromSeconds(own) : usual;

    private static List<ResourceConfig> SignOutJobs(AgentConfig cfg) => !cfg.IsPaired || cfg.AutomationPaused ? new()
        : cfg.Resources.Where(r => r.Enabled && r.Auto is { Off: false, OnSignOut: true } && (r.PcJobId.Length == 0 || cfg.AllowPcJobs)).ToList();

    /// <summary>How many jobs want to run before the user signs out.</summary>
    public static int SignOutCount(AgentConfig cfg) => SignOutJobs(cfg).Count;

    /// <summary>Runs the sign-out jobs; the agent's window holds the sign-out meanwhile. A run already going is ended.</summary>
    public static async Task RunSignOutAsync(CancellationToken ct)
    {
        var cfg = AgentConfig.Load();
        var jobs = SignOutJobs(cfg).Select(r => r.Name).ToList();
        if (jobs.Count == 0) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(15));
        RunMonitor.Stop();
        while (BackupRunner.IsRunning) await Task.Delay(200, limit.Token);
        AgentLog.Write("Signing out: backing up " + string.Join(", ", jobs));
        await BackupRunner.ScheduledAsync(cfg, jobs, limit.Token);
        _triggers?.Ran(jobs);
    }

    /// <summary>What this device tells the PC about itself.</summary>
    public static CheckInRequest Status(AgentConfig cfg)
    {
        var changed = ChangeWatcher.Changed;
        return new CheckInRequest(BackupRunner.Version, BackupRunner.Platform,
            cfg.Resources.Where(r => r.Enabled).Select(r => new DeviceJob(r.Name, changed.Contains(r.Name, StringComparer.OrdinalIgnoreCase))).ToList(),
            cfg.Resources.Any(r => r.Enabled && r.Watches(cfg)), BackupRunner.IsRunning, cfg.AllowPcRequests,
            cfg.LastSuccessUtc is { } t ? Api.ToUnixMs(t) : null,
            cfg.AllowPcJobs,
            cfg.AllowPcJobs ? ResourceDiscovery.Suggest().Select(s => new DevicePlace(s.Name, s.Path, s.Kind)).ToList() : null,
            cfg.AllowPcJobs ? PcJobs.States : null,
            PcJobs.Local(cfg), PcJobs.Applied.Concat(PcCommands.Done).ToList(), cfg.AutomationPaused);
    }

    private static async Task CheckInLoopAsync(CancellationToken ct)
    {
        TimeSpan every = Wait("SSAGENT_CHECKIN_SECONDS", 15);     // how long a Start on the PC can take to arrive
        await Task.Delay(Wait("SSAGENT_CHECKIN_SECONDS", 10), ct);
        while (!ct.IsCancellationRequested)
        {
            var cfg = AgentConfig.Load();
            if (cfg.IsPaired)
            {
                try
                {
                    using var client = ServerClient.ForConfig(cfg);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(TimeSpan.FromSeconds(20));
                    var answer = await client.CheckInAsync(Status(cfg), limit.Token);
                    _pcThere = true;
                    PcJobs.Change(answer.Changes ?? new());
                    PcCommands.Take(answer.Commands);
                    // A job just set up on the PC runs right away.
                    if (answer.PcJobs is { } jobs)
                        foreach (var name in PcJobs.Apply(jobs)) Fresh[name] = true;
                    if (answer.BackupRequested && cfg.AllowPcRequests) Ask("");
                }
                catch (Exception) when (!ct.IsCancellationRequested) { _pcThere = false; /* PC off, away, or an older SyncSamurai: quietly try again */ }
            }
            await Task.Delay(every < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : every, ct);
        }
    }
}
