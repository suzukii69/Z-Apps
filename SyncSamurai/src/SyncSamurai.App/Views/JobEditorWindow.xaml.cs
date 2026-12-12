using System.IO;
using System.Windows;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.App.Views;

public partial class JobEditorWindow : Window
{
    private readonly HashSet<string> _otherNames;

    private JobEditorWindow(JobDefinition job, IEnumerable<string> otherNames, bool isNew)
    {
        Job = job;
        _otherNames = new HashSet<string>(otherNames, StringComparer.OrdinalIgnoreCase);
        DirectionIndex = (int)job.Direction;
        ConflictIndex = (int)job.Conflicts;
        LinksIndex = (int)job.Links;
        NotifyIndex = (int)job.Notify;
        KeepDays = job.RecycleKeepDays;
        ExcludeText = string.Join(Environment.NewLine, job.Filters.Exclude);
        IncludeText = string.Join(Environment.NewLine, job.Filters.Include);
        DailyTimesText = string.Join(", ", job.Automation.DailyTimes);
        var days = job.Automation.Days;
        bool all = days.Count == 0;
        (Mon, Tue, Wed, Thu, Fri, Sat, Sun) = (all || days.Contains(DayOfWeek.Monday), all || days.Contains(DayOfWeek.Tuesday),
            all || days.Contains(DayOfWeek.Wednesday), all || days.Contains(DayOfWeek.Thursday), all || days.Contains(DayOfWeek.Friday),
            all || days.Contains(DayOfWeek.Saturday), all || days.Contains(DayOfWeek.Sunday));
        InitializeComponent();
        Title = isNew ? "New Job" : $"Job Options: {job.Name}";
        CleanupCard.Visibility = isNew ? Visibility.Collapsed : Visibility.Visible;
        DataContext = this;
        if (job.Vault.ProtectedPassword is not null)
            VaultPasswordHint.Text = "A password is saved. Leave the boxes empty to keep it, or type a new one. " + VaultPasswordHint.Text;
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    /// <summary>Shows only the page picked in the list on the left.</summary>
    private void Nav_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (Pages is null) return;
        for (int i = 0; i < Pages.Children.Count; i++)
            Pages.Children[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
    }

    public JobDefinition Job { get; }
    public int DirectionIndex { get; set; }
    public int ConflictIndex { get; set; }
    public int LinksIndex { get; set; }
    public int NotifyIndex { get; set; }
    public int KeepDays { get; set; }
    public string ExcludeText { get; set; }
    public string IncludeText { get; set; }
    public string DailyTimesText { get; set; }
    public bool Mon { get; set; }
    public bool Tue { get; set; }
    public bool Wed { get; set; }
    public bool Thu { get; set; }
    public bool Fri { get; set; }
    public bool Sat { get; set; }
    public bool Sun { get; set; }

    /// <summary>Shows the editor; on Save the job is updated in place and true is returned.</summary>
    public static bool Edit(JobDefinition job, IEnumerable<string> otherNames, bool isNew)
    {
        var w = new JobEditorWindow(job, otherNames, isNew) { Owner = Application.Current.MainWindow };
        return w.ShowDialog() == true;
    }

    private void CleanLogs_Click(object sender, RoutedEventArgs e)
    {
        var (files, bytes) = JobCleanup.Measure(new[] { JobCleanup.LogsDirOf(Main.DataPaths, Job) });
        if (files == 0) { ThemedBox.Show(this, "This job has no run logs.", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (ThemedBox.Show(this, $"Delete this job's {files:N0} run log file(s) ({Sizes.Bytes(bytes)})?\n\nThis can't be undone.",
                "SyncSamurai", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Main.CleanJob(Job, logs: true, history: false);
        ThemedBox.Show(this, "The run logs were deleted.", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void CleanHistory_Click(object sender, RoutedEventArgs e)
    {
        var (files, bytes) = JobCleanup.Measure(JobCleanup.HistoryDirsOf(Job));
        if (files == 0) { ThemedBox.Show(this, "This job has no saved history.", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (ThemedBox.Show(this,
                $"Delete this job's saved history: {files:N0} file(s), {Sizes.Bytes(bytes)}?\n\n" +
                "These are older versions of your files and files that syncing deleted, kept in the Recycle and History folders inside the job's two folders. " +
                "They can't be brought back.", "SyncSamurai", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Main.CleanJob(Job, logs: false, history: true);
        ThemedBox.Show(this, "The saved history was deleted.", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static ViewModels.MainViewModel Main => (ViewModels.MainViewModel)Application.Current.MainWindow.DataContext;

    private void ChooseLeft_Click(object sender, RoutedEventArgs e) => ChooseFolders(true);
    private void ChooseRight_Click(object sender, RoutedEventArgs e) => ChooseFolders(false);

    /// <summary>Opens the folder tree of one side; the unticked folders are written into the job's exclude patterns.</summary>
    private void ChooseFolders(bool left)
    {
        string path = left ? Job.LeftPath : Job.RightPath;
        string real = string.IsNullOrWhiteSpace(path) ? "" : (VolumePath.TryResolve(path) ?? path);
        if (real.Length == 0 || !Directory.Exists(real))
        {
            ThemedBox.Show(this, $"Choose the {(left ? "Left" : "Right")} folder first (and make sure it can be reached).",
                "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var lines = ExcludeText.Split(Environment.NewLine.ToCharArray(), StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        var result = FolderPickerWindow.Choose(this, $"{(left ? "Left" : "Right")}: {path}", real, lines, Job.Filters.ExcludeHidden);
        if (result is null) return;
        var (picked, skipHidden) = result.Value;
        Job.Filters.ExcludeHidden = skipHidden;
        ExcludeText = string.Join(Environment.NewLine, FolderRules.Merge(lines, picked));
        DataContext = null;
        DataContext = this;   // show the new exclude patterns
    }

    private void UseDefaultFilters_Click(object sender, RoutedEventArgs e)
    {
        var d = Main.Settings.DefaultFilters;
        ExcludeText = string.Join(Environment.NewLine, d.Exclude);
        IncludeText = string.Join(Environment.NewLine, d.Include);
        Job.Filters.ExcludeHidden = d.ExcludeHidden; Job.Filters.ExcludeSystem = d.ExcludeSystem;
        Job.Filters.ExcludeTemp = d.ExcludeTemp; Job.Filters.ExcludeEmptyFolders = d.ExcludeEmptyFolders;
        DataContext = null;
        DataContext = this;
    }

    private void MakeDefaultFilters_Click(object sender, RoutedEventArgs e)
    {
        if (ThemedBox.Show(this, "Make these filters the template that every new job starts with?\n\nJobs you already have are not changed.",
                "Default filters", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var f = Job.Filters.Clone();
        f.Exclude = Lines(ExcludeText);
        f.Include = Lines(IncludeText);
        Main.Settings.DefaultFilters = f;
        Main.SaveUpdateSettings();
    }

    private void EditDefaultFilters_Click(object sender, RoutedEventArgs e) => DefaultFiltersWindow.Show(this, Main);

    private void BrowseLeft_Click(object sender, RoutedEventArgs e) => Browse(true);
    private void BrowseRight_Click(object sender, RoutedEventArgs e) => Browse(false);

    private void Browse(bool left)
    {
        string current = left ? Job.LeftPath : Job.RightPath;
        string? picked = FolderBrowserWindow.Choose(this, left ? "Choose the Left drive or folder" : "Choose the Right drive or folder", current);
        if (picked is null) return;
        if (left) Job.LeftPath = JobRules.CleanPath(picked); else Job.RightPath = JobRules.CleanPath(picked);
        DataContext = null;
        DataContext = this; // Job has no change notifications; rebind to show the new path.
        // Straight after choosing, offer the checklist of subfolders (Select all / Select none, hidden folders).
        string real = VolumePath.TryResolve(left ? Job.LeftPath : Job.RightPath) ?? (left ? Job.LeftPath : Job.RightPath);
        if (Directory.Exists(real) && FolderTree.ListFolders(real) is { Count: > 0 }) ChooseFolders(left);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string? problem = Validate();
        if (problem is not null)
        {
            ThemedBox.Show(this, problem, "Job Options", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        foreach (var (path, side) in new[] { (Job.LeftPath, "Left"), (Job.RightPath, "Right") })
        {
            if (Core.VolumePath.TryResolve(path) is { } real && Directory.Exists(real)) continue;
            var answer = ThemedBox.Show(this,
                $"The {side} folder can't be reached right now:\n{path}\n\n" +
                "That's fine if it's a drive that isn't plugged in or a NAS that's offline: SyncSamurai will simply " +
                "wait until it's available. Save anyway?",
                "Job Options", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        Job.Direction = (SyncDirection)Math.Clamp(DirectionIndex, 0, 2);
        Job.Conflicts = (ConflictPolicy)Math.Clamp(ConflictIndex, 0, 3);
        Job.RecycleKeepDays = Job.HistoryKeepDays = Math.Max(0, KeepDays);
        Job.ParallelCopies = Math.Clamp(Job.ParallelCopies, 1, 32);
        Job.MaxDeletePercent = Math.Clamp(Job.MaxDeletePercent, 0, 100);
        Job.ChangeLimit = Math.Max(0, Job.ChangeLimit);
        Job.TimeToleranceSeconds = Math.Clamp(Job.TimeToleranceSeconds, 0, 3600);
        Job.Filters.Exclude = Lines(ExcludeText);
        Job.Filters.Include = Lines(IncludeText);
        Job.Links = (LinkHandling)Math.Clamp(LinksIndex, 0, 2);
        Job.Notify = (NotifyChoice)Math.Clamp(NotifyIndex, 0, 3);
        Job.MaxChangePercent = Math.Clamp(Job.MaxChangePercent, 0, 100);
        Job.ReconnectSeconds = Math.Clamp(Job.ReconnectSeconds, 0, 86400);
        Job.WaitForLocksMinutes = Math.Clamp(Job.WaitForLocksMinutes, 0, 1440);
        Job.SpeedLimitKBps = Math.Max(0, Job.SpeedLimitKBps);
        Job.MaxRunMinutes = Math.Max(0, Job.MaxRunMinutes);
        Job.Hooks.BeforeRun = Job.Hooks.BeforeRun.Trim();
        Job.Hooks.AfterRun = Job.Hooks.AfterRun.Trim();
        if (Job.Vault.Encrypt && VaultPassword1.Password.Length > 0)
            Job.Vault.ProtectedPassword = Core.Secrets.Protect(VaultPassword1.Password);
        if (!Job.Vault.Encrypt) Job.Vault.ProtectedPassword = null;

        var auto = Job.Automation;
        auto.DailyTimes = DailyTimesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => Core.Automation.JobScheduler.ParseTimes(new[] { t }).First().ToString(@"hh\:mm")).Distinct().ToList();
        var chosen = new[] { (Sun, DayOfWeek.Sunday), (Mon, DayOfWeek.Monday), (Tue, DayOfWeek.Tuesday), (Wed, DayOfWeek.Wednesday),
                (Thu, DayOfWeek.Thursday), (Fri, DayOfWeek.Friday), (Sat, DayOfWeek.Saturday) }
            .Where(d => d.Item1).Select(d => d.Item2).ToList();
        auto.Days = chosen.Count == 7 ? new List<DayOfWeek>() : chosen;
        auto.EveryMinutes = Math.Clamp(auto.EveryMinutes, 0, 10080);
        auto.FileChangeDelaySeconds = Math.Clamp(auto.FileChangeDelaySeconds, 1, 86400);
        auto.StartDelaySeconds = Math.Clamp(auto.StartDelaySeconds, 0, 86400);
        auto.WaitBeforeSyncSeconds = Math.Clamp(auto.WaitBeforeSyncSeconds, 0, 3600);
        DialogResult = true;
    }

    private string? Validate()
    {
        Job.Name = Job.Name.Trim();
        Job.LeftPath = Job.LeftPath.Trim().Trim('"');
        Job.RightPath = Job.RightPath.Trim().Trim('"');

        if (Job.Name.Length == 0) return "Please give the job a name.";
        if (_otherNames.Contains(Job.Name)) return $"There's already a job called '{Job.Name}'.";
        if (Core.JobRules.CheckFolders(Job.LeftPath, Job.RightPath) is { } folderProblem) return folderProblem;

        foreach (var t in DailyTimesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!Core.Automation.JobScheduler.ParseTimes(new[] { t }).Any())
                return $"'{t}' isn't a time. Use 24-hour times like 02:00 or 13:30, separated by commas.";
        if (DailyTimesText.Trim().Length > 0 && !(Mon || Tue || Wed || Thu || Fri || Sat || Sun))
            return "Pick at least one day for the scheduled times.";

        bool backup = DirectionIndex != 0;
        if (!backup && (Job.MoveMode || Job.IgnoreDestinationChanges || Job.Vault.Enabled))
            return "Moving files, leaving backup changes alone, compressing and encrypting only work for Backup jobs. " +
                   "Choose a Backup direction, or turn those options off.";
        if (Job.Vault.Enabled && LinksIndex == 1)
            return "A compressed or encrypted backup can't hold links. Choose Skip or Follow for links.";
        if (Job.Vault.Encrypt)
        {
            if (VaultPassword1.Password != VaultPassword2.Password) return "The two vault passwords don't match.";
            if (VaultPassword1.Password.Length == 0 && Job.Vault.ProtectedPassword is null) return "Please choose a password for the encrypted backup.";
            if (VaultPassword1.Password.Length is > 0 and < 8) return "Please use a vault password of at least 8 characters.";
        }
        return null;
    }

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
