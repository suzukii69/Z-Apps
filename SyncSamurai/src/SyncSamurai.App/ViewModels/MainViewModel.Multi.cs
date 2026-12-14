using System.IO;
using System.Windows;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Protocol;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.App.ViewModels;

/// <summary>Multi-target jobs run by hand, and setting up a restore from the file they leave in their targets.</summary>
public sealed partial class MainViewModel
{
    private static long NeedOf(SyncPlan plan) => plan.Actions.Where(a => a.Target == Side.Right).Sum(a => a.Bytes);

    /// <summary>Compares every target with the source and reports whether there is room for what goes on it.</summary>
    private async Task AnalyzeTargetsAsync(JobItemViewModel job)
    {
        if (!BeginRun(job, "Analyzing")) return;
        try
        {
            var ct = _cts!.Token;
            job.State = JobState.Busy;
            job.Activity = JobActivity.Analyzing;
            job.StatusText = "Analyzing…";
            MarkUsed(job);

            var parts = await PartsAsync(job, ct);
            var problems = new List<string>();
            var ready = await AnalyzeTargetsAsync(job, parts, problems, ct);
            if (ready.Count > 0) await ShowPlanAsync(job, ready[0].Analysis);
            var report = await ReportAsync(job, parts, ready);

            string text = TargetsPanel.Describe(report) + (problems.Count > 0 ? "\n\nNot checked:\n" + string.Join("\n", problems) : "");
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Log(line);
            bool good = report.AllFit && problems.Count == 0;
            int changes = ready.Sum(r => r.Analysis.Plan.Actions.Count);
            job.StatusText = !report.AllFit ? "Targets too small" : problems.Count > 0 ? "A target is not connected"
                : changes == 0 ? "In sync" : Plural(changes, "change") + $" on {parts.Count} targets";
            job.State = !good ? JobState.Warning : changes == 0 ? JobState.Ok : JobState.Idle;
            ThemedBox.Show(text + "\n\nThe list on screen shows the changes for the first target.", $"Space for '{job.Name}'",
                MessageBoxButton.OK, good ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            job.StatusText = "Analyze stopped";
            job.State = JobState.Idle;
            Log("Analyze stopped.");
        }
        catch (Exception ex)
        {
            Log("ERROR " + ex.Message);
            job.StatusText = "Error: " + ex.Message;
            job.State = JobState.Error;
        }
        finally { EndRun(); }
    }

    /// <summary>The job as one job per target. Filling in order first looks through everything to place each file.</summary>
    private Task<IReadOnlyList<JobDefinition>> PartsAsync(JobItemViewModel job, CancellationToken ct)
    {
        if (job.Job.FillInOrder) RunTitle = $"Analyzing {job.Name} — sharing the files out between the targets";
        return Task.Run(() => MultiTarget.Parts(job.Job, _engine.Paths, ct), ct);
    }

    /// <summary>Room on the targets that could be compared, plus what no target can take.</summary>
    private static Task<SpaceReport> ReportAsync(JobItemViewModel job, IReadOnlyList<JobDefinition> parts,
        List<(int Index, JobDefinition Part, AnalysisResult Analysis)> ready)
    {
        var layout = parts[0].Layout;
        return Task.Run(() => new SpaceReport(ready.Select(r => MultiTarget.Space(r.Part.RightPath, NeedOf(r.Analysis.Plan))).ToList(),
            job.Job.MaxFillPercent)
        {
            FillInOrder = layout is not null, UnplacedFiles = layout?.UnplacedFiles ?? 0, UnplacedBytes = layout?.UnplacedBytes ?? 0,
        });
    }

    private async Task ShowPlanAsync(JobItemViewModel job, AnalysisResult analysis)
    {
        var rows = await Task.Run(() => RowViewModel.Build(analysis));
        job.SetAnalysis(analysis, rows);
        if (Selected == job) ApplyFilter();
    }

    /// <summary>Copies the source to each target in turn, with the usual progress bar, Pause and Stop.</summary>
    private async Task SyncTargetsAsync(JobItemViewModel job, IDisposable claim)
    {
        if (!BeginRun(job, "Syncing", claim)) return;
        bool finished = false;
        try
        {
            var ct = _cts!.Token;
            var problems = new List<string>();
            job.State = JobState.Busy;
            job.Activity = JobActivity.Analyzing;
            MarkUsed(job);

            var parts = await PartsAsync(job, ct);
            var ready = await AnalyzeTargetsAsync(job, parts, problems, ct);
            if (!CopyWhatFits(job, parts, problems) || !await DropTargetsWithoutRoomAsync(job, parts, ready, problems)) return;

            var total = new CopyTotals();
            foreach (var (i, part, analysis) in ready)
            {
                ct.ThrowIfCancellationRequested();
                if (!PastSafetyStop(analysis, $"SAFETY STOP for target {i + 1} ({part.RightPath})", out bool force))
                {
                    problems.Add($"Target {i + 1}: stopped by the safety check");
                    continue;
                }
                await SyncOneTargetAsync(job, i, parts.Count, part, analysis, force, total, problems, ct);
                try { BackupSets.Write(job.Job, i); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"Couldn't write the backup set file to target {i + 1}: {ex.Message}"); }
            }

            job.AnalysisIsFresh = false;
            string summary = $"{total.Copied:N0} copied ({Fmt.Bytes(total.Bytes)}) to {ready.Count} of {parts.Count} targets";
            Log("Multi-target sync done: " + summary + (problems.Count > 0 ? ". " + string.Join("; ", problems) : ""));
            job.StatusText = problems.Count > 0 ? $"Finished with problems: {problems.Count}" : $"Synced {DateTime.Now:HH:mm}: {summary}";
            job.State = total.Errors > 0 ? JobState.Error : problems.Count > 0 ? JobState.Warning : JobState.Ok;
            RefreshSides();
            PlayResult(problems.Count > 0);
            finished = true;
        }
        catch (OperationCanceledException)
        {
            Log("Sync stopped.");
            job.StatusText = "Stopped";
            job.State = JobState.Warning;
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
            job.AnalysisIsFresh = false;
            EndRun();
        }
        if (finished) MaybeShutDown(job.Job);
    }

