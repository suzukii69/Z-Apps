using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.App.ViewModels;

/// <summary>What the job's right-click menu does beyond running, editing and deleting it: Clear, the logs kept on each
/// side, Groups and the Advanced submenu.</summary>
public sealed partial class MainViewModel
{
    private const string Title = "SyncSamurai Pro";

    /// <summary>The commands of this menu that can have a keyboard shortcut; they act on the selected job.</summary>
    private ICommand? JobMenuCommand(string id)
    {
        Action<JobItemViewModel>? act = id switch
        {
            "swap" => SwapSides,
            "checksums" => j => _ = AnalyzeByContent(j, ContentCheck.Checksums),
            "bodies" => j => _ = AnalyzeByContent(j, ContentCheck.Bytes),
            "changes" => j => _ = ShowChanges(j),
            "logsLeft" => j => OpenSideLogs(j, left: true),
            "logsRight" => j => OpenSideLogs(j, left: false),
            "clear" => ClearResults,
            _ => null,
        };
        return act is null ? null : new RelayCommand(() => act(Selected!), () => !IsBusy && Selected is not null);
    }

    public void ClearResults(JobItemViewModel vm)
    {
        if (vm == _runningJob && IsBusy) return;
        vm.ClearResults();
        if (Selected == vm) { Filter = RowFilter.All; ApplyFilter(); }
    }

    // ---------------- groups ----------------

