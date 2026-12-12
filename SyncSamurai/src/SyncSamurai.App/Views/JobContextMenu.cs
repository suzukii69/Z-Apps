using System.Windows.Controls;
using SyncSamurai.App.ViewModels;
using SyncSamurai.Core.Models;

namespace SyncSamurai.App.Views;

/// <summary>
/// The right-click menu of a job in the job list: run it, open its options, logs and folders, rename, clone or delete it.
/// Every job setting lives in Job Options (General, Filters, Auto, Analyze, Sync, Recycled/History, Speed/Limits,
/// Errors/Conflicts, Scripts, Left Side, Right Side), as in GoodSync, so none is repeated here.
/// </summary>
public static class JobContextMenu
{
    public static void Fill(ContextMenu menu, MainViewModel main, JobItemViewModel vm)
    {
        menu.Items.Clear();
        var job = vm.Shown; // checkmarks show unapplied changes too

        MenuItem Add(ItemsControl parent, string header, Action act, bool? check = null, bool enabled = true, string? key = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            if (!string.IsNullOrEmpty(key)) mi.InputGestureText = main.KeyText(key);
            if (check is bool c) mi.IsChecked = c;
            mi.Click += (_, e) => { e.Handled = true; act(); };
            parent.Items.Add(mi);
            return mi;
        }
        void Sep(ItemsControl parent) => parent.Items.Add(new Separator());

        bool idle = !main.IsBusy;
        if (vm.HasPendingChanges)
        {
            Add(menu, "Apply Changes", () => main.ApplyChanges(vm));
            Add(menu, "Discard unapplied changes", () => main.DiscardChanges(vm));
            Sep(menu);
        }
        Add(menu, "Analyze", () => main.AnalyzeCommand.Execute(null), enabled: idle, key: "analyze");
        Add(menu, "Sync", () => main.SyncCommand.Execute(null), enabled: idle, key: "sync");
        Add(menu, "Analyze and Sync", () => main.AnalyzeAndSyncCommand.Execute(null), enabled: idle, key: "analyzeSync");
        Sep(menu);
        Add(menu, "Job Options…", () => main.EditJobCommand.Execute(null), enabled: idle, key: "options");

        Sep(menu);
        Add(menu, "Open Left folder", () => main.OpenJobFolder(vm, left: true));
        Add(menu, "Open Right folder", () => main.OpenJobFolder(vm, left: false));
        Add(menu, "Open logs", () => main.OpenLogsCommand.Execute(null), key: "logs");
        Sep(menu);
        Add(menu, "Rename…", () => main.RenameJob(vm), enabled: idle, key: "rename");
        Add(menu, "Clone…", () => main.CloneJobCommand.Execute(null), enabled: idle, key: "clone");
        Add(menu, "Delete…", () => main.DeleteJobCommand.Execute(null), enabled: idle, key: "delete");
    }
}