    private sealed class CopyTotals
    {
        public int Copied, Errors;
        public long Bytes;
        public void Add(SyncResult r) => (Copied, Errors, Bytes) = (Copied + r.Copied, Errors + r.Errors, Bytes + r.BytesCopied);
    }

    /// <summary>Compares every target first, so a shortage of space is known before anything is copied.</summary>
    private async Task<List<(int Index, JobDefinition Part, AnalysisResult Analysis)>> AnalyzeTargetsAsync(
        JobItemViewModel job, IReadOnlyList<JobDefinition> parts, List<string> problems, CancellationToken ct)
    {
        var ready = new List<(int Index, JobDefinition Part, AnalysisResult Analysis)>();
            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                string where = $"Target {i + 1} ({part.RightPath})";
                RunTitle = $"Analyzing {job.Name} — target {i + 1} of {parts.Count}";
                try { ready.Add((i, part, await Task.Run(() => _engine.Analyze(part, ct), ct))); }
                catch (Exception ex) when (ex is SideUnavailableException or IOException or UnauthorizedAccessException)
                {
                    Log($"{where} skipped: {ex.Message}");
                    problems.Add($"{where}: {ex.Message}");
                }
            }
        return ready;
    }

    /// <summary>Fill in order, targets too small for the source: says so and asks before copying only part of it.</summary>
    private bool CopyWhatFits(JobItemViewModel job, IReadOnlyList<JobDefinition> parts, List<string> problems)
    {
        if (parts[0].Layout?.Shortfall(job.Job.MaxFillPercent) is not { } shortfall) return true;
        Log(shortfall);
        if (ThemedBox.Show(shortfall + "\n\nCopy what fits?", $"Not enough space for '{job.Name}'",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            problems.Add(shortfall);
            return true;
        }
        NotRun(job);
        return false;
    }

    private void NotRun(JobItemViewModel job)
    {
        Log("Sync cancelled: not enough space.");
        job.StatusText = "Not run: not enough space";
        job.State = JobState.Warning;
    }

    /// <summary>Asks about targets without room and leaves them out. Returns false if the run is cancelled.</summary>
    private async Task<bool> DropTargetsWithoutRoomAsync(
        JobItemViewModel job, IReadOnlyList<JobDefinition> parts,
        List<(int Index, JobDefinition Part, AnalysisResult Analysis)> ready, List<string> problems)
    {
            var report = await ReportAsync(job, parts, ready);
            // A shortfall in filling order has been asked about already.
            if (!(report with { UnplacedFiles = 0 }).AllFit)
            {
                Log(report.Summary());
                if (ThemedBox.Show(TargetsPanel.Describe(report) + "\n\nCopy to the targets that have room? A target without room is left out.",
                        $"Not enough space for '{job.Name}'", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    != MessageBoxResult.Yes)
                {
                    NotRun(job);
                    return false;
                }
                foreach (var full in report.Targets.Where(t => !t.Fits))
                {
                    problems.Add($"{full.Target}: not enough space");
                    ready.RemoveAll(r => r.Part.RightPath == full.Target);
                }
            }
        return true;
    }

    private async Task SyncOneTargetAsync(JobItemViewModel job, int i, int count, JobDefinition part, AnalysisResult analysis,
        bool force, CopyTotals total, List<string> problems, CancellationToken ct)
    {
        var plan = analysis.Plan;
        await ShowPlanAsync(job, analysis);
        job.Activity = JobActivity.Syncing;
        job.StatusText = $"Syncing target {i + 1} of {count}…";
        RunTitle = $"Syncing {job.Name} — target {i + 1} of {count}";
        _lastProgress = null;
        ResetCopyProgress();
        Percent = 0;
        _runClock.Restart();

        using var log = _engine.CreateRunLog(part, line => _logQueue.Enqueue(line));
        if (plan.HasWork)
        {
            StartSpaceTracking(plan);
            var progress = new LatestProgress(p => _lastProgress = p);
            var result = await Task.Run(() => _engine.Sync(analysis, force, log, progress, ct, RunHooksForScreen()));
            Pump();
            total.Add(result);
            if (result.Errors > 0 || result.ConnectionLost is not null) problems.Add($"Target {i + 1}: {result.Errors} errors");
            if (result.Cancelled) throw new OperationCanceledException();
        }
        else Log($"Target {i + 1}: nothing to copy.");
    }

    /// <summary>Import Jobs on a backup set file: makes jobs that copy the targets back to the source or a new folder.</summary>
    private void ImportBackupSet(string file)
    {
        var set = BackupSet.Read(file);
        var answer = ThemedBox.Show(
            $"This file was left by the multi-target job '{set.JobName}' on {set.WrittenUtc.ToLocalTime():g}.\n\n" +
            $"Source: {set.Source.Path}" + (set.Source.VolumeLabel.Length > 0 ? $"  (drive '{set.Source.VolumeLabel}')" : "") + "\n" +
            string.Join("\n", set.Targets.Select((t, i) => $"Target {i + 1}: {t.Path}")) +
            "\n\nSet up jobs to copy the files back?\n\nYes: back to the source folder above.\nNo: to another folder you choose.",
            "Restore from a backup set", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        string destination = set.Source.Path;
        if (answer == MessageBoxResult.No)
        {
            var choice = FolderBrowserWindow.Choose(Application.Current.MainWindow, "Restore to this folder", "", new List<string>(), false);
            if (choice is null) return;
            destination = JobRules.CleanPath(choice.Path);
        }
        else if (answer != MessageBoxResult.Yes) return;

        int made = 0;
        foreach (var job in set.RestoreJobs(destination))
        {
            if (JobRules.CheckFolders(job.LeftPath, job.RightPath) is { } problem) { Log($"'{job.Name}' not created: {problem}"); continue; }
            job.Name = UniqueName(job.Name);
            job.Group = "Restore";
            job.Filters = JsonCopy(Settings.DefaultFilters);
            _store.Save(job);
            var vm = new JobItemViewModel(job);
            Jobs.Add(vm);
            made++;
        }
        Raise(nameof(HasJobs));
        UpdateSnapshot();
        RefreshAutoTexts();
        Log($"Created {made} restore job(s). They delete nothing and run only when you start them; run one target at a time.");
    }

    private static FilterOptions JsonCopy(FilterOptions filters) =>
        System.Text.Json.JsonSerializer.Deserialize<FilterOptions>(System.Text.Json.JsonSerializer.Serialize(filters, JobStore.Json), JobStore.Json)!;
}
