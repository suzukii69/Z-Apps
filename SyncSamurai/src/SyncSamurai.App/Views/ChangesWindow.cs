using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Planning;

namespace SyncSamurai.App.Views;

/// <summary>"List of Changes": everything the last Analyze would do, as a list that can be copied or saved.</summary>
public sealed class ChangesWindow : Window
{
    private sealed record Line(string Action, string File, string Size, string Why);

    private ChangesWindow(string jobName, SyncPlan plan)
    {
        var lines = plan.Actions.Select(a => new Line($"{a.Kind} on {a.Target}",
                a.FromRelPath is null ? a.RelPath : $"{a.FromRelPath}  ->  {a.RelPath}", a.Bytes == 0 ? "" : Sizes.Bytes(a.Bytes), a.Reason))
            .Concat(plan.Conflicts.Select(c => new Line("Conflict", c.RelPath, "", c.Reason)))
            .ToList();

        Title = $"List of Changes: {jobName}";
        Width = 900;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var grid = new DataGrid { ItemsSource = lines, AutoGenerateColumns = false, IsReadOnly = true };
        grid.SetResourceReference(StyleProperty, "CompareGrid");   // the app's own list look, light or dark
        foreach (var (header, path, width) in new[] { ("Change", "Action", 130.0), ("File", "File", 420.0), ("Size", "Size", 80.0), ("Why", "Why", 220.0) })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path), Width = width });

        string Text() => string.Join(Environment.NewLine, lines.Select(l => $"{l.Action}\t{l.File}\t{l.Size}\t{l.Why}"));
        var copy = Button("Copy", () => Clipboard.SetText(Text()));
        var save = Button("Save as…", () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "changes.txt", Filter = "Text file (*.txt)|*.txt" };
            if (dlg.ShowDialog(this) != true) return;
            try { File.WriteAllText(dlg.FileName, Text(), Encoding.UTF8); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ThemedBox.Show("The list could not be saved: " + ex.Message, "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
        var close = Button("Close", Close);
        close.IsCancel = true;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var b in new[] { copy, save, close }) buttons.Children.Add(b);
        var summary = new TextBlock
        {
            Text = lines.Count == 0 ? "Both sides are in sync: there is nothing to change." : $"{lines.Count:N0} change{(lines.Count == 1 ? "" : "s")}",
            Margin = new Thickness(0, 0, 0, 8),
        };
        var dock = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(summary, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(summary);
        dock.Children.Add(buttons);
        dock.Children.Add(grid);
        Content = dock;
    }

    private Button Button(string text, Action act)
    {
        var b = new Button { Content = text, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        b.SetResourceReference(StyleProperty, "SoftButton");
        b.Click += (_, _) => act();
        return b;
    }

    public static void Show(string jobName, SyncPlan plan)
    {
        var w = new ChangesWindow(jobName, plan);
        var owner = Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
    }
}
