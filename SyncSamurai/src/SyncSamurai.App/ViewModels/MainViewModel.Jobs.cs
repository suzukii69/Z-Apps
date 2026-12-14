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

/// <summary>Making, changing, removing, importing and exporting jobs.</summary>
public sealed partial class MainViewModel
{
    // ---------------- job management ----------------

    private void NewJob()
    {
        var job = new JobDefinition { Name = UniqueName("New Job"), Filters = Settings.DefaultFilters.Clone() };
        var wizard = NewJobWindow.Ask(job, Jobs.Select(j => j.Name), _paths, out string? template);
        if (wizard == NewJobWindow.Result.Cancel) return;
        if (template is not null)
        {
            var picked = job;
            job = FromTemplate(template, picked);
            // What the window showed for the targets and the storage limit wins over the template.
            (job.ExtraTargets, job.FillInOrder, job.MaxFillPercent) = (picked.ExtraTargets, picked.FillInOrder, picked.MaxFillPercent);
        }
        if (wizard == NewJobWindow.Result.MoreOptions && !JobEditorWindow.Edit(job, Jobs.Select(j => j.Name), isNew: true)) return;
        _store.Save(job);
        var vm = new JobItemViewModel(job);
        Jobs.Add(vm);
        Raise(nameof(HasJobs));
        UpdateSnapshot();
        RefreshAutoTexts();
        Log($"Created job '{job.Name}'.");
        ShowJob(vm);
        _ = WarnIfOverStorageAsync(job);
    }

    /// <summary>The template's options, plus whatever was left out when the folders were picked.</summary>
    private JobDefinition FromTemplate(string template, JobDefinition chosen)
    {
        var job = JobTemplates.Apply(_paths, template, chosen);
        job.Filters.Exclude.AddRange(chosen.Filters.Exclude.Except(Settings.DefaultFilters.Exclude).Except(job.Filters.Exclude).ToList());
        job.Filters.Include.AddRange(chosen.Filters.Include.Except(Settings.DefaultFilters.Include).Except(job.Filters.Include).ToList());
        return job;
    }

