using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;
using SyncSamurai.Receiver;

using SyncSamurai.Protocol;

namespace SyncSamurai.App.ViewModels;

/// <summary>Analyze and sync, decisions about single files, and the compare list.</summary>
public sealed partial class MainViewModel
{
    // ---------------- analyze / sync ----------------

    private async Task<bool> AnalyzeAsync(JobItemViewModel job, bool partOfSync = false, ContentCheck check = ContentCheck.AsJobSays)
    {
        if (!partOfSync && !BeginRun(job, "Analyzing")) return false;
        job.State = JobState.Busy;
        job.Activity = JobActivity.Analyzing;
        MarkUsed(job);
        job.StatusText = "Analyzing…";
        Log($"Analyze started: {job.Job}");
        try
        {
            var ct = _cts!.Token;
            var (analysis, rows) = await Task.Run(() =>
            {
                var a = _engine.Analyze(job.Job, ct, check);
                return (a, RowViewModel.Build(a));
            }, ct);

            job.SetAnalysis(analysis, rows);
            var p = analysis.Plan;
            foreach (var e in analysis.Left.Errors.Concat(analysis.Right.Errors).Take(50)) Log("WARN " + e);
            foreach (var f in analysis.NotCompared.Take(50)) Log($"WARN could not read '{f}' to compare its contents");
            if (analysis.StateWasReset) Log("Job folders changed since last run: treating this as a first sync (nothing will be deleted).");

            job.StatusText = p.Actions.Count == 0 && p.Conflicts.Count == 0
                ? "In sync"
                : Plural(p.Actions.Count, "change") + ", " + Plural(p.Conflicts.Count, "conflict");
            job.State = p.SafetyBlock is not null || p.Conflicts.Count > 0 ? JobState.Warning
                : p.Actions.Count == 0 ? JobState.Ok : JobState.Idle;
            Log($"Analyze done in {analysis.Elapsed.TotalSeconds:N1}s: {Describe(p)}");
            if (p.SafetyBlock is not null) Log("SAFETY STOP: " + p.SafetyBlock);
            if (Selected == job) { Filter = p.Actions.Count + p.Conflicts.Count > 0 ? RowFilter.Changes : RowFilter.All; ApplyFilter(); }
            RefreshSides();
            return true;
        }
        catch (OperationCanceledException)
        {
            job.StatusText = "Analyze stopped";
            job.State = JobState.Idle;
            Log("Analyze stopped.");
            return false;
        }
        catch (SideUnavailableException ex)
        {
            job.StatusText = "Not connected: " + ex.Side;
            job.State = JobState.Error;
            Log("NOT CONNECTED: " + ex.Message + ". Nothing was changed.");
            return false;
        }
        catch (Exception ex)
        {
            job.StatusText = "Error: " + ex.Message;
            job.State = JobState.Error;
            PlayResult(true);
            Log("ERROR " + ex.Message);
            return false;
        }
        finally
        {
            if (!partOfSync) EndRun();
        }
    }

    private async Task SyncAsync(JobItemViewModel job, IDisposable claim)
    {
        if (job.Job.IsMultiTarget) { await SyncTargetsAsync(job, claim); return; }
        if (!BeginRun(job, "Syncing", claim)) return;
        bool finished = false; // ran to the end (not stopped): "shut down the PC when done" applies
        FolderInUse? busy = null;
        try
        {
            if (!job.AnalysisIsFresh && !await AnalyzeAsync(job, partOfSync: true)) return;

            var analysis = job.Analysis!;
            var plan = analysis.Plan;
            if (plan.Actions.Count == 0 && !plan.HasWork)
            {
                Log("Everything is already in sync.");
                finished = true;
                job.StatusText = plan.Conflicts.Count > 0 ? $"{plan.Conflicts.Count} conflicts need a decision" : "In sync";
                return;
            }

            if (!PastSafetyStop(analysis, "SAFETY STOP", out bool force))
            {
                Log("Sync cancelled at the safety stop: " + plan.SafetyBlock);
                return;
            }

            finished = await CopyAsync(job, analysis, force);
        }
        catch (OperationCanceledException)
        {
            Log("Sync stopped.");
            job.StatusText = "Stopped";
            job.State = JobState.Warning;
        }
        catch (FolderBusyException ex)
        {
            Log("Not run. " + ex.Message);
            job.StatusText = $"Not run: '{ex.InUse.Owner}' is using a folder";
            job.State = JobState.Warning;
            busy = ex.InUse;
        }
        catch (Exception ex)
        {
            Log("ERROR " + ex.Message);
            job.StatusText = "Error: " + ex.Message;
            job.State = JobState.Error;
            PlayResult(true);
        }
        finally
        {
            EndRun();
        }
        if (busy is not null) HandleConflict(job, busy);
        if (finished) MaybeShutDown(job.Job);
    }