    /// <summary>The groups the user has made: a group exists while it holds a job.</summary>
    public IReadOnlyList<string> UserGroups => Jobs.Select(j => j.Shown.Group).Where(g => !string.IsNullOrWhiteSpace(g))
        .Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase).ToList();

    public void SetGroup(JobItemViewModel vm, string group)
    {
        if (GuardAutoRunning(vm)) return;
        var copy = Clone(vm.Job);
        copy.Group = group;
        _store.Save(copy);
        vm.Job = copy;
        if (vm.Pending is { } draft) draft.Group = group;
        CollectionViewRefresh();
        Log(group.Length == 0 ? $"'{vm.Name}' is no longer in a group." : $"'{vm.Name}' moved to the group '{group}'.");
        ShowJob(vm);
    }

    public void NewGroup(JobItemViewModel vm)
    {
        string? name = TextPrompt.Ask(null, "New Group", $"Name of the new group for '{vm.Name}':", "", "Create", n =>
        {
            n = n.Trim();
            if (n.Length == 0) return "Please type a name for the group.";
            if (n.Contains('|')) return "A group name cannot contain the | character.";
            return n is "All Jobs" or "Backup Jobs" or "Sync Jobs" ? $"'{n}' is already used by the job list." : null;
        });
        if (name is not null) SetGroup(vm, name.Trim());
    }

    private void CollectionViewRefresh()
    {
        System.Windows.Data.CollectionViewSource.GetDefaultView(Jobs).Refresh();
        OverviewJobs?.Refresh();
    }

    // ---------------- logs on each side ----------------

    public void OpenSideLogs(JobItemViewModel vm, bool left)
    {
        string root = left ? vm.Job.LeftPath : vm.Job.RightPath;
        string dir = Path.Combine(VolumePath.TryResolve(root) ?? root, PathFilter.DataFolderName, JobCleanup.LogsFolder);
        if (FolderThere.Now(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        else Tell($"There is no log in the {(left ? "Left" : "Right")} folder yet.\n\nA run that changes files leaves a copy of its " +
                  "log there. \"All run logs\" shows every log kept on this PC.");
    }

    // ---------------- Advanced ----------------

    public void SwapSides(JobItemViewModel vm)
    {
        if (!SettlePending(vm, "swap the sides") || !Free(vm)) return;
        var job = vm.Job;
        if (job.Vault.Enabled)
        {
            Tell("This job keeps an encrypted or compressed backup on one side, so its sides cannot be swapped.");
            return;
        }
        string result = job.Direction == SyncDirection.TwoWay ? ""
            : $"\n\nThis is a one-way backup, so \"{(job.Direction == SyncDirection.LeftToRight ? job.RightPath : job.LeftPath)}\" " +
              "becomes the source: files that differ in the other folder will be overwritten by the ones in it.";
        if (!Confirm($"Swap the sides of '{vm.Name}'?\n\nLeft becomes: {job.RightPath}\nRight becomes: {job.LeftPath}{result}\n\n" +
                     "The job's sync history is forgotten, so the next run deletes nothing." +
                     (job.Automation.Enabled ? " Its automatic runs are switched off until you turn them on again." : ""))) return;
        var copy = Clone(job);
        (copy.LeftPath, copy.RightPath) = (job.RightPath, job.LeftPath);
        copy.Automation.Enabled = false;
        JobCleanup.DeleteState(_paths, job);
        _store.Save(copy);
        vm.Job = copy;
        vm.ClearResults();
        UpdateSnapshot();
        RefreshAutoTexts();
        RefreshSides();
        ApplyFilter();
        Log($"Swapped the sides of '{vm.Name}'.");
    }

    public void SaveAsTemplate(JobItemViewModel vm)
    {
        if (!SettlePending(vm, "save it as a template")) return;
        string? name = TextPrompt.Ask(null, "Save as Template",
            $"New jobs can start with the options of '{vm.Name}' (not its folders or passwords). Name of the template:", vm.Name, "Save",
            n => n.Trim().Length == 0 ? "Please type a name for the template." : null);
        if (name is null) return;
        name = name.Trim();
        if (JobTemplates.Exists(_paths, name) && !Confirm($"There is already a template called '{name}'. Replace it?")) return;
        JobTemplates.Save(_paths, name, vm.Job);
        Log($"Saved the template '{name}'. Choose it under \"Start from\" in New Job.");
    }

    public async Task AnalyzeByContent(JobItemViewModel vm, ContentCheck check)
    {
        if (!SettlePending(vm, "analyze")) return;
        ShowJob(vm);
        Log(check == ContentCheck.Bytes ? "Comparing every file byte by byte. This reads both sides in full."
            : "Comparing the checksums of every file. This reads both sides in full.");
        await AnalyzeAsync(vm, check: check);
    }

    public async Task ShowChanges(JobItemViewModel vm)
    {
        if (!SettlePending(vm, "list its changes")) return;
        ShowJob(vm);
        if (!vm.AnalysisIsFresh && !await AnalyzeAsync(vm)) return;
        if (vm.Analysis is { } analysis) ChangesWindow.Show(vm.Name, analysis.Plan);
    }

    public void DeleteStateFiles(JobItemViewModel vm)
    {
        if (!Free(vm)) return;
        if (!Confirm($"Delete the state files of '{vm.Name}'?\n\nThe job forgets what was on each side after its last run. " +
                     "The next run is treated as a first one: nothing is deleted, and files you removed from one side since " +
                     "may be copied back to it. Your files are not touched now.")) return;
        JobCleanup.DeleteState(_paths, vm.Job);
        ClearResults(vm);
        Log($"Deleted the state files of '{vm.Name}'.");
    }

    public async Task DeleteHistoryFolders(JobItemViewModel vm)
    {
        if (!Free(vm)) return;
        var job = vm.Job;
        using var claim = await ClaimForCleanup(job);
        if (claim is null) return;
        var (dirs, files, bytes) = await Task.Run(() => Measured(JobCleanup.HistoryDirsOf(job)));
        if (dirs == 0) { Tell("There are no Recycle or History folders in this job's folders."); return; }
        if (!Confirm($"Permanently delete the recycled files and saved versions of '{vm.Name}'?\n\n{Plural(files, "file")}, " +
                     $"{Core.Execution.Sizes.Bytes(bytes)}. This cannot be undone. Your current files are not touched.")) return;
        int problems = await Task.Run(() => JobCleanup.DeleteHistory(job));
        Report(vm, "Deleted the Recycle and History folders", problems);
    }

    public async Task DeleteDataFolders(JobItemViewModel vm)
    {
        if (!Free(vm)) return;
        var job = vm.Job;
        using var claim = await ClaimForCleanup(job);
        if (claim is null) return;
        var (dirs, files, bytes, vault) = await Task.Run(() =>
        {
            var m = Measured(JobCleanup.DataDirsOf(job));
            return (m.Dirs, m.Files, m.Bytes, JobCleanup.HoldsVaultKey(job));
        });
        if (dirs == 0) { Tell("There are no _ssync folders in this job's folders."); return; }
        if (vault) { Tell("A _ssync folder here holds the key of an encrypted backup. Deleting it would make that backup unreadable, so it is kept."); return; }
        if (!Confirm($"Permanently delete the _ssync folders of '{vm.Name}'?\n\n{Plural(files, "file")}, {Core.Execution.Sizes.Bytes(bytes)}: " +
                     "recycled files, saved versions and log copies, including those of any other job that uses the same folders. " +
                     "This cannot be undone. Your current files are not touched.")) return;
        int problems = await Task.Run(() => JobCleanup.DeleteDataFolders(job));
        Report(vm, "Deleted the _ssync folders", problems);
    }

    public async Task CleanupHistory(JobItemViewModel vm)
    {
        if (!Free(vm)) return;
        var job = vm.Job;
        using var claim = await ClaimForCleanup(job);
        if (claim is null) return;
        if (!(job.UseRecycle && job.RecycleKeepDays > 0) && !(job.UseHistory && job.HistoryKeepDays > 0))
        {
            Tell("This job sets no age limit for recycled files or saved versions, so there is nothing to clean up. " +
                 "The limits are in Options, under Recycled/History.");
            return;
        }
        if (!Confirm($"Permanently remove the recycled files and saved versions of '{vm.Name}' that are older than the job keeps them?")) return;
        var (removed, failed) = await Task.Run(() =>
        {
            int ok = 0, bad = 0;
            foreach (var root in JobCleanup.RootsOf(job))
            {
                try { JobCleanup.RemoveExpired(job, root, (_, _, _) => ok++, (_, _) => bad++); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { bad++; }
            }
            return (ok, bad);
        });
        Report(vm, removed == 0 ? "Nothing was old enough to remove" : $"Removed {Plural(removed, "old snapshot")}", failed);
    }

    // ---------------- helpers ----------------

    /// <summary>Null, with the reason shown, while another run is using one of the job's folders.</summary>
    private async Task<IDisposable?> ClaimForCleanup(JobDefinition job)
    {
        var (claim, inUse) = await ClaimOffScreen(job, cleanup: true);
        if (claim is null) Tell($"'{inUse!.Owner}' is using {inUse.Folder}. Try again when it has finished.");
        return claim;
    }

    /// <summary>False, with the reason shown, while this job is running here or automatically.</summary>
    private bool Free(JobItemViewModel vm)
    {
        if (GuardAutoRunning(vm)) return false;
        if (!IsBusy) return true;
        Tell("A job is running right now. Try again when it has finished.");
        return false;
    }

    private static (int Dirs, int Files, long Bytes) Measured(IReadOnlyList<string> dirs)
    {
        var (files, bytes) = JobCleanup.Measure(dirs);
        return (dirs.Count, files, bytes);
    }

    private void Report(JobItemViewModel vm, string done, int problems)
    {
        string text = $"{done} for '{vm.Name}'." + (problems == 0 ? "" : $" {Plural(problems, "folder")} could not be removed.");
        Log(text);
        Tell(text);
    }

    private static void Tell(string message) =>
        ThemedBox.Show(message, Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private static bool Confirm(string message) =>
        ThemedBox.Show(message, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