    private bool GuardAutoRunning(JobItemViewModel vm)
    {
        if (!_scheduler.IsActive(vm.Job.Id)) return false;
        ThemedBox.Show($"'{vm.Name}' is running automatically right now. Try again when it has finished.",
            "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    /// <summary>Opens a folder of a job in Explorer (right-click menu). Label paths are resolved first.</summary>
    public void OpenJobFolder(JobItemViewModel vm, bool left)
    {
        string path = left ? vm.Job.LeftPath : vm.Job.RightPath;
        string real = VolumePath.TryResolve(path) ?? path;
        if (!FolderThere.Now(path))
        {
            ThemedBox.Show($"That folder can't be reached right now:\n{path}", "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{real}\"") { UseShellExecute = true });
    }

    /// <summary>
    /// "Change folder" on the main screen (and in the right-click menu): pick a new Left or Right folder for an existing job,
    /// by browsing or by typing/pasting a path (\\NAS\Share\Folder, [LABEL]:\Folder). Held until Apply Changes, with the usual checks.
    /// </summary>
    public void ChangeFolder(JobItemViewModel vm, bool left)
    {
        string side = left ? "Left" : "Right";
        string current = left ? vm.Shown.LeftPath : vm.Shown.RightPath;
        string other = left ? vm.Shown.RightPath : vm.Shown.LeftPath;
        string? real = string.IsNullOrWhiteSpace(current) ? null : VolumePath.TryResolve(current);
        string start = real is not null && FolderThere.Now(current) ? real : current;
        var shown = vm.Shown;
        var targets = !left && shown.Direction == SyncDirection.LeftToRight && !shown.MoveMode && !shown.Vault.Enabled
            ? new TargetPicks(shown.LeftPath, shown.ExtraTargets, first: 2) : null;
        var choice = FolderBrowserWindow.Choose(Application.Current.MainWindow, $"{side} folder for '{vm.Name}'", start,
            shown.Filters.Exclude, shown.Filters.ExcludeHidden, targets);
        if (choice is null) return;
        var more = choice.MoreTargets ?? Array.Empty<string>();

        string typed = JobRules.CleanPath(choice.Path);
        string chosen = typed.Equals(JobRules.CleanPath(start), StringComparison.OrdinalIgnoreCase) ? current : KeepLabelStyle(current, typed);
        bool newPath = !chosen.Equals(current, StringComparison.OrdinalIgnoreCase);
        if (newPath) chosen = PortableOffer.Ask(Application.Current.MainWindow, chosen);
        bool newTicks = !FolderRules.Excluded(vm.Shown.Filters.Exclude).SetEquals(choice.Excluded);
        bool newHidden = choice.SkipHidden != vm.Shown.Filters.ExcludeHidden;
        if (!newPath && !newTicks && !newHidden && more.Count == 0) return;

        if (newPath)
        {
            if (JobRules.CheckFolders(left ? chosen : other, left ? other : chosen) is { } problem)
            {
                ThemedBox.Show(problem, $"Change {side} folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!FolderThere.Now(chosen) &&
                ThemedBox.Show($"That folder can't be reached right now:\n{chosen}\n\n" +
                               "That's fine if it's a drive that isn't plugged in or a NAS that's offline: SyncSamurai Pro will wait until " +
                               "it's available. Use it anyway?", $"Change {side} folder", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes)
                return;
        }

        var changes = new List<string>();
        if (newPath) changes.Add($"{side} folder: {(left ? vm.Job.LeftPath : vm.Job.RightPath)} → {chosen}");
        if (newTicks)
        {
            int n = choice.Excluded.Count;
            changes.Add("Folders: " + (n == 0 ? "all folders included" : n == 1 ? "1 folder left out" : $"{n} folders left out"));
        }
        if (newHidden) changes.Add(choice.SkipHidden ? "Hidden items left out" : "Hidden items included");
        if (more.Count > 0) changes.Add("Further targets: " + string.Join(", ", more));
        if (ChangeJob(vm, string.Join("; ", changes), j =>
            {
                if (newPath) { if (left) j.LeftPath = chosen; else j.RightPath = chosen; }
                if (newTicks) j.Filters.Exclude = FolderRules.Merge(j.Filters.Exclude, choice.Excluded);
                j.Filters.ExcludeHidden = choice.SkipHidden;
                if (more.Count > 0) { if (j.ExtraTargets.Count == 0) j.FillInOrder = true; j.ExtraTargets.AddRange(more); }
            }))
            ShowJob(vm);
    }

    /// <summary>If the job found its drive by volume label ([LABEL]:\...), a folder picked on a labelled drive keeps that
    /// style, so the job still works when Windows gives the drive another letter.</summary>
    private static string KeepLabelStyle(string current, string picked)
    {
        if (!VolumePath.IsLabelPath(current, out _)) return picked;
        try
        {
            string root = Path.GetPathRoot(picked) ?? "";
            if (root.Length != 3) return picked; // not a drive letter (e.g. a network share)
            string label = VolumePath.LabelOf(new DriveInfo(root)) ?? "";
            string labelled = $"[{label}]:\\" + picked[root.Length..];
            return label.Length > 0 && VolumePath.IsLabelPath(labelled, out _) ? labelled : picked;
        }
        catch { return picked; }
    }

    /// <summary>
    /// Changes one option of a job from its right-click menu or "Change folder", with the same checks as Job Options.
    /// The change is held as a draft (shown on screen, marked in the job list) until "Apply Changes" saves it.
    /// Returns false (and says why) if the change isn't allowed.
    /// </summary>
    public bool ChangeJob(JobItemViewModel vm, string what, Action<JobDefinition> change)
    {
        var copy = Clone(vm.Shown);
        change(copy);
        if (copy.Direction == SyncDirection.TwoWay && (copy.MoveMode || copy.IgnoreDestinationChanges || copy.Vault.Enabled))
        {
            ThemedBox.Show("Moving files, leaving backup changes alone, compressing and encrypting only work for Backup jobs. " +
                            "Turn those off in Job Options first.", "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        string key = what.Contains(": ") ? what[..what.IndexOf(": ", StringComparison.Ordinal)] : what;
        if (JsonSerializer.Serialize(copy, JobStore.Json) == JsonSerializer.Serialize(vm.Job, JobStore.Json))
        {
            // Changed back to how it's saved: nothing left to apply.
            vm.ClearPending();
            Log($"'{vm.Name}': {what}. That matches the saved job, so there's nothing to apply.");
        }
        else
        {
            vm.SetPending(copy, what, key);
            Log($"'{vm.Name}': {what}. Not applied yet: press Apply Changes to save it.");
        }
        if (Selected == vm) RefreshSides();
        return true;
    }

    /// <summary>Saves a job's unapplied changes. Returns false if they couldn't be saved right now.</summary>
    public bool ApplyChanges(JobItemViewModel vm)
    {
        if (vm.Pending is not { } draft) return true;
        if (GuardAutoRunning(vm)) return false;
        if (IsBusy && _claimedJobId == vm.Job.Id)
        {
            ThemedBox.Show($"'{vm.Name}' is busy right now. Apply the changes when it has finished.", "SyncSamurai Pro",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        int count = vm.PendingChanges.Count;
        _store.Save(draft);
        vm.Job = draft;
        vm.ClearPending();
        vm.AnalysisIsFresh = false;
        vm.StatusText = "Changed: analyze again";
        UpdateSnapshot();
        RefreshAutoTexts();
        if (Selected == vm) RefreshSides();
        Log($"'{vm.Name}': applied {Plural(count, "change")} and saved the job.");
        return true;
    }

    public void DiscardChanges(JobItemViewModel vm)
    {
        if (!vm.HasPendingChanges) return;
        int count = vm.PendingChanges.Count;
        vm.ClearPending();
        if (Selected == vm) RefreshSides();
        Log($"'{vm.Name}': discarded {Plural(count, "unapplied change")}.");
    }

    public bool AnyPendingChanges => Jobs.Any(j => j.HasPendingChanges);

    /// <summary>Saves every job's unapplied changes (used when leaving the app). False if one couldn't be saved.</summary>
    public bool ApplyAllChanges() => Jobs.Where(j => j.HasPendingChanges).ToList().All(ApplyChanges);

    /// <summary>
    /// Before Analyze, Sync or Job Options on a job with unapplied changes: apply them, go on without them, or cancel.
    /// Returns false to cancel.
    /// </summary>
    private bool SettlePending(JobItemViewModel vm, string action)
    {
        if (!vm.HasPendingChanges) return true;
        var answer = ThemedBox.Show(
            $"'{vm.Name}' has changes that haven't been applied:\n\n{vm.PendingSummary}\n\n" +
            $"Apply them before you {action}?\n\nYes: apply them first.\nNo: {action} with the saved settings (the changes stay waiting).\nCancel: do nothing.",
            "Apply Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        return answer switch
        {
            MessageBoxResult.Yes => ApplyChanges(vm),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    private void EditJob()
    {
        var vm = Selected!;
        if (GuardAutoRunning(vm)) return;
        // Job Options opens with any unapplied changes already in it; saving there applies them too.
        var copy = Clone(vm.Shown);
        string oldName = vm.Job.Name;
        if (!JobEditorWindow.Edit(copy, Jobs.Where(j => j != vm).Select(j => j.Name), isNew: false)) return;
        if (!oldName.Equals(copy.Name, StringComparison.Ordinal)) _store.Delete(oldName);
        _store.Save(copy);
        vm.Job = copy;
        vm.ClearPending();
        vm.AnalysisIsFresh = false;
        vm.StatusText = "Changed: analyze again";
        UpdateSnapshot();
        _ = WarnIfOverStorageAsync(copy);
        RefreshAutoTexts();
        RefreshSides();
        Log(oldName.Equals(copy.Name, StringComparison.Ordinal) ? $"Saved job '{copy.Name}'." : $"Renamed '{oldName}' to '{copy.Name}' and saved it.");
        ShowJob(vm);
    }

    /// <summary>Raised after a job is created, cloned or renamed, so the list can show it and jump to it.</summary>
    public event Action<JobItemViewModel>? JumpToJob;

    private void ShowJob(JobItemViewModel vm)
    {
        Selected = vm;
        JumpToJob?.Invoke(vm);
    }

    /// <summary>A problem with a job name (empty, already used, or not usable as a file name), or null if it's fine.</summary>
    private string? CheckJobName(string name, JobItemViewModel? except = null)
    {
        if (name.Length == 0) return "Please type a name for the job.";
        if (Jobs.Any(j => j != except && j.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return $"There's already a job called '{name}'. Please choose another name.";
        // Jobs are saved as files, so two names that become the same file name can't both be used.
        string file = JobStore.SafeFileName(name);
        if (Jobs.Any(j => j != except && JobStore.SafeFileName(j.Name).Equals(file, StringComparison.OrdinalIgnoreCase)))
            return $"'{name}' is too close to the name of another job. Please choose another name.";
        return null;
    }

    private void CloneJob()
    {
        var source = Selected!;
        string? name = TextPrompt.Ask(null, "Clone Job",
            $"The clone gets all the settings of '{source.Name}'. What should the new job be called?",
            UniqueName(source.Name + " (copy)"), "Clone", n => CheckJobName(n));
        if (name is null) return;
        var copy = Clone(source.Job);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = name;
        copy.CreatedUtc = null; // a clone is a new job: stamped as added now
        _store.Save(copy);
        var vm = new JobItemViewModel(copy);
        Jobs.Add(vm);
        Raise(nameof(HasJobs));
        UpdateSnapshot();
        RefreshAutoTexts();
        Log($"Cloned '{source.Name}' as '{name}'.");
        ShowJob(vm);
    }

    /// <summary>
    /// Rename (right-click menu or F2). Saved at once, like renaming a file: the job file is renamed, its settings,
    /// history and any unapplied changes stay as they are. Then the job is shown and scrolled into view.
    /// </summary>
    public void RenameJob(JobItemViewModel vm)
    {
        if (GuardAutoRunning(vm)) return;
        if (IsBusy && _claimedJobId == vm.Job.Id)
        {
            ThemedBox.Show($"'{vm.Name}' is busy right now. Rename it when it has finished.", "SyncSamurai Pro",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string oldName = vm.Job.Name;
        string? name = TextPrompt.Ask(null, "Rename Job", $"What should '{oldName}' be called?", oldName, "Rename",
            n => n.Trim().Equals(oldName, StringComparison.Ordinal) ? null : CheckJobName(n.Trim(), vm));
        if (name is null) return;
        name = name.Trim();
        if (name.Equals(oldName, StringComparison.Ordinal)) return;

        var copy = Clone(vm.Job);
        copy.Name = name;
        _store.Save(copy);
        if (!JobStore.SafeFileName(oldName).Equals(JobStore.SafeFileName(name), StringComparison.OrdinalIgnoreCase)) _store.Delete(oldName);
        vm.Job = copy;
        if (vm.Pending is { } draft) draft.Name = name; // unapplied changes keep waiting, under the new name
        UpdateSnapshot();
        RefreshAutoTexts();
        if (Selected == vm) RefreshSides();
        Log($"Renamed '{oldName}' to '{name}'.");
        ShowJob(vm);
    }

    private void DeleteJob()
    {
        // With jobs ticked in "select several" mode, the Delete button deletes those.
        if (TaggedCount > 0) { DeleteJobs(Jobs.Where(j => j.Tagged).ToList()); return; }
        DeleteJobs(new List<JobItemViewModel> { Selected! });
    }

    /// <summary>Deletes one or more jobs after a warning that offers to remove their logs and saved history as well.</summary>
    public async void DeleteJobs(IReadOnlyList<JobItemViewModel> items)
    {
        if (items.Count == 0) return;
        if (IsBusy)
        {
            ThemedBox.Show("A sync is running right now. Delete jobs when it has finished.", "SyncSamurai Pro",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var skipped = items.Where(v => _scheduler.IsActive(v.Job.Id)).ToList();
        if (skipped.Count > 0)
        {
            ThemedBox.Show("These jobs are running automatically right now, so they can't be deleted yet:\n\n" +
                string.Join("\n", skipped.Select(v => "•  " + v.Name)) + "\n\nTry again when they have finished.",
                "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Information);
            items = items.Except(skipped).ToList();
            if (items.Count == 0) return;
        }
        var choice = DeleteJobsWindow.Ask(items.Select(v => v.Job).ToList(), _paths);
        if (choice is null) return;

        int problems = 0;
        // Re-selecting after every removed job redraws the whole right side each time: pick the next one once, at the end.
        int at = Selected is null ? 0 : Math.Max(0, Jobs.IndexOf(Selected));
        bool reselect = Selected is null || items.Contains(Selected);
        if (reselect) Selected = null;
        foreach (var vm in items)
        {
            var job = vm.Job;
            _store.Delete(job.Name);
            try { JobCleanup.DeleteState(_paths, job); } catch { /* not important */ }
            if (choice.Logs) problems += JobCleanup.DeleteLogs(_paths, job);
            Settings.JobLastUsedUtc.Remove(job.Id);
            RunRecords.Delete(_paths, job.Id);
            Jobs.Remove(vm);
            Log($"Deleted job '{vm.Name}'" + (choice.Logs ? ", its logs" : "") + (choice.History ? " and its saved history" : "") + ".");
        }
        if (reselect) Selected = Jobs.Count == 0 ? null : Jobs[Math.Min(at, Jobs.Count - 1)];
        try { Settings.Save(_paths); } catch { /* not important */ }
        if (Jobs.Count == 0) SetTagMode(false);
        Raise(nameof(HasJobs));
        Raise(nameof(TaggedCount));
        Raise(nameof(TaggedText));
        UpdateSnapshot();
        // The saved history sits in the jobs' own folders, possibly on a slow or offline NAS: removed off the screen.
        if (choice.History) problems += await Task.Run(() => items.Sum(v => JobCleanup.DeleteHistory(v.Job)));
        if (problems > 0)
            ThemedBox.Show($"{problems} item(s) couldn't be deleted (a file may be in use). The jobs themselves were deleted.",
                "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Deletes only the logs and/or saved history of a job that is kept (from its Job Options).</summary>
    public async Task CleanJob(JobDefinition job, bool logs, bool history)
    {
        int problems = 0;
        if (logs) problems += JobCleanup.DeleteLogs(_paths, job);
        if (history) problems += await Task.Run(() => JobCleanup.DeleteHistory(job));
        Log($"Cleaned up '{job.Name}': " + (logs ? "logs " : "") + (history ? "saved history" : "") + (problems > 0 ? $" ({problems} could not be deleted)" : ""));
    }

    public AppPaths DataPaths => _paths;

    private void Export()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export jobs",
            FileName = $"SyncSamurai-jobs-{DateTime.Now:yyyy-MM-dd}.json",
            Filter = "SyncSamurai Pro jobs (*.json)|*.json",
        };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(Jobs.Select(j => j.Job).ToList(), JobStore.Json));
        Log($"Exported {Jobs.Count} job(s) to {dlg.FileName}");
    }

    private IDisposable? _runClaim;

    private void Import()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import jobs",
            Filter = "SyncSamurai Pro or GoodSync jobs (*.json;*.tix)|*.json;*.tix|SyncSamurai Pro jobs (*.json)|*.json|" +
                     "GoodSync job list (*.tix, from Tools > Export All Jobs)|*.tix|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        if (Path.GetExtension(dlg.FileName).Equals(".tix", StringComparison.OrdinalIgnoreCase) ||
            Views.GoodSyncImportWindow.LooksLikeGoodSync(dlg.FileName))
        {
            ImportGoodSync(dlg.FileName);
            return;
        }
        try
        {
            if (BackupSet.IsSetFile(Path.GetFileName(dlg.FileName))) { ImportBackupSet(dlg.FileName); return; }
            var text = File.ReadAllText(dlg.FileName).TrimStart();
            var imported = text.StartsWith('[')
                ? JsonSerializer.Deserialize<List<JobDefinition>>(text, JobStore.Json) ?? new()
                : new List<JobDefinition> { JsonSerializer.Deserialize<JobDefinition>(text, JobStore.Json)! };
            var ids = new HashSet<string>(Jobs.Select(j => j.Job.Id));
            foreach (var job in imported.Where(j => !string.IsNullOrWhiteSpace(j.Name)))
            {
                if (ids.Contains(job.Id)) job.Id = Guid.NewGuid().ToString("N");
                job.Name = UniqueName(job.Name);
                _store.Save(job);
                Jobs.Add(new JobItemViewModel(job));
            }
            Raise(nameof(HasJobs));
            UpdateSnapshot();
            RefreshAutoTexts();
            Selected ??= Jobs.FirstOrDefault();
            Log($"Imported {imported.Count} job(s) from {dlg.FileName}");
        }
        catch (Exception ex)
        {
            ThemedBox.Show("That file couldn't be imported:\n\n" + ex.Message, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportGoodSync(string file)
    {
        List<JobDefinition> saved;
        try { saved = Views.GoodSyncImportWindow.Run(Application.Current.MainWindow, file, _store); }
        catch (Exception ex)
        {
            ThemedBox.Show("That GoodSync file couldn't be read:\n\n" + ex.Message, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (saved.Count == 0) return;
        foreach (var job in saved)
        {
            var existing = Jobs.FirstOrDefault(j => j.Job.Id == job.Id);
            if (existing is not null) Jobs[Jobs.IndexOf(existing)] = new JobItemViewModel(job); // replaced
            else Jobs.Add(new JobItemViewModel(job));
        }
        Raise(nameof(HasJobs));
        UpdateSnapshot();
        RefreshAutoTexts();
        Selected ??= Jobs.FirstOrDefault();
        Log($"Imported {saved.Count} GoodSync job(s) from {file}");
    }
}