    /// <summary>Copies an analyzed plan and shows how it went. Returns false if it was stopped.</summary>
    private async Task<bool> CopyAsync(JobItemViewModel job, AnalysisResult analysis, bool force)
    {
        var plan = analysis.Plan;
        job.State = JobState.Busy;
        job.Activity = JobActivity.Syncing;
        MarkUsed(job);
        job.StatusText = "Syncing…";
        RunTitle = $"Syncing {job.Name}";
        _runClock.Restart();

        using var log = _engine.CreateRunLog(job.Job, line => _logQueue.Enqueue(line));
        var hooks = RunHooksForScreen();
        StartSpaceTracking(plan);
        var progress = new LatestProgress(p => _lastProgress = p);
        var ct = _cts!.Token;
        var result = await Task.Run(() => _engine.Sync(analysis, force, log, progress, ct, hooks));
        job.AnalysisIsFresh = false;
        Pump();

        string summary = $"{result.Copied:N0} copied ({Fmt.Bytes(result.BytesCopied)}), {result.Moved:N0} renamed, " +
                         $"{result.Deleted:N0} deleted, {result.Skipped:N0} skipped, {result.Errors:N0} errors";
        Log((result.Cancelled ? "Sync STOPPED: " : "Sync done: ") + summary + $" in {Fmt.Duration(result.Elapsed)}");
        job.StatusText = result.Cancelled ? "Stopped" : $"Synced {DateTime.Now:HH:mm}: {result.Copied + result.Moved + result.Deleted:N0} changes";
        job.State = result.Errors > 0 ? JobState.Error
            : result.Cancelled || result.Skipped > 0 || plan.Conflicts.Count > 0 ? JobState.Warning
            : JobState.Ok;
        if (plan.Conflicts.Count > 0) Log($"{plan.Conflicts.Count} conflicts were left alone: open the Conflicts filter to choose a side.");
        RecountAndRefilter();
        RefreshSides();
        if (!result.Cancelled) PlayResult(result.Errors > 0);
        return !result.Cancelled;
    }

    /// <summary>How a run by hand reports to the window.</summary>
    private ExecutionHooks RunHooksForScreen() => new()
    {
        PauseGate = _pauseGate,
        ActionCompleted = (a, o, m) => _outcomeQueue.Enqueue((a, o, m)),
        FileProgress = (a, done) => _copying[a] = done,
    };

