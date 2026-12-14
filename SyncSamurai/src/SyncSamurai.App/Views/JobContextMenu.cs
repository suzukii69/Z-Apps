using System.Windows.Controls;
using SyncSamurai.App.ViewModels;

namespace SyncSamurai.App.Views;

/// <summary>
/// The right-click menu of a job in the job list, laid out like GoodSync's: run it, its options and logs, its group,
/// New/Delete/Rename/Clone and an Advanced submenu. Every job setting lives in Job Options, so none is repeated here.
/// </summary>
public static class JobContextMenu
{
    public static void Fill(ContextMenu menu, MainViewModel main, JobItemViewModel vm)
    {
        menu.Items.Clear();

        MenuItem Add(ItemsControl parent, string header, Action act, bool enabled = true, string? key = null, bool? check = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            if (!string.IsNullOrEmpty(key)) mi.InputGestureText = main.KeyText(key);
            if (check is bool c) mi.IsChecked = c;
            mi.Click += (_, e) => { e.Handled = true; act(); };
            parent.Items.Add(mi);
            return mi;
        }
        void Sep(ItemsControl parent) => parent.Items.Add(new Separator());
        MenuItem Submenu(string header)
        {
            var mi = new MenuItem { Header = header };
            menu.Items.Add(mi);
            return mi;
        }

        bool idle = !main.IsBusy;
        if (vm.HasPendingChanges)
        {
            Add(menu, "Apply Changes", () => main.ApplyChanges(vm));
            Add(menu, "Discard unapplied changes", () => main.DiscardChanges(vm));
            Sep(menu);
        }
        Add(menu, "Analyze", () => main.AnalyzeCommand.Execute(null), idle, "analyze");
        Add(menu, "Synchronize", () => main.SyncCommand.Execute(null), idle, "sync");
        Add(menu, "Analyze and Sync", () => main.AnalyzeAndSyncCommand.Execute(null), idle, "analyzeSync");
        Add(menu, "Clear", () => main.ClearResults(vm), idle && vm.Rows.Count > 0, "clear");
        Add(menu, "Pause", () => main.PauseCommand.Execute(null), main.PauseCommand.CanExecute(null), "pause");
        Sep(menu);
        Add(menu, "Options…", () => main.EditJobCommand.Execute(null), idle, "options");
        Add(menu, "Logs on Left Side", () => main.OpenSideLogs(vm, left: true), key: "logsLeft");
        Add(menu, "Logs on Right Side", () => main.OpenSideLogs(vm, left: false), key: "logsRight");
        Add(menu, "All run logs", () => main.OpenLogsCommand.Execute(null), key: "logs");
        Add(menu, "Open Left folder", () => main.OpenJobFolder(vm, left: true));
        Add(menu, "Open Right folder", () => main.OpenJobFolder(vm, left: false));
        Sep(menu);

        var groups = Submenu("Groups");
        Add(groups, "(In Group)", () => { }, enabled: false);
        Sep(groups);
        string current = vm.Shown.Group;
        foreach (var name in main.UserGroups)
        {
            bool inIt = name.Equals(current, StringComparison.CurrentCultureIgnoreCase);
            Add(groups, name.Replace("_", "__"), () => main.SetGroup(vm, inIt ? "" : name), check: inIt);
        }
        if (main.UserGroups.Count == 0) Add(groups, "(No groups, click New Group to create one)", () => { }, enabled: false);
        Sep(groups);
        Add(groups, "New Group…", () => main.NewGroup(vm));
        Sep(menu);

        Add(menu, "New", () => main.NewJobCommand.Execute(null), idle, "new");
        Add(menu, "Delete", () => main.DeleteJobCommand.Execute(null), idle, "delete");
        Add(menu, "Rename", () => main.RenameJob(vm), idle, "rename");
        Add(menu, "Clone", () => main.CloneJobCommand.Execute(null), idle, "clone");
        Sep(menu);

        var advanced = Submenu("Advanced");
        Add(advanced, "Swap Job Sides", () => main.SwapSides(vm), idle, "swap");
        Add(advanced, "Save as Template…", () => main.SaveAsTemplate(vm), idle);
        Sep(advanced);
        Add(advanced, "Analyze: Compare CheckSums (slow)", () => _ = main.AnalyzeByContent(vm, Core.ContentCheck.Checksums), idle, "checksums");
        Add(advanced, "Analyze: Compare Bodies (very slow)", () => _ = main.AnalyzeByContent(vm, Core.ContentCheck.Bytes), idle, "bodies");
        Add(advanced, "List of Changes", () => _ = main.ShowChanges(vm), idle, "changes");
        Sep(advanced);
        Add(advanced, "Delete State Files", () => main.DeleteStateFiles(vm), idle);
        Add(advanced, "Delete Recycled & History Folders", () => _ = main.DeleteHistoryFolders(vm), idle);
        Add(advanced, "Delete _ssync Folders".Replace("_", "__"), () => _ = main.DeleteDataFolders(vm), idle);
        Add(advanced, "Cleanup Recycled & History Folders", () => _ = main.CleanupHistory(vm), idle);
    }
}
