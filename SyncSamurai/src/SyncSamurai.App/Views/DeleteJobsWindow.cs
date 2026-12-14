using System.Windows;
using System.Windows.Controls;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;

namespace SyncSamurai.App.Views;

/// <summary>What to delete along with the jobs themselves.</summary>
public sealed record DeleteChoice(bool Logs, bool History);

/// <summary>
/// The warning shown before jobs are deleted (one job or several). The jobs and their tracking data always go;
/// the run logs and the saved history (Recycle and History folders inside the job's folders) are offered as options.
/// </summary>
public sealed class DeleteJobsWindow : Window
{
    private readonly CheckBox _logs = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly CheckBox _history = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly CheckBox _all = new() { Margin = new Thickness(0, 6, 0, 0), FontWeight = FontWeights.SemiBold };
    private bool _syncing;

    private DeleteJobsWindow(IReadOnlyList<JobDefinition> jobs, AppPaths paths)
    {
        bool one = jobs.Count == 1;
        Title = one ? "Delete job" : $"Delete {jobs.Count} jobs";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 640;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        // Logs are on this PC and quick to count. The history is in each job's folders and is counted after the window is up.
        var (logFiles, logBytes) = JobCleanup.Measure(jobs.Select(j => JobCleanup.LogsDirOf(paths, j)));

        var panel = new StackPanel { Margin = new Thickness(18) };
        var head = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
            Text = one ? $"Delete the job '{jobs[0].Name}'?" : $"Delete these {jobs.Count} jobs?" };
        panel.Children.Add(head);

        var names = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Text = string.Join("\n", jobs.Select(j => "•  " + j.Name)) };
        if (one) names.Visibility = Visibility.Collapsed;
        var scroll = new ScrollViewer { MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = names };
        if (!one) panel.Children.Add(scroll);

        var warn = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Text = "This can't be undone. The job settings and the job's sync tracking data are removed. " +
                   "Your own files in the job's folders are never deleted."
        };
        warn.SetResourceReference(TextBlock.ForegroundProperty, "ConflictBrush");
        panel.Children.Add(warn);

        var also = new TextBlock { Text = "Also delete (optional):", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        panel.Children.Add(also);

        _logs.Content = Wrap(logFiles == 0
            ? "Run logs  (none found)"
            : $"Run logs  ({logFiles:N0} file(s), {Sizes.Bytes(logBytes)})");
        _logs.IsEnabled = logFiles > 0;
        _history.Content = Wrap("Saved history: the Recycle and History folders (looking in the job folders…)");
        _history.IsEnabled = false;
        _all.Content = Wrap(one ? "Delete everything: the job, its logs and its history" : "Delete everything: all these jobs, their logs and their history");
        _all.IsEnabled = logFiles > 0;

        _logs.Checked += (_, _) => Sync(); _logs.Unchecked += (_, _) => Sync();
        _history.Checked += (_, _) => Sync(); _history.Unchecked += (_, _) => Sync();
        _all.Checked += (_, _) => All(true); _all.Unchecked += (_, _) => All(false);
        panel.Children.Add(_logs);
        panel.Children.Add(_history);
        panel.Children.Add(_all);

        var ok = new Button { Content = one ? "Delete job" : $"Delete {jobs.Count} jobs", MinWidth = 110, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true, MinWidth = 90 };
        ok.Click += (_, _) => DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += async (_, _) => ShowHistory(await Task.Run(() => CountHistory(jobs)));
    }

    /// <summary>All jobs are looked at side by side, so one offline NAS doesn't hold up the others.</summary>
    private static (int Files, long Bytes) CountHistory(IReadOnlyList<JobDefinition> jobs)
    {
        var found = jobs.AsParallel().WithDegreeOfParallelism(8).SelectMany(JobCleanup.HistoryDirsOf).ToList();
        return JobCleanup.Measure(found.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private void ShowHistory((int Files, long Bytes) history)
    {
        _history.Content = Wrap(history.Files == 0
            ? "Saved history: the Recycle and History folders (none found)"
            : $"Saved history: old versions and deleted files kept in the Recycle and History folders inside the job's folders  ({history.Files:N0} file(s), {Sizes.Bytes(history.Bytes)})");
        _history.IsEnabled = history.Files > 0;
        if (!_history.IsEnabled) return;
        _all.IsEnabled = true;
        _syncing = true;
        _all.IsChecked = false; // "everything" now includes the history, which isn't ticked yet
        _syncing = false;
    }

    private static TextBlock Wrap(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };

    private void Sync()
    {
        if (_syncing) return;
        _syncing = true;
        bool everything = (_logs.IsChecked == true || !_logs.IsEnabled) && (_history.IsChecked == true || !_history.IsEnabled) && _all.IsEnabled;
        _all.IsChecked = everything;
        _syncing = false;
    }

    private void All(bool on)
    {
        if (_syncing) return;
        _syncing = true;
        if (_logs.IsEnabled) _logs.IsChecked = on;
        if (_history.IsEnabled) _history.IsChecked = on;
        _syncing = false;
    }

    /// <summary>Shows the warning; returns what to delete, or null if cancelled.</summary>
    public static DeleteChoice? Ask(IReadOnlyList<JobDefinition> jobs, AppPaths paths)
    {
        var w = new DeleteJobsWindow(jobs, paths);
        var owner = Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (w.ShowDialog() != true) return null;
        var choice = new DeleteChoice(w._logs.IsChecked == true, w._history.IsChecked == true);
        if (choice.History)
        {
            // The one step that removes saved copies of the user's own files: ask once more.
            var sure = ThemedBox.Show(w.Owner,
                "The saved history holds older versions of your files and files that were deleted by syncing.\n\n" +
                "Deleting it is permanent: those copies can't be brought back.\n\nDelete the history too?",
                "SyncSamurai Pro", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (sure != MessageBoxResult.Yes) choice = choice with { History = false };
        }
        return choice;
    }
}