    private void StartByHand(string what)
    {
        if (Selected is not { } job || !SettlePending(job, what)) return;
        if (what == "analyze")
        {
            // Analyze changes nothing, but the screen shows one run at a time. It must never start a sync instead.
            if (IsBusy)
            {
                ThemedBox.Show($"'{_runningJob?.Name}' is on screen. Analyze '{job.Name}' when it has finished, " +
                               "or press Sync to run it now if their folders don't clash.",
                    "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _ = job.Job.IsMultiTarget ? AnalyzeTargetsAsync(job) : AnalyzeAsync(job);
            return;
        }
        StartSyncByHand(job, analyzeFirst: what == "analyze and sync");
    }

    /// <param name="claim">The job's folders, already claimed for a run that writes; released when the run ends.</param>
    private bool BeginRun(JobItemViewModel job, string title, IDisposable? claim = null)
    {
        if (!_scheduler.TryClaim(job.Job.Id))
        {
            claim?.Dispose();
            ThemedBox.Show($"'{job.Name}' is running automatically right now. Try again when it has finished.",
                "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (claim is not null)
        {
            _runClaim = claim;
            PendingRuns.Remove(_paths, job.Job.Id); // it is running now
        }
        job.Queued = false;
        _claimedJobId = job.Job.Id;
        _runningJob = job;
        _cts = new CancellationTokenSource();
        _pauseGate.Set();
        IsPaused = false;
        _lastProgress = null;
        ResetCopyProgress();
        Percent = 0;
        ProgressText = "";
        SpeedText = "";
        RunTitle = $"{title} {job.Name}";
        _runClock.Restart();
        IsBusy = true;
        IsLogOpen = true;
        Raise(nameof(TrayText));
        return true;
    }

    private void EndRun()
    {
        if (_claimedJobId is { } id) _scheduler.Release(id);
        _claimedJobId = null;
        _runClaim?.Dispose();
        _runClaim = null;
        _runClock.Stop();
        Pump();
        ResetCopyProgress();   // files cut off by Stop keep no half-finished percentage
        IsBusy = false;
        IsPaused = false;
        _pauseGate.Set();
        AfterRun();
        RunTitle = "";
        StatusBar = "Ready";
        _cts?.Dispose();
        _cts = null;
        Raise(nameof(TrayText));
    }

    private void TogglePause()
    {
        if (IsPaused) { _pauseGate.Set(); IsPaused = false; Log("Resumed."); }
        else { _pauseGate.Reset(); IsPaused = true; Log("Paused: files already being copied will finish first."); }
    }

    private void Stop()
    {
        // A job running in the background (beside the one on screen) is stopped through its stop file.
        if (Selected is { } other && other != _runningJob && RunsInBackground(other))
        {
            StopRequests.Ask(_paths, other.Job.Id);
            Log($"Stopping '{other.Name}'…");
            return;
        }
        _cts?.Cancel();
        _pauseGate.Set();
        Log("Stopping…");
    }

    /// <summary>Moves queued log lines and per-file outcomes onto the UI, and refreshes progress (5x a second).</summary>
    private void Pump()
    {
        int n = 0;
        while (n++ < 2000 && _logQueue.TryDequeue(out var line)) LogLines.Add(line);
        while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);

        bool any = false;
        while (_outcomeQueue.TryDequeue(out var o))
        {
            any = true;
            CopyFinished(o.Action);
            _runningJob?.FindRow(o.Action.RelPath)?.SetOutcome(o.Outcome, o.Message);
            if (o.Action.FromRelPath is { } from) _runningJob?.FindRow(from)?.SetOutcome(o.Outcome, o.Message);
        }
        if (any) RecountProblems();
        long inFlight = ShowFileProgress();
        UpdateSpaceText();
        if (IsBusy && _pumpCount % 10 == 0) ReadFreeSpace(); // every ~2 s
        if (++_pumpCount % 25 == 0) { RefreshAutoTexts(); RefreshRecords(); CheckConnections(); } // every ~5 s
        if (_pumpCount % 5 == 0) ShowLiveRuns();                        // every ~1 s
        UpdateSignals.SetBusy(IsAnythingRunning);      // lets Setup see a running job before an update

        if (!IsBusy) return;
        var t = _runClock.Elapsed;
        if (_lastProgress is { } p)
        {
            long bytes = Math.Min(p.BytesDone + inFlight, p.BytesTotal);
            Percent = p.BytesTotal > 0 ? bytes * 100.0 / p.BytesTotal : p.Total == 0 ? 100 : p.Done * 100.0 / p.Total;
            ProgressText = $"{Math.Floor(Percent):0}% · {p.Done:N0} of {p.Total:N0} items · {Fmt.Bytes(bytes)} of {Fmt.Bytes(p.BytesTotal)}";
            double secs = Math.Max(0.5, t.TotalSeconds);
            double rate = bytes / secs;
            string eta = rate > 0 && p.BytesTotal > bytes
                ? Fmt.Duration(TimeSpan.FromSeconds((p.BytesTotal - bytes) / rate))
                : "—";
            SpeedText = $"elapsed {Fmt.Duration(t)} · remaining {eta} · current {Fmt.Bytes(CurrentSpeed(t, bytes))}/s · average {Fmt.Bytes((long)rate)}/s";
            StatusBar = IsPaused ? "Paused" : p.Current is null ? "Working…" : $"Copying: {p.Current}";
        }
        else
        {
            SpeedText = $"elapsed {Fmt.Duration(t)}";
            StatusBar = IsPaused ? "Paused" : RunTitle + "…";
        }
    }

    // ---------------- per-file decisions ----------------

    private void Override(object? param, OverrideChoice choice)
    {
        if (Selected?.Analysis is not { } analysis || param is not IList items) return;
        var rows = items.OfType<RowViewModel>().ToList();
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            // A detected move spans two rows; refresh both.
            var related = analysis.Plan.Actions.FirstOrDefault(a =>
                a.RelPath.Equals(row.RelPath, StringComparison.OrdinalIgnoreCase)
                || (a.FromRelPath?.Equals(row.RelPath, StringComparison.OrdinalIgnoreCase) ?? false));
            if (related?.FromRelPath is { } from) { touched.Add(from); touched.Add(related.RelPath); }

            PlanEditor.Override(analysis.Plan, row.RelPath, choice, row.Left, row.Right);
            touched.Add(row.RelPath);
        }
        Selected.RefreshRows(touched);
        string what = choice switch
        {
            OverrideChoice.UseLeft => "use the Left version",
            OverrideChoice.UseRight => "use the Right version",
            _ => "skip this time",
        };
        Log($"{rows.Count} item(s) set to: {what}");
        RecountAndRefilter(keepList: true);
    }

    // ---------------- filtering ----------------

    private void ApplyFilter()
    {
        var job = Selected;
        if (job is null) { VisibleRows = new List<RowViewModel>(); RecountAndRefilter(keepList: true); return; }
        string q = _search.Trim();
        var list = job.Rows.Where(r => r.Matches(_filter)
                                       && (q.Length == 0 || r.RelPath.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        VisibleRows = Arrange(job, list);
        RecountAndRefilter(keepList: true);
    }

    private void RecountAndRefilter(bool keepList = false)
    {
        var rows = Selected?.Rows ?? new List<RowViewModel>();
        string C(RowFilter f) => rows.Count(r => r.Matches(f)).ToString("N0");
        CountAll = rows.Count.ToString("N0");
        CountChanges = C(RowFilter.Changes);
        CountToRight = C(RowFilter.ToRight);
        CountToLeft = C(RowFilter.ToLeft);
        CountDeletes = C(RowFilter.Deletes);
        CountConflicts = C(RowFilter.Conflicts);
        CountProblems = C(RowFilter.Problems);
        CountDone = C(RowFilter.Done);
        CountEqual = C(RowFilter.Equal);
        Raise(nameof(CountDone)); Raise(nameof(CountEqual));
        PlanSummary = Selected?.Analysis is { } a
            ? $"{Fmt.Bytes(a.Plan.BytesToCopy)} to copy" + (Selected.AnalysisIsFresh ? "" : " · results of last sync")
            : Selected is { ResultsUtc: { } when, Record: { } record }
                ? $"Results from {when.ToLocalTime():g} · {record.Summary}"
                : "Press Analyze to compare the two sides";
        foreach (var name in new[] { nameof(CountAll), nameof(CountChanges), nameof(CountToRight), nameof(CountToLeft),
                     nameof(CountDeletes), nameof(CountConflicts), nameof(CountProblems), nameof(PlanSummary) })
            Raise(name);
        if (!keepList) ApplyFilter();
    }

    private void RecountProblems()
    {
        var rows = Selected?.Rows;
        if (rows is null) return;
        CountProblems = rows.Count(r => r.HasProblem).ToString("N0");
        Raise(nameof(CountProblems));
    }
}
