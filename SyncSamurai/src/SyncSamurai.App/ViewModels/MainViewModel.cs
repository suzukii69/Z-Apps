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

public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxLogLines = 5000;

    private readonly AppPaths _paths;
    private readonly JobStore _store;
    private readonly SyncEngine _engine;
    private readonly DispatcherTimer _timer;

    private readonly ConcurrentQueue<string> _logQueue = new();
    private readonly ConcurrentQueue<(SyncAction Action, ActionOutcome Outcome, string? Message)> _outcomeQueue = new();
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private CancellationTokenSource? _cts;
    private SyncProgress? _lastProgress;
    private readonly Stopwatch _runClock = new();

    private JobItemViewModel? _selected;
    private RowFilter _filter = RowFilter.Changes;
    private string _search = "";
    private IList _visibleRows = new List<RowViewModel>();
    private bool _isBusy;
    private bool _isPaused;
    private string _runTitle = "";
    private double _percent;
    private string _progressText = "";
    private string _speedText = "";
    private string _statusBar = "Ready";
    private string _leftSpace = "";
    private string _rightSpace = "";
    private bool _isLogOpen = true;

    private readonly JobScheduler _scheduler;
    private volatile IReadOnlyList<JobDefinition> _jobSnapshot = Array.Empty<JobDefinition>();
    private string? _claimedJobId;
    private int _autoRunning;
    private int _pumpCount;
    private readonly DispatcherTimer _serviceTimer;
    private bool _serviceActive;
    private readonly ReceiverSupervisor _receiver;
    private readonly DevicePrompter _devicePrompter;
    private DateTime _serviceEventsSeenUtc = DateTime.UtcNow;

    public MainViewModel()
    {
        _paths = App.DataDirOverride is { } dd ? new AppPaths(dd) : AppPaths.Default();
        _store = new JobStore(_paths);
        _engine = new SyncEngine(_paths);
        Settings = AppSettings.Load(_paths);
        _engine.KeepLogsDays = Settings.KeepLogsDays;

        foreach (var j in _store.List())
        {
            var item = new JobItemViewModel(j);
            if (Settings.JobLastUsedUtc.TryGetValue(j.Id, out var used)) item.LastUsed = used;
            Jobs.Add(item);
        }
        if (_store.Unreadable is { Count: > 0 } damaged) // said once the window is up
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => ThemedBox.Show(
                $"These job files are damaged and were not loaded:\n{string.Join("\n", damaged)}\n\nThey are still in {_paths.JobsDir}",
                "SyncSamurai Pro", MessageBoxButton.OK, MessageBoxImage.Warning));
        ApplySort();
        RefreshRecords();
        RestoreView();
        UpdateSnapshot();

        _scheduler = new JobScheduler(() => _jobSnapshot, RunAutomaticAsync)
        {
            MaxParallel = Settings.MaxParallelJobs,
            Paused = Settings.AutomationPaused,
        };
        _scheduler.Requested = Requested;
        _scheduler.Queued += req => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Jobs.FirstOrDefault(j => j.Job.Id == req.Job.Id) is { } queued && queued.State != JobState.Busy) queued.Queued = true;
        });
        JobItemViewModel.ActivityChanged += RefreshActiveGroups;
        _scheduler.Start(TimeSpan.FromSeconds(15));
        _receiver = new ReceiverSupervisor(_paths, line => _logQueue.Enqueue(line));
        _receiver.BackupFinished += (device, summary, problem) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (ShouldNotify(null, false, problem)) Notify?.Invoke(device, summary, problem);
        });
        _devicePrompter = new DevicePrompter(_paths, (title, text) => Notify?.Invoke(title, text, false), line => _logQueue.Enqueue(line));
        _serviceTimer = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) => { CheckService(); _devicePrompter.Check(); },
            Dispatcher.CurrentDispatcher);
        CheckService();
        _serviceTimer.Start();

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Pump(),
            Dispatcher.CurrentDispatcher);
        _timer.Start();
        RefreshAutoTexts();

        InitCommands();
        DonationWindow.Opened += () =>
        {
            if (Settings.DonationVisited) return;
            Settings.DonationVisited = true;
            Settings.Save(_paths);
            Raise(nameof(DonateGlows));
        };
    }

    private void InitCommands()
    {
        bool Idle() => !IsBusy;
        bool HasJob() => !IsBusy && Selected is not null;
        bool CanEditPlan(object? p) => !IsBusy && Selected is { AnalysisIsFresh: true } && p is IList { Count: > 0 };

        NewJobCommand = new RelayCommand(NewJob, Idle);
        EditJobCommand = new RelayCommand(EditJob, HasJob);
        CloneJobCommand = new RelayCommand(CloneJob, HasJob);
        RenameJobCommand = new RelayCommand(() => { if (Selected is { } j) RenameJob(j); }, HasJob);
        DeleteJobCommand = new RelayCommand(DeleteJob, HasJob);
        ToggleTagModeCommand = new RelayCommand(() => SetTagMode(!TagMode), () => HasJobs);
        TagAllCommand = new RelayCommand(() => { foreach (var j in Jobs) j.Tagged = true; });
        TagNoneCommand = new RelayCommand(() => { foreach (var j in Jobs) j.Tagged = false; });
        DeleteTaggedCommand = new RelayCommand(() => DeleteJobs(Jobs.Where(j => j.Tagged).ToList()), () => TaggedCount > 0);
        JobItemViewModel.TaggedChanged += () => { Raise(nameof(TaggedCount)); Raise(nameof(TaggedText)); CommandManager.InvalidateRequerySuggested(); };
        AnalyzeCommand = new RelayCommand(() => StartByHand("analyze"), CanStart);
        SyncCommand = new RelayCommand(() => StartByHand("sync"), CanStart);
        ApplyChangesCommand = new RelayCommand(() => { if (Selected is { } j) ApplyChanges(j); }, () => Selected?.HasPendingChanges == true);
        DiscardChangesCommand = new RelayCommand(() => { if (Selected is { } j) DiscardChanges(j); }, () => Selected?.HasPendingChanges == true);
        PauseCommand = new RelayCommand(TogglePause, () => IsBusy);
        StopCommand = new RelayCommand(Stop, () => IsBusy || RunsInBackground(Selected));
        ImportCommand = new RelayCommand(Import, Idle);
        ExportCommand = new RelayCommand(Export, () => Jobs.Count > 0);
        OpenLogsCommand = new RelayCommand(OpenLogs);
        UseLeftCommand = new RelayCommand(p => Override(p, OverrideChoice.UseLeft), CanEditPlan);
        UseRightCommand = new RelayCommand(p => Override(p, OverrideChoice.UseRight), CanEditPlan);
        SkipCommand = new RelayCommand(p => Override(p, OverrideChoice.Skip), CanEditPlan);
        OpenLeftCommand = new RelayCommand(p => OpenInExplorer(p, Side.Left), p => p is RowViewModel { Left: not null });
        OpenRightCommand = new RelayCommand(p => OpenInExplorer(p, Side.Right), p => p is RowViewModel { Right: not null });
        ClearLogCommand = new RelayCommand(() => { LogLines.Clear(); PreferAppLog(true); });
        InitViewCommands();
        InitHotkeys();
        SettingsCommand = new RelayCommand(EditSettings);
        DevicesCommand = new RelayCommand(() => DevicesWindow.Show(_paths, _receiver, () => ServiceActive));
        ToggleAutomationCommand = new RelayCommand(() => AutomationPaused = !AutomationPaused);
    }

    private async Task RunAutomaticAsync(JobScheduler.RunRequest req, CancellationToken ct)
    {
        var ui = Application.Current.Dispatcher;
        JobItemViewModel? item = null;
        await ui.InvokeAsync(() =>
        {
            item = Jobs.FirstOrDefault(j => j.Job.Id == req.Job.Id);
            if (item is not null)
            {
                item.State = JobState.Busy;
                item.Activity = JobActivity.Running;
                item.StatusText = $"Running automatically ({req.Trigger})…";
            }
            Interlocked.Increment(ref _autoRunning);
            Raise(nameof(TrayText));
        });

        AutoRunReport report;
        try
        {
            report = await Task.Run(() => AutoRunner.Run(_engine, req.Job, req.Trigger, ct, line => _logQueue.Enqueue(line)));
        }
        catch (Exception ex)
        {
            report = new AutoRunReport(req.Job, req.Trigger, DateTime.Now, TimeSpan.Zero, 0, 0, null, null, null, ex.Message);
        }

        await ui.InvokeAsync(() =>
        {
            Interlocked.Decrement(ref _autoRunning);
            Raise(nameof(TrayText));
            if (item is not null)
            {
                MarkUsed(item);
                item.StatusText = $"Auto {report.Started:HH:mm}: {report.Summary}";
                item.State = report.Error is not null || report.NotConnected is not null || report.Result is { Errors: > 0 } ? JobState.Error
                    : report.HasProblem ? JobState.Warning
                    : JobState.Ok;
                if (report.Result is not null) item.AnalysisIsFresh = false;
                if (item == Selected && report.Result is not null) RecountAndRefilter(keepList: true);
            }
            if (!report.NothingToDo || report.Conflicts > 0)
                Log($"[{req.Job.Name}] automatic run ({req.Trigger}): {report.Summary}");
            if (!report.Busy && !ct.IsCancellationRequested && (!report.NothingToDo || report.HasProblem)) PlayResult(report.HasProblem);

            if (ShouldNotify(req.Job, report.NothingToDo, report.HasProblem)) Notify?.Invoke(req.Job.Name, report.Summary, report.HasProblem);
            if (item == Selected) RefreshSides();
            if (!report.Busy && !ct.IsCancellationRequested) MaybeShutDown(req.Job);
        });
    }

    private void RefreshAutoTexts()
    {
        var now = DateTime.Now;
        foreach (var j in Jobs)
        {
            var a = j.Job.Automation;
            if (!a.Enabled || !a.HasAnyTrigger) { j.AutoText = ""; continue; }
            string text = (ServiceActive ? "⚙ " : AutomationPaused ? "⏸ " : "⏱ ") + a.Describe();
            if (!AutomationPaused && !ServiceActive && _scheduler.NextTimedRun(j.Job, now) is { } next)
                text += next.Date == now.Date ? (a.EveryUnit == Core.Models.IntervalUnit.Seconds && a.Every > 0 ? $" · next {next:HH:mm:ss}" : $" · next {next:HH:mm}") : $" · next {next:ddd HH:mm}";
            j.AutoText = text;
        }
        Raise(nameof(TrayText));
    }

    private void UpdateSnapshot()
    {
        _jobSnapshot = Jobs.Select(j => j.Job).ToList();
        Raise(nameof(TrayText));
    }

    private static AppSettings Copy(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, JobStore.Json), JobStore.Json)!;

    /// <summary>Settings can be saved a section at a time; each save goes through <see cref="ApplySettings"/>.</summary>
    private void EditSettings()
    {
        var start = Copy(Settings);
        start.StartWithWindows = StartupRegistration.IsEnabled();
        bool uninstall = SettingsWindow.Edit(start, _paths, ApplySettings);
        ThemeManager.Apply(Settings.Theme, Settings.ProgressColor); // shows the saved look again if a different one was only previewed
        if (uninstall) Uninstaller.Start(null, IsAnythingRunning);
    }

    /// <summary>Makes saved settings take effect and writes them to disk. Returns what was actually saved
    /// (for example, start-with-Windows stays as it was if Windows refused the change).</summary>
    private AppSettings ApplySettings(AppSettings wanted)
    {
        var copy = Copy(wanted);
        if (copy.StartWithWindows != StartupRegistration.IsEnabled())
        {
            try
            {
                StartupRegistration.Apply(copy.StartWithWindows, App.DataDirOverride);
                Log(copy.StartWithWindows ? "SyncSamurai Pro will start with Windows (in the tray)." : "SyncSamurai Pro will no longer start with Windows.");
            }
            catch (Exception ex)
            {
                ThemedBox.Show("Couldn't change the Windows startup setting:\n\n" + ex.Message, "SyncSamurai Pro",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                copy.StartWithWindows = StartupRegistration.IsEnabled();
            }
        }
        copy.DonationVisited |= Settings.DonationVisited; // may have been opened from inside Settings
        copy.LaunchCount = Settings.LaunchCount;
        copy.PinHelpInstall = Settings.PinHelpInstall;
        copy.TrayHintShown |= Settings.TrayHintShown;
        copy.CloseChoiceMade |= Settings.CloseChoiceMade;
        // Settings changes it only when the Close Button Behavior was set there; otherwise keep what is on record.
        if (copy.CloseAskedInstall.Length == 0) copy.CloseAskedInstall = Settings.CloseAskedInstall;
        copy.SetupGuidePending = Settings.SetupGuidePending;
        copy.FirstJobOfferPending = Settings.FirstJobOfferPending;
        copy.JobSort = Settings.JobSort;
        copy.Hotkeys = Settings.Hotkeys;
        copy.LastView = Settings.LastView;
        copy.ResultsTree = Settings.ResultsTree;
        copy.JobLastUsedUtc = Settings.JobLastUsedUtc;
        copy.SoundsEnabled = Settings.SoundsEnabled; // the Sound FX window and the speaker button own these three
        copy.SuccessSound = Settings.SuccessSound;
        copy.ErrorSound = Settings.ErrorSound;
        copy.AutoCheckUpdates = Settings.AutoCheckUpdates; // the Updates window owns these
        copy.AutoInstallUpdates = Settings.AutoInstallUpdates;
        copy.UpdateSource = Settings.UpdateSource;
        copy.LastUpdateCheckUtc = Settings.LastUpdateCheckUtc;
        copy.SkippedVersion = Settings.SkippedVersion;
        copy.DefaultFilters = Settings.DefaultFilters; // the Default filters window owns this
        Settings = copy;
        Settings.Save(_paths);
        ThemeManager.Apply(Settings.Theme, Settings.ProgressColor);
        _scheduler.MaxParallel = Settings.MaxParallelJobs;
        _scheduler.Paused = Settings.AutomationPaused || ServiceActive;
        _engine.KeepLogsDays = Settings.KeepLogsDays;
        Raise(nameof(Settings)); Raise(nameof(AutomationPaused)); Raise(nameof(AutomationLabel)); Raise(nameof(TrayText));
        RefreshAutoTexts();
        return Copy(Settings);
    }

    // ---------------- bindable state ----------------

    public ObservableCollection<JobItemViewModel> Jobs { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    public JobItemViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Raise(nameof(HasSelection)); Raise(nameof(HasJobs));
            RefreshSides();
            ApplyFilter();
            OnJobSelected(value);
        }
    }

    public bool HasSelection => _selected is not null;
    public bool HasJobs => Jobs.Count > 0;

    // ---------------- sorting the job list ----------------

    /// <summary>The ways the job list can be ordered: key, menu text, short text for the button.</summary>
    public static readonly (string Key, string Menu, string Short)[] SortChoices =
    {
        ("NameAsc", "Name (A to Z)", "A–Z"),
        ("NameDesc", "Name (Z to A)", "Z–A"),
        ("UsedNew", "Recently used (newest first)", "recently used"),
        ("UsedOld", "Least recently used (oldest first)", "least recently used"),
        ("AddedNew", "Recently added (newest first)", "newest added"),
        ("AddedOld", "Oldest added (oldest first)", "oldest added"),
        ("Problems", "Needs attention first (errors, then warnings)", "needs attention"),
    };

    public string SortKey => SortChoices.Any(c => c.Key == Settings.JobSort) ? Settings.JobSort : "NameAsc";

    public string SortLabel => "Sort: " + SortChoices.First(c => c.Key == SortKey).Short;

    public void SetSort(string key)
    {
        Settings.JobSort = key;
        Settings.Save(_paths);
        ApplySort();
        Raise(nameof(SortKey));
        Raise(nameof(SortLabel));
    }

    private void ApplySort()
    {
        if (CollectionViewSource.GetDefaultView(Jobs) is not ListCollectionView view) return;
        var props = new List<string>();
        void By(string prop, ListSortDirection dir) { view.SortDescriptions.Add(new SortDescription(prop, dir)); props.Add(prop); }
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(nameof(JobItemViewModel.GroupName), ListSortDirection.Ascending));
            switch (SortKey)
            {
                case "NameDesc": By(nameof(JobItemViewModel.Name), ListSortDirection.Descending); break;
                case "UsedNew": By(nameof(JobItemViewModel.LastUsed), ListSortDirection.Descending); break;
                case "UsedOld": By(nameof(JobItemViewModel.LastUsed), ListSortDirection.Ascending); break;
                case "AddedNew": By(nameof(JobItemViewModel.Added), ListSortDirection.Descending); break;
                case "AddedOld": By(nameof(JobItemViewModel.Added), ListSortDirection.Ascending); break;
                case "Problems": By(nameof(JobItemViewModel.Severity), ListSortDirection.Descending); break;
            }
            if (SortKey != "NameDesc") By(nameof(JobItemViewModel.Name), ListSortDirection.Ascending); // ties: A to Z
            if (view.GroupDescriptions.Count == 0)
            {
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(JobItemViewModel.GroupName)));
                view.LiveGroupingProperties.Add(nameof(JobItemViewModel.GroupName));
                view.IsLiveGrouping = true;
            }
            view.IsLiveSorting = true;
            view.LiveSortingProperties.Clear();
            view.LiveSortingProperties.Add(nameof(JobItemViewModel.GroupName));
            foreach (var p in props.Distinct()) view.LiveSortingProperties.Add(p);
        }
    }

    /// <summary>Remembers that a job was just used (analyzed or synced), for "recently used".</summary>
    private void MarkUsed(JobItemViewModel vm)
    {
        var now = DateTime.UtcNow;
        vm.LastUsed = now;
        Settings.JobLastUsedUtc[vm.Job.Id] = now;
        try { Settings.Save(_paths); } catch { /* not worth interrupting a run */ }
    }

    public RowFilter Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) ApplyFilter(); }
    }

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) ApplyFilter(); }
    }

    public IList VisibleRows
    {
        get => _visibleRows;
        private set => Set(ref _visibleRows, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) { CommandManager.InvalidateRequerySuggested(); RaiseLogSource(); } }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set { if (Set(ref _isPaused, value)) Raise(nameof(PauseLabel)); }
    }

    public string PauseLabel => IsPaused ? "Resume" : "Pause";
    public string RunTitle { get => _runTitle; private set => Set(ref _runTitle, value); }
    public double Percent { get => _percent; private set => Set(ref _percent, value); }
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public string StatusBar { get => _statusBar; private set => Set(ref _statusBar, value); }
    public string LeftSpace { get => _leftSpace; private set => Set(ref _leftSpace, value); }
    public string RightSpace { get => _rightSpace; private set => Set(ref _rightSpace, value); }

    private bool _leftShort, _rightShort;
    public bool LeftSpaceShort { get => _leftShort; private set => Set(ref _leftShort, value); }
    public bool RightSpaceShort { get => _rightShort; private set => Set(ref _rightShort, value); }
    public bool IsLogOpen { get => _isLogOpen; set => Set(ref _isLogOpen, value); }

    public string CountAll { get; private set; } = "";
    public string CountChanges { get; private set; } = "";
    public string CountToRight { get; private set; } = "";
    public string CountToLeft { get; private set; } = "";
    public string CountDeletes { get; private set; } = "";
    public string CountConflicts { get; private set; } = "";
    public string CountProblems { get; private set; } = "";
    public string PlanSummary { get; private set; } = "";

    // ---------------- commands ----------------

    public ICommand NewJobCommand { get; private set; } = null!;
    public ICommand EditJobCommand { get; private set; } = null!;
    public ICommand CloneJobCommand { get; private set; } = null!;
    public ICommand RenameJobCommand { get; private set; } = null!;
    public ICommand DeleteJobCommand { get; private set; } = null!;
    public ICommand ToggleTagModeCommand { get; private set; } = null!;
    public ICommand TagAllCommand { get; private set; } = null!;
    public ICommand TagNoneCommand { get; private set; } = null!;
    public ICommand DeleteTaggedCommand { get; private set; } = null!;

    private bool _tagMode;

    /// <summary>"Select several jobs" mode: every job shows a tick box.</summary>
    public bool TagMode => _tagMode;

    public int TaggedCount => Jobs.Count(j => j.Tagged);

    public string TaggedText => TaggedCount switch { 0 => "none selected", 1 => "1 selected", var n => $"{n} selected" };

    public void SetTagMode(bool on)
    {
        if (_tagMode == on) return;
        _tagMode = on;
        if (!on) foreach (var j in Jobs) j.Tagged = false;
        Raise(nameof(TagMode));
        CommandManager.InvalidateRequerySuggested();
    }
    public ICommand AnalyzeCommand { get; private set; } = null!;
    public ICommand SyncCommand { get; private set; } = null!;
    public ICommand ApplyChangesCommand { get; private set; } = null!;
    public ICommand DiscardChangesCommand { get; private set; } = null!;
    public ICommand PauseCommand { get; private set; } = null!;
    public ICommand StopCommand { get; private set; } = null!;
    public ICommand ImportCommand { get; private set; } = null!;
    public ICommand ExportCommand { get; private set; } = null!;
    public ICommand OpenLogsCommand { get; private set; } = null!;
    public ICommand UseLeftCommand { get; private set; } = null!;
    public ICommand UseRightCommand { get; private set; } = null!;
    public ICommand SkipCommand { get; private set; } = null!;
    public ICommand OpenLeftCommand { get; private set; } = null!;
    public ICommand OpenRightCommand { get; private set; } = null!;
    public ICommand ClearLogCommand { get; private set; } = null!;

    // ---------------- helpers ----------------

    private void RefreshSides()
    {
        var job = Selected?.Job;
        Raise(nameof(Selected));
        _spaceJob = null;
        if (job is null) { LeftSpace = RightSpace = ""; return; }
        LeftSpace = RightSpace = "checking…";
        ReadFreeSpace();
    }

    private void OpenInExplorer(object? p, Side side)
    {
        if (p is not RowViewModel row || Selected is null) return;
        string root = side == Side.Left ? Selected.Job.LeftPath : Selected.Job.RightPath;
        string full = Path.Combine(root, row.RelPath);
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
    }

    private void OpenLogs()
    {
        string dir = Selected is null ? _paths.LogsDir : Path.Combine(_paths.LogsDir, JobStore.SafeFileName(Selected.Name));
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Log(string message) => _logQueue.Enqueue($"{DateTime.Now:HH:mm:ss}     {message}");

    private string UniqueName(string baseName)
    {
        string name = baseName;
        for (int i = 2; Jobs.Any(j => j.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); i++) name = $"{baseName} {i}";
        return name;
    }

    private static JobDefinition Clone(JobDefinition j) =>
        JsonSerializer.Deserialize<JobDefinition>(JsonSerializer.Serialize(j, JobStore.Json), JobStore.Json)!;

    private static string Plural(int n, string word) => $"{n:N0} {word}{(n == 1 ? "" : "s")}";

    private static string Describe(SyncPlan p) =>
        $"{p.CopyCount(Side.Right):N0} to Right, {p.CopyCount(Side.Left):N0} to Left, {p.MoveCount:N0} renames, " +
        $"{p.DeleteCount:N0} deletes, {p.Conflicts.Count:N0} conflicts ({Fmt.Bytes(p.BytesToCopy)})";

    /// <summary>Keeps only the newest progress report; the UI timer reads it, so worker threads never flood the UI.</summary>
    private sealed class LatestProgress : IProgress<SyncProgress>
    {
        private readonly Action<SyncProgress> _store;
        public LatestProgress(Action<SyncProgress> store) => _store = store;
        public void Report(SyncProgress value) => _store(value);
    }
}
