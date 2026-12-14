using System.IO;
using System.Windows;
using SyncSamurai.Core;
using SyncSamurai.App.Views;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Protocol;

namespace SyncSamurai.App.ViewModels;

/// <summary>Safety stops before a sync by hand, and the storage warning when a job is made or changed.</summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Deals with a safety stop. Returns false if the sync must not go ahead. <paramref name="force"/> is set when the
    /// user chose "sync anyway", which is never offered for the storage limit.
    /// </summary>
    private bool PastSafetyStop(AnalysisResult analysis, string heading, out bool force)
    {
        force = false;
        var plan = analysis.Plan;
        // The plan may have been edited, or the drive filled up, since Analyze.
        SyncEngine.ApplyStorageLimit(analysis.Job, plan, analysis.Left.Root, analysis.Right.Root);
        if (plan.SafetyBlock is null) return true;
        if (plan.StorageBlocked)
        {
            ThemedBox.Show($"{heading}\n\n{plan.SafetyBlock}\n\nNothing has been changed.", "SyncSamurai Pro",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        force = ThemedBox.Show($"{heading}\n\n{plan.SafetyBlock}\n\nNothing has been changed. Check both folders first.\n\nSync anyway?",
            "SyncSamurai Pro", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        return force;
    }

    /// <summary>Tells the job's maker when a target is expected to end up more than 85% full. Measures in the background.</summary>
    private async Task WarnIfOverStorageAsync(JobDefinition job)
    {
        SpaceReport report;
        try { report = await Task.Run(() => MultiTarget.ForJob(job, paths: _engine.Paths)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SideUnavailableException or ArgumentException)
        {
            Log($"'{job.Name}': the target's space couldn't be estimated now ({ex.Message}). It is checked at every run.");
            return;
        }
        if (report.UnplacedFiles > 0)
        {
            Log($"'{job.Name}': {report.Summary()}");
            if (Jobs.FirstOrDefault(v => v.Job == job) is { } shown)
            {
                shown.StatusText = "Targets too small";
                shown.State = JobState.Warning;
            }
            ThemedBox.Show($"NOT ENOUGH STORAGE for '{job.Name}'\n\n{TargetsPanel.Describe(report)}\n\n" +
                "The job is saved. If it runs like this, it copies what fits and reports the rest as not copied.",
                "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var full = report.Targets.Where(t => t.Fill > StorageLimit.Default || !t.Fits).ToList();
        if (full.Count == 0) return;

        double limit = StorageLimit.Percent(job.MaxFillPercent);
        string lines = string.Join("\n", full.Select(t => t.Fits
            ? $"•  {t.Target}: about {t.Fill:0.#}% full after this job"
            : $"•  {t.Target}: not enough free space for this job"));
        bool stops = full.Any(t => !t.Fits || !t.Within(limit));
        ThemedBox.Show(
            $"STORAGE WARNING for '{job.Name}'\n\n{lines}\n\n" +
            (stops ? $"That is over the job's limit of {limit:0.#}%, so the job will stop before copying. Free some space, " +
                     $"choose another target, or raise the limit in Job Options (at most {StorageLimit.Ceiling}%)."
                   : $"The job's limit is {limit:0.#}%, so it will still run.") +
            $"\n\nDrives more than {StorageLimit.Default}% full get slower, and a run can fail part way when they fill up.",
            "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
