using System.IO;
using System.Windows;
using System.Windows.Controls;
using SyncSamurai.Core;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.App.Views;

/// <summary>
/// "New Job", like GoodSync's: first the name and the kind of job (Backup one way, or Synchronize both ways), then the Left and
/// Right folders, picked from a tree; straight after each pick the checklist of subfolders opens. Everything else (filters,
/// automatic runs, ...) starts from sensible defaults and lives in Job Options. New jobs start with the Default filters
/// from Settings.
/// </summary>
public sealed class NewJobWindow : Window
{
    public enum Result { Cancel, Create, MoreOptions }

    private readonly JobDefinition _job;
    private readonly HashSet<string> _names;
    private readonly TextBox _name = new() { Margin = new Thickness(0, 6, 0, 16) };
    private readonly RadioButton _backupLr = new() { GroupName = "kind", Content = "Backup: Left to Right", FontWeight = FontWeights.SemiBold };
    private readonly RadioButton _backupRl = new() { GroupName = "kind", Content = "Backup: Right to Left", FontWeight = FontWeights.SemiBold };
    private readonly RadioButton _sync = new() { GroupName = "kind", Content = "Synchronize: both ways", FontWeight = FontWeights.SemiBold };
    private readonly TextBox _left = new() { Margin = new Thickness(0, 0, 6, 8) };
    private readonly TextBox _right = new() { Margin = new Thickness(0, 0, 6, 8) };
    private readonly TextBlock _roles = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBlock _folderSummary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11 };
    private Result _result = Result.Cancel;

    private NewJobWindow(JobDefinition job, IEnumerable<string> otherNames)
    {
        _job = job;
        _names = new HashSet<string>(otherNames, StringComparer.OrdinalIgnoreCase);
        Title = "New Job";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        _name.Text = job.Name;
        _left.Text = job.LeftPath;
        _right.Text = job.RightPath;

        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 6) };
        panel.Children.Add(Heading("Enter Job Name"));
        panel.Children.Add(_name);

        panel.Children.Add(Heading("Select Job type"));
        panel.Children.Add(Kind(_backupLr, "One-way: copy files and folders (and their deletions) from the Left folder to the Right folder."));
        panel.Children.Add(Kind(_backupRl, "One-way: copy files and folders (and their deletions) from the Right folder to the Left folder."));
        panel.Children.Add(Kind(_sync, "Two-way: changes (new, changed, renamed or deleted files) go from Left to Right and from Right to Left."));
        foreach (var r in new[] { _backupLr, _backupRl, _sync }) r.Checked += (_, _) => UpdateRoles();

        var h2 = Heading("Choose the folders");
        h2.Margin = new Thickness(0, 6, 0, 6);
        panel.Children.Add(h2);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        AddRow(grid, 0, "Left", _left, () => Browse(true));
        AddRow(grid, 1, "Right", _right, () => Browse(false));
        panel.Children.Add(grid);
        Secondary(_roles);
        panel.Children.Add(_roles);
        Secondary(_folderSummary);
        panel.Children.Add(_folderSummary);
        UpdateSummary();
        UpdateRoles();

        var bar = new Border { Padding = new Thickness(22, 12, 22, 12), Margin = new Thickness(-22, 14, -22, 0), BorderThickness = new Thickness(0, 1, 0, 0) };
        bar.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        bar.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        var dock = new DockPanel();
        var more = new Button { Content = "More options…", Padding = new Thickness(12, 4, 12, 4), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Open all the job options now: filters, automatic runs, conflicts, deletions and more" };
        more.SetResourceReference(StyleProperty, "SoftButton");
        more.Click += (_, _) => Accept(Result.MoreOptions);
        DockPanel.SetDock(more, Dock.Left);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        cancel.SetResourceReference(StyleProperty, "SoftButton");
        var ok = new Button { Content = "Create job", IsDefault = true, MinWidth = 100 };
        ok.SetResourceReference(StyleProperty, "PrimaryButton");
        ok.Click += (_, _) => Accept(Result.Create);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        dock.Children.Add(more);
        dock.Children.Add(buttons);
        bar.Child = dock;
        panel.Children.Add(bar);

        Content = panel;
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    /// <summary>Shows the window. On Create or More options the <paramref name="job"/> has been filled in.</summary>
    public static Result Ask(JobDefinition job, IEnumerable<string> otherNames)
    {
        var w = new NewJobWindow(job, otherNames);
        var owner = Application.Current.MainWindow;
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
        return w._result;
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.Bold, FontSize = 14 };

    private void Secondary(TextBlock t) => t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

    private UIElement Kind(RadioButton rb, string description)
    {
        var caption = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(22, 2, 0, 10) };
        Secondary(caption);
        rb.Margin = new Thickness(0, 8, 0, 0);
        var sp = new StackPanel();
        sp.Children.Add(rb);
        sp.Children.Add(caption);
        return sp;
    }

    private void AddRow(Grid grid, int row, string label, TextBox box, Action browse)
    {
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        Grid.SetRow(l, row);
        Grid.SetRow(box, row); Grid.SetColumn(box, 1);
        var b = new Button { Content = "Browse…", Margin = new Thickness(0, 0, 0, 8) };
        b.SetResourceReference(StyleProperty, "SoftButton");
        b.Click += (_, _) => browse();
        Grid.SetRow(b, row); Grid.SetColumn(b, 2);
        grid.Children.Add(l); grid.Children.Add(box); grid.Children.Add(b);
    }

    private void UpdateRoles()
    {
        _roles.Text = _backupLr.IsChecked == true ? "Left is the source: its files are copied to Right. Right becomes a copy of Left."
            : _backupRl.IsChecked == true ? "Right is the source: its files are copied to Left. Left becomes a copy of Right."
            : _sync.IsChecked == true ? "Left and Right are kept the same: a change on either side goes to the other."
            : "Any drive, folder, USB stick or network share works, e.g. D:\\Photos or \\\\NAS\\Backups\\Photos.";
    }

    private void UpdateSummary()
    {
        int n = FolderRules.Excluded(_job.Filters.Exclude).Count;
        string text = n == 0 ? "All subfolders are included." : n == 1 ? "1 subfolder is left out." : $"{n} subfolders are left out.";
        if (_job.Filters.ExcludeHidden) text += " Hidden folders and files are left out.";
        _folderSummary.Text = text + " Browse opens the list of subfolders to tick; file types and patterns to include or leave out are in More options (they start from Settings → Default filters).";
    }

    private void Browse(bool left)
    {
        var box = left ? _left : _right;
        string? picked = FolderBrowserWindow.Choose(this, left ? "Choose the Left drive or folder" : "Choose the Right drive or folder", JobRules.CleanPath(box.Text));
        if (picked is null) return;
        box.Text = JobRules.CleanPath(picked);

        // Right after choosing: the checklist of subfolders (Select all / Select none, hidden folders).
        string real = VolumePath.TryResolve(box.Text) ?? box.Text;
        if (!Directory.Exists(real) || FolderTree.ListFolders(real) is not { Count: > 0 }) return;
        var result = FolderPickerWindow.Choose(this, $"{(left ? "Left" : "Right")}: {box.Text}", real, _job.Filters.Exclude, _job.Filters.ExcludeHidden);
        if (result is null) return;
        _job.Filters.Exclude = FolderRules.Merge(_job.Filters.Exclude, result.Value.Excluded);
        _job.Filters.ExcludeHidden = result.Value.SkipHidden;
        UpdateSummary();
    }

    private void Accept(Result how)
    {
        string name = _name.Text.Trim();
        string leftP = JobRules.CleanPath(_left.Text), rightP = JobRules.CleanPath(_right.Text);
        string? problem =
            name.Length == 0 ? "Please give the job a name." :
            _names.Contains(name) ? $"There's already a job called '{name}'." :
            _backupLr.IsChecked != true && _backupRl.IsChecked != true && _sync.IsChecked != true
                ? "Please choose the job type: a Backup (one way) or Synchronize (both ways)." :
            how == Result.Create ? JobRules.CheckFolders(leftP, rightP) : null;
        if (problem is not null)
        {
            ThemedBox.Show(this, problem, "New Job", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (how == Result.Create)
        {
            foreach (var (path, side) in new[] { (leftP, "Left"), (rightP, "Right") })
            {
                if (VolumePath.TryResolve(path) is { } real && Directory.Exists(real)) continue;
                var answer = ThemedBox.Show(this,
                    $"The {side} folder can't be reached right now:\n{path}\n\n" +
                    "That's fine if it's a drive that isn't plugged in or a NAS that's offline: SyncSamurai will simply " +
                    "wait until it's available. Create the job anyway?", "New Job", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
            }
        }
        _job.Name = name;
        _job.LeftPath = leftP;
        _job.RightPath = rightP;
        _job.Direction = _backupLr.IsChecked == true ? SyncDirection.LeftToRight : _backupRl.IsChecked == true ? SyncDirection.RightToLeft : SyncDirection.TwoWay;
        _result = how;
        DialogResult = true;
    }
}
