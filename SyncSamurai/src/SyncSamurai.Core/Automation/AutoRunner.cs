using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Logging;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Core.Automation;

public sealed record AutoRunReport(
    JobDefinition Job,
    string Trigger,
    DateTime Started,
    TimeSpan Elapsed,
    int PlannedChanges,
    int Conflicts,
    SyncResult? Result,
    string? SafetyBlock,
    string? NotConnected,
    string? Error)
{
    public bool NothingToDo => Result is null && SafetyBlock is null && NotConnected is null && Error is null;

    public bool HasProblem => SafetyBlock is not null || NotConnected is not null || Error is not null || Conflicts > 0
                              || Result is { Errors: > 0 } || Result is { Skipped: > 0 } || Result is { Cancelled: true }
                              || Result?.ConnectionLost is not null;

    /// <summary>True when the job didn't run because another SyncSamurai process was already running it.</summary>
    public bool Busy { get; init; }

    public string Summary
    {
        get
        {
            if (Busy) return "Already running elsewhere; skipped";
            if (Error is not null) return "Error: " + Error;
            if (NotConnected is not null) return "Not connected: " + NotConnected;
            if (SafetyBlock is not null) return "Safety stop, nothing changed: " + SafetyBlock;
            string conflicts = Conflicts > 0 ? $", {Conflicts} conflict{(Conflicts == 1 ? "" : "s")} need a decision" : "";
            if (Result is null) return "Already in sync" + conflicts;
            var r = Result;
            int n = r.Changes;
            string text = $"{n} change{(n == 1 ? "" : "s")} synced";
            if (r.Errors > 0) text += $", {r.Errors} error{(r.Errors == 1 ? "" : "s")}";
            if (r.Skipped > 0) text += $", {r.Skipped} skipped";
            if (r.LockedCopied > 0) text += $", {r.LockedCopied} copied while in use";
            if (r.SourcesRemoved > 0) text += $", {r.SourcesRemoved} moved off the source";
            if (r.ConnectionLost is not null) text += " (connection lost)";
            else if (r.TimedOut) text += " (time limit reached)";
            else if (r.Cancelled) text += " (stopped)";
            return text + conflicts;
        }
    }
}

/// <summary>Runs a job with nobody watching: before-run program, Analyze, Sync (never overriding a safety stop), after-run program or e-mail.</summary>
public static class AutoRunner
{
    public static AutoRunReport Run(SyncEngine engine, JobDefinition job, string trigger, CancellationToken ct,
        Action<string>? echo = null)
    {
        var started = DateTime.Now;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var log = engine.CreateRunLog(job, echo, job.Name);
        using var stop = StopRequests.Follow(engine.Paths, job.Id, ct);
        var report = RunCore(engine, job, trigger, stop.Token, log, started, sw);
        if (!report.Busy) After(engine, report, log);
        return report;
    }

    private static AutoRunReport RunCore(SyncEngine engine, JobDefinition job, string trigger, CancellationToken ct,
        JobLogger log, DateTime started, System.Diagnostics.Stopwatch sw)
    {
        try
        {
            if (!RunHooks.RunBefore(job, log))
                return new AutoRunReport(job, trigger, started, sw.Elapsed, 0, 0, null, null, null, "the before-run program failed");

            // Held from before the folders are read until the last file is written.
            using var folders = WaitForFolders(engine.Paths, job, log, ct);

            return job.IsMultiTarget ? RunTargets(engine, job, trigger, ct, log, started, sw)
                : SyncOne(engine, job, trigger, ct, log, started, sw);
        }
        catch (JobBusyException ex)
        {
            log.Info(ex.Message);
            return new AutoRunReport(job, trigger, started, sw.Elapsed, 0, 0, null, null, null, null) { Busy = true };
        }
        catch (SideUnavailableException ex)
        {
            return new AutoRunReport(job, trigger, started, sw.Elapsed, 0, 0, null, null, ex.Message, null);
        }
        catch (OperationCanceledException)
        {
            log.Info("Automatic run stopped.");
            return new AutoRunReport(job, trigger, started, sw.Elapsed, 0, 0, new SyncResult { Cancelled = true }, null, null, null);
        }
        catch (Exception ex)
        {
            log.Error($"Automatic run failed: {ex.Message}");
            return new AutoRunReport(job, trigger, started, sw.Elapsed, 0, 0, null, null, null, ex.Message);
        }
    }

