using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>
/// What the background agent does while it runs: scheduled backups, syncing as files change, and checking in with the
/// PC so the PC can show this device and ask it to back up.
/// The SSAGENT_*_SECONDS variables shorten the waits for testing.
/// </summary>
public static class Daemon
{
    private static int _requested;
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
        bool watching = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                var cfg = AgentConfig.Load();
                ChangeWatcher.Apply(cfg);
                // Just started, or just switched on: changes made meanwhile were not seen, so go through everything once.
                if (cfg.WatchChanges && !watching && cfg.IsPaired)
                    foreach (var r in cfg.Resources.Where(r => r.Enabled)) ChangeWatcher.Mark(r.Name, DateTime.UtcNow);
                watching = cfg.WatchChanges && cfg.IsPaired;

                if (!cfg.IsPaired || BackupRunner.IsRunning || !cfg.Resources.Any(r => r.Enabled)) continue;
                var now = DateTime.UtcNow;
                bool asked = Interlocked.Exchange(ref _requested, 0) == 1;
                bool due = now >= notBefore && Schedule.IsDue(cfg, now);
                var changed = cfg.WatchChanges && now >= syncNotBefore ? ChangeWatcher.Ready(now, quiet, longest) : new();
                try
                {
                    if (asked || due)
                    {
                        if (asked) AgentLog.Write("The PC asked for a backup.");
                        var report = await BackupRunner.RunAsync(cfg, null, ct);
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
                    // PC off or away from home: try again later.
                    notBefore = DateTime.UtcNow + Schedule.RetryAfter(cfg);
                    syncNotBefore = DateTime.UtcNow.AddMinutes(5);
                    if (asked) AgentLog.Write("Could not do the backup the PC asked for: " + ex.Message);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    notBefore = DateTime.UtcNow + Schedule.RetryAfter(cfg);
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

    /// <summary>What this device tells the PC about itself.</summary>
    public static CheckInRequest Status(AgentConfig cfg)
    {
        var changed = ChangeWatcher.Changed;
        return new CheckInRequest(BackupRunner.Version, BackupRunner.Platform,
            cfg.Resources.Where(r => r.Enabled).Select(r => new DeviceJob(r.Name, changed.Contains(r.Name, StringComparer.OrdinalIgnoreCase))).ToList(),
            cfg.WatchChanges, BackupRunner.IsRunning, cfg.AllowPcRequests,
            cfg.LastSuccessUtc is { } t ? Api.ToUnixMs(t) : null,
            cfg.AllowPcJobs,
            cfg.AllowPcJobs ? ResourceDiscovery.Suggest().Select(s => new DevicePlace(s.Name, s.Path, s.Kind)).ToList() : null,
            cfg.AllowPcJobs ? PcJobs.States : null);
    }

    private static async Task CheckInLoopAsync(CancellationToken ct)
    {
        TimeSpan every = Wait("SSAGENT_CHECKIN_SECONDS", 60);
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
                    // A job just set up on the PC runs right away.
                    if (answer.PcJobs is { } jobs)
                        foreach (var name in PcJobs.Apply(jobs)) Fresh[name] = true;
                    if (answer.BackupRequested && cfg.AllowPcRequests) Interlocked.Exchange(ref _requested, 1);
                }
                catch (Exception) when (!ct.IsCancellationRequested) { /* PC off, away, or an older SyncSamurai: quietly try again */ }
            }
            await Task.Delay(every < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : every, ct);
        }
    }
}
