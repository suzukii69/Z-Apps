using System.Windows;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;

namespace SyncSamurai.App.ViewModels;

/// <summary>Running a job by hand while others are running, and what happens when their folders clash.</summary>
public sealed partial class MainViewModel
{
    private bool RunsInBackground(JobItemViewModel? job) => job is not null && job != _runningJob && _scheduler.IsActive(job.Job.Id);

    /// <summary>False while this job is the one being run here, so its buttons stay gray only for itself.</summary>
    private bool CanStart() => Selected is not null && (!IsBusy || Selected != _runningJob);

    /// <summary>
    /// Claims the folders of a job off the screen thread: an offline NAS takes many seconds to answer, and the window
    /// would be frozen meanwhile.
    /// </summary>
    private Task<(IDisposable? Claim, FolderInUse? InUse)> ClaimOffScreen(JobDefinition job, bool cleanup = false) =>
        Task.Run(() =>
        {
            FolderInUse? inUse;
            IDisposable? claim = cleanup ? FolderGuard.TryClaimForCleanup(_paths, job, out inUse)
                                         : FolderGuard.TryClaim(_paths, job, out inUse);
            return (claim, inUse);
        });

    private bool _checkingFolders;

    /// <summary>
    /// Sync pressed: once the folders are free the run starts here. When something is in its way the user is told and asked
    /// what to do; when another job is on screen but the folders don't clash, this one is offered to run beside it.
    /// </summary>
    private async void StartSyncByHand(JobItemViewModel vm, bool analyzeFirst)
    {
        if (_checkingFolders) return; // pressed again while the first press is still looking
        _checkingFolders = true;
        const string checking = "Checking the folders";
        string before = vm.StatusText;
        vm.StatusText = checking;
        IDisposable? claim;
        FolderInUse? inUse;
        try { (claim, inUse) = await ClaimOffScreen(vm.Job); }
        finally
        {
            _checkingFolders = false;
            if (vm.StatusText == checking) vm.StatusText = before;
        }

        if (claim is null) { if (Jobs.Contains(vm)) HandleConflict(vm, inUse!); return; }
        if (!Jobs.Contains(vm)) { claim.Dispose(); return; } // deleted while we were looking
        if (IsBusy) { claim.Dispose(); OfferBesideRunning(vm); return; }
        if (analyzeFirst) vm.AnalysisIsFresh = false;
        await SyncAsync(vm, claim); // the run releases the claim
    }

    private void OfferBesideRunning(JobItemViewModel vm)
    {
        if (ThemedBox.Show($"'{_runningJob?.Name}' is running. Their folders don't overlap, so '{vm.Name}' can run at the same " +
                           "time, in the background with its own progress bar.\n\nStart it now?",
                "SyncSamurai Pro", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_scheduler.RunNow(vm.Job, "started by hand", atOnce: true)) Log($"'{vm.Name}' is running in the background.");
        else Log($"'{vm.Name}' is already running.");
    }

    private void HandleConflict(JobItemViewModel vm, FolderInUse inUse)
    {
        string? otherId = inUse.OwnerId.StartsWith("job:", StringComparison.Ordinal) ? inUse.OwnerId[4..] : null;
        var other = Jobs.FirstOrDefault(j => j.Job.Id == otherId);
        string role = Role(vm, inUse.Folder);
        Log($"'{vm.Name}' was not started: '{inUse.Owner}' is using {inUse.Folder}.");

        var (choice, when) = ConflictWindow.Ask(vm.Name, inUse.Owner, inUse.Folder, role, other is not null);
        switch (choice)
        {
            case ConflictWindow.Choice.WhenFree:
                AskFor(vm, DateTime.UtcNow, $"Waiting for '{inUse.Owner}' to finish");
                break;
            case ConflictWindow.Choice.Later:
                AskFor(vm, when.ToUniversalTime(), $"Scheduled for {when:g}");
                break;
            case ConflictWindow.Choice.StopOther when other is not null:
                if (IsBusy && _runningJob == other) { _cts?.Cancel(); _pauseGate.Set(); }
                else StopRequests.Ask(_paths, other.Job.Id);
                Log($"Stopping '{other.Name}' so that '{vm.Name}' can run.");
                AskFor(vm, DateTime.UtcNow, $"Starting when '{other.Name}' has stopped");
                break;
            default:
                Log($"'{vm.Name}' was not run.");
                vm.StatusText = "Not run: a folder was in use";
                break;
        }
    }

    /// <summary>"source folder" or "target folder", as the job that can't run sees the folder that is taken.</summary>
    private static string Role(JobItemViewModel vm, string folder)
    {
        string source = vm.Job.Direction == Core.Models.SyncDirection.RightToLeft ? vm.Job.RightPath : vm.Job.LeftPath;
        if (vm.Job.Direction == Core.Models.SyncDirection.TwoWay) return "folder";
        try
        {
            var a = FolderClaim.Normalize(VolumePath.TryResolve(source) ?? source);
            var b = FolderClaim.Normalize(folder);
            return Inside(a, b) || Inside(b, a) ? "source folder" : "target folder";
        }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or NotSupportedException) { return "folder"; }

        static bool Inside(string x, string y) => (x.TrimEnd('\\') + "\\").StartsWith(y.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private void AskFor(JobItemViewModel vm, DateTime notBeforeUtc, string status)
    {
        PendingRuns.Add(_paths, vm.Job.Id, notBeforeUtc);
        vm.StatusText = status;
        vm.Queued = true;
        Log($"'{vm.Name}': {status.ToLowerInvariant()[..1]}{status[1..]}. SyncSamurai Pro or its background service has to be running then.");
    }

    /// <summary>For the scheduler: runs asked for earlier that can start now. The service takes them when it is running.</summary>
    private IReadOnlyList<string> Requested(DateTime now)
    {
        if (ServiceActive) return Array.Empty<string>();
        return PendingRuns.Take(_paths, now.ToUniversalTime(), id =>
        {
            if (_jobSnapshot.FirstOrDefault(j => j.Id == id) is not { } job) return true; // deleted since: forget it
            if (_scheduler.IsActive(id)) return false;
            using var free = FolderGuard.TryClaim(_paths, job, out _);
            return free is not null;
        });
    }
}