    /// <summary>A multi-target job: each target in turn. One that can't be reached or filled doesn't stop the others.</summary>
    private static AutoRunReport RunTargets(SyncEngine engine, JobDefinition job, string trigger, CancellationToken ct,
        JobLogger log, DateTime started, System.Diagnostics.Stopwatch sw)
    {
        var parts = MultiTarget.Parts(job, engine.Paths, ct);
        var total = new SyncResult();
        int actions = 0, conflicts = 0;
        var failed = new List<string>();
        if (parts[0].Layout?.Shortfall(job.MaxFillPercent) is { } shortfall)
        {
            log.Error(shortfall);
            failed.Add(shortfall);
        }
        for (int i = 0; i < parts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string where = $"target {i + 1} of {parts.Count} ({parts[i].RightPath})";
            log.Info("Starting " + where);
            try
            {
                var one = SyncOne(engine, parts[i], trigger, ct, log, started, sw, $"Target {i + 1} of {parts.Count}");
                actions += one.PlannedChanges;
                conflicts += one.Conflicts;
                if (one.SafetyBlock is not null) failed.Add($"{where}: {one.SafetyBlock}");
                if (one.Result is { } r)
                {
                    total.Copied += r.Copied; total.Moved += r.Moved; total.Deleted += r.Deleted; total.Skipped += r.Skipped;
                    total.Errors += r.Errors; total.BytesCopied += r.BytesCopied;
                    total.Cancelled |= r.Cancelled; total.ConnectionLost ??= r.ConnectionLost;
                }
                if (one.SafetyBlock is null) BackupSets.Write(job, i);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or JobBusyException))
            {
                log.Error($"{where}: {ex.Message}");
                failed.Add($"{where}: {ex.Message}");
            }
        }
        return new AutoRunReport(job, trigger, started, sw.Elapsed, actions, conflicts, actions > 0 ? total : null, null, null,
            failed.Count > 0 ? string.Join("; ", failed) : null);
    }

    private static AutoRunReport SyncOne(SyncEngine engine, JobDefinition job, string trigger, CancellationToken ct,
        JobLogger log, DateTime started, System.Diagnostics.Stopwatch sw, string target = "")
    {
            var analysis = engine.Analyze(job, ct);
            var plan = analysis.Plan;

            if (plan.SafetyBlock is not null)
            {
                log.Error($"Automatic run ({trigger}) stopped by safety check: {plan.SafetyBlock} Nothing was changed.");
                return new AutoRunReport(job, trigger, started, sw.Elapsed, plan.Actions.Count, plan.Conflicts.Count,
                    null, plan.SafetyBlock, null, null);
            }

            if (plan.Actions.Count == 0 && !plan.HasWork)
            {
                foreach (var c in plan.Conflicts) log.Info($"Conflict left for you: '{c.RelPath}' ({c.Reason})");
                return new AutoRunReport(job, trigger, started, sw.Elapsed, 0, plan.Conflicts.Count, null, null, null, null);
            }

            if (job.Automation.WaitBeforeSyncSeconds > 0 && plan.Actions.Count > 0)
            {
                // Let files that are still being written settle, then look again so nothing half-written is copied.
                log.Info($"Waiting {job.Automation.WaitBeforeSyncSeconds} s before syncing, then checking again");
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(job.Automation.WaitBeforeSyncSeconds))) ct.ThrowIfCancellationRequested();
                analysis = engine.Analyze(job, ct);
                plan = analysis.Plan;
                if (plan.SafetyBlock is not null)
                {
                    log.Error($"Automatic run ({trigger}) stopped by safety check: {plan.SafetyBlock} Nothing was changed.");
                    return new AutoRunReport(job, trigger, started, sw.Elapsed, plan.Actions.Count, plan.Conflicts.Count,
                        null, plan.SafetyBlock, null, null);
                }
            }

            log.Info($"Automatic run ({trigger}): {plan.Actions.Count} changes, {plan.Conflicts.Count} conflicts");
            SyncResult result;
            using (var live = new LiveRuns(engine.Paths, job.OwnerJobId ?? job.Id, plan, target))
                result = engine.Sync(analysis, force: false, log, null, ct, live.Hooks);
            foreach (var c in plan.Conflicts) log.Info($"Conflict left for you: '{c.RelPath}' ({c.Reason})");
            log.Info($"Automatic run finished: {result.Copied} copied, {result.Moved} renamed, {result.Deleted} deleted, " +
                     $"{result.Skipped} skipped, {result.Errors} errors");
            return new AutoRunReport(job, trigger, started, sw.Elapsed, plan.Actions.Count, plan.Conflicts.Count,
                result, null, null, null);
    }

    /// <summary>An automatic run whose folders are in use by another job waits for it, then goes ahead.</summary>
    private static IDisposable WaitForFolders(AppPaths paths, JobDefinition job, JobLogger log, CancellationToken ct)
    {
        string told = "";
        try
        {
            while (true)
            {
                if (FolderGuard.TryClaim(paths, job, out var inUse) is { } claim) return claim;
                string waiting = $"Waiting: '{inUse!.Owner}' is using {inUse.Folder}";
                if (waiting != told) log.Info(told = waiting);
                LiveRuns.Waiting(paths, job.Id, waiting);
                if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2))) ct.ThrowIfCancellationRequested();
            }
        }
        finally { if (told.Length > 0) LiveRuns.Clear(paths, job.Id); }
    }

    private static void After(SyncEngine engine, AutoRunReport r, JobLogger log)
    {
        if (!r.Job.Hooks.HasAny) return;
        var res = r.Result;
        RunHooks.RunAfter(engine.Paths, new RunSummary(r.Job, r.Summary, r.HasProblem, res?.Changes ?? 0, res?.Copied ?? 0,
            res?.Deleted ?? 0, res?.Errors ?? 0, r.Conflicts, log.FilePath, r.Started, DateTime.Now), log);
    }
}
