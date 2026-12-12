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
        ApplySort();
        RefreshRecords();
        RestoreView();
        UpdateSnapshot();

        _scheduler = new JobScheduler(() => _jobSnapshot, RunAutomaticAsync)
        {
            MaxParallel = Settings.MaxParallelJobs,
            Paused = Settings.AutomationPaused,
        };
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
        AnalyzeCommand = new RelayCommand(() => { if (SettlePending(Selected!, "analyze")) _ = AnalyzeAsync(Selected!); }, HasJob);
        SyncCommand = new RelayCommand(() => { if (SettlePending(Selected!, "sync")) _ = SyncAsync(Selected!); }, HasJob);
        ApplyChangesCommand = new RelayCommand(() => { if (Selected is { } j) ApplyChanges(j); }, () => Selected?.HasPendingChanges == true);
        DiscardChangesCommand = new RelayCommand(() => { if (Selected is { } j) DiscardChanges(j); }, () => Selected?.HasPendingChanges == true);
        PauseCommand = new RelayCommand(TogglePause, () => IsBusy);
        StopCommand = new RelayCommand(Stop, () => IsBusy);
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
        DonationWindow.Opened += () =>
        {
            if (Settings.DonationVisited) return;
            Settings.DonationVisited = true;
            Settings.Save(_paths);
            Raise(nameof(DonateGlows));
        };
    }

    // ---------------- About the Developer ----------------

    /// <summary>The header's "About the Developer" button is shown on every 3rd start of the app.</summary>
    public bool ShowDonateButton => Settings.LaunchCount > 0 && Settings.LaunchCount % 3 == 0;

    /// <summary>On every 6th start it also glows now and then, until the donation screen has been opened once.</summary>
    public bool DonateGlows => Settings.LaunchCount > 0 && Settings.LaunchCount % 6 == 0 && !Settings.DonationVisited;

    /// <summary>Preferences → Look: changes and saves the colour mode straight away.</summary>
    public void SetTheme(ThemeChoice choice)
    {
        ClickSound.Play();
        Settings.Theme = choice;
        ThemeManager.Apply(choice);
        Settings.Save(_paths);
    }

    // ---------------- automation ----------------

    public AppSettings Settings { get; private set; }

    public event Action<string, string, bool>? Notify;

    /// <summary>A tray balloon from outside a job (for example "an update is available").</summary>
    public void Announce(string title, string text) => Notify?.Invoke(title, text, false);

    public ICommand SettingsCommand { get; }

    // ---------------- sound effects ----------------

    public bool SoundsEnabled
    {
        get => Settings.SoundsEnabled;
        set
        {
            if (Settings.SoundsEnabled == value) return;
            Settings.SoundsEnabled = value;
            try { Settings.Save(_paths); } catch { /* not important */ }
            if (!value) SoundFx.Stop();
            Raise(nameof(SoundsEnabled)); Raise(nameof(SoundTip));
        }
    }

    public string SoundTip => SoundsEnabled ? "Sound effects are on: click to turn them off (Preferences → Sound FX to choose them)"
                                            : "Sound effects are off: click to turn them on";

    /// <summary>The Updates window and the automatic check save their settings through here.</summary>
    public void SaveUpdateSettings()
    {
        try { Settings.Save(_paths); } catch { /* not important */ }
    }

    public bool NothingRunning => !IsAnythingRunning;

    public void SaveSounds()
    {
        try { Settings.Save(_paths); } catch { /* not important */ }
        Raise(nameof(SoundsEnabled)); Raise(nameof(SoundTip));
    }

    /// <summary>The success sound for a job that finished something cleanly, the error sound for one that didn't.</summary>
    private void PlayResult(bool problem)
    {
        if (!Settings.SoundsEnabled) return;
        SoundFx.Play(problem ? Settings.ErrorSound : Settings.SuccessSound);
    }
    public ICommand DevicesCommand { get; }
    /// <summary>The data folder, for the Device Monitor.</summary>
    public SyncSamurai.Core.AppPaths Paths => _paths;
    public ICommand ToggleAutomationCommand { get; }

    public bool AutomationPaused
    {
        get => Settings.AutomationPaused;
        set
        {
            if (Settings.AutomationPaused == value) return;
            Settings.AutomationPaused = value;
            _scheduler.Paused = value || ServiceActive;
            Settings.Save(_paths);
            Raise(); Raise(nameof(AutomationLabel)); Raise(nameof(TrayText));
            Log(value ? "Automation paused: no job will start by itself." : "Automation resumed.");
            RefreshAutoTexts();
        }
    }

    public string AutomationLabel => ServiceActive ? "Auto: Service" : AutomationPaused ? "Auto: Off" : "Auto: On";

    /// <summary>True while the background service runs the automatic jobs; this window's own scheduler then stays off.</summary>
    public bool ServiceActive
    {
        get => _serviceActive;
        private set
        {
            if (!Set(ref _serviceActive, value)) return;
            _scheduler.Paused = Settings.AutomationPaused || value;
            Raise(nameof(AutomationLabel)); Raise(nameof(TrayText));
            Log(value ? "The background service is running the automatic jobs (this window's scheduler is off)."
                      : "The background service isn't running: this window runs the automatic jobs again.");
            RefreshAutoTexts();
        }
    }

    private void CheckService()
    {
        ServiceActive = ServiceStatus.IsRunning(_paths);
        _ = _receiver.CheckAsync(allowed: !ServiceActive);
        // Runs finished by the service: show them like our own automatic runs.
        foreach (var e in ServiceEvents.ReadSince(_paths, _serviceEventsSeenUtc))
        {
            _serviceEventsSeenUtc = e.TimeUtc;
            var job = Jobs.FirstOrDefault(j => j.Job.Id == e.JobId);
            if (job is not null)
            {
                job.StatusText = $"Service {e.TimeUtc.ToLocalTime():HH:mm}: {e.Summary}";
                job.State = e.Problem ? JobState.Warning : JobState.Ok;
                job.AnalysisIsFresh = false;
            }
            if (!e.NothingToDo || e.Problem) { Log($"[{e.JobName}] service run: {e.Summary}"); PlayResult(e.Problem); }
            if (ShouldNotify(job?.Job, e.NothingToDo, e.Problem)) Notify?.Invoke(e.JobName, e.Summary, e.Problem);
        }
    }

    /// <summary>The job's own notification choice, or the app setting when it says "use the app setting".</summary>
    private bool ShouldNotify(JobDefinition? job, bool nothingToDo, bool problem) => (job?.Notify ?? NotifyChoice.AppDefault) switch
    {
        NotifyChoice.Always => !nothingToDo || problem,
        NotifyChoice.ProblemsOnly => problem,
        NotifyChoice.Never => false,
        _ => Settings.Notify switch
        {
            NotifyLevel.Always => !nothingToDo || problem,
            NotifyLevel.ProblemsOnly => problem,
            _ => false,
        },
    };

    /// <summary>
    /// "Shut down the PC when done": after a job's sync finishes (run by hand or automatically, not stopped), a 60-second
    /// countdown the user can cancel. Not while anything else is still running.
    /// </summary>
    private void MaybeShutDown(JobDefinition job)
    {
        if (!job.ShutdownWhenDone) return;
        if (IsAnythingRunning) { Log($"[{job.Name}] finished, but another job is still running, so the PC stays on."); return; }
        Log($"[{job.Name}] finished: shutting down the computer in 60 seconds unless cancelled.");
        if (ShutdownCountdownWindow.Confirm(job.Name, 60))
        {
            try { Process.Start(new ProcessStartInfo("shutdown.exe", ["/s", "/t", "0"]) { CreateNoWindow = true, UseShellExecute = false }); }
            catch (Exception ex) { Log("Could not shut down: " + ex.Message); }
        }
        else Log("Shutdown cancelled.");
    }

    /// <summary>
    /// Runs the jobs marked "when I sign out or shut down", one after another, before Windows ends the session.
    /// Called from the session-ending event; Windows shows our reason while it waits.
    /// </summary>
    public void RunSignOutJobs(Action<string> showReason)
    {
        if (ServiceActive) return; // the service is still there after sign-out and keeps its own schedule
        var jobs = _jobSnapshot.Where(j => j.Automation.Enabled && j.Automation.OnLogoff).ToList();
        if (jobs.Count == 0 || AutomationPaused) return;
        _cts?.Cancel(); // a manual run would be cut off by sign-out anyway
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        foreach (var job in jobs)
        {
            showReason($"SyncSamurai is syncing '{job.Name}' before you sign out…");
            try
            {
                var report = AutoRunner.Run(_engine, job, "sign-out", limit.Token);
                Log($"[{job.Name}] sign-out run: {report.Summary}");
            }
            catch (Exception ex) { Log($"[{job.Name}] sign-out run failed: {ex.Message}"); }
        }
    }

    public string TrayText
    {
        get
        {
            int auto = _jobSnapshot.Count(j => j.Automation.Enabled && j.Automation.HasAnyTrigger);
            string text = $"SyncSamurai · {auto} automatic job{(auto == 1 ? "" : "s")}";
            if (ServiceActive) text += " · run by the service";
            else if (AutomationPaused) text += " · paused";
            if (_autoRunning > 0 || IsBusy) text += " · syncing…";
            return text;
        }
    }

    public bool IsAnythingRunning => IsBusy || _autoRunning > 0;

    public void RunAutomaticJobsNow()
    {
        int n = 0;
        foreach (var j in _jobSnapshot.Where(j => j.Automation.Enabled))
            if (_scheduler.RunNow(j, "run now")) n++;
        Log(n == 0 ? "No automatic jobs to run (or they're already running)." : $"Started {n} automatic job(s).");
    }

    public void RememberCloseChoice(bool tray, bool dontAsk)
    {
        // The first answer sets the option; later ones are for this time only, unless "don't ask again".
        if (!Settings.CloseChoiceMade || dontAsk) Settings.CloseToTray = tray;
        Settings.CloseChoiceMade = true;
        Settings.SkipCloseWarning |= dontAsk;
        Settings.Save(_paths);
    }

    public void FirstJobOffered()
    {
        Settings.FirstJobOfferPending = false;
        Settings.Save(_paths);
    }

    public void SetupGuideOffered()
    {
        Settings.SetupGuidePending = false;
        Settings.Save(_paths);
    }

    /// <summary>The Windows startup choices made in the quick setup guide.</summary>
    public void ApplyStartup(bool? atSignIn, bool? closeToTray)
    {
        var wanted = Copy(Settings);
        wanted.StartWithWindows = atSignIn ?? StartupRegistration.IsEnabled();
        if (closeToTray is bool tray)
        {
            // Decided here, so closing the window does not ask again.
            wanted.CloseToTray = tray;
            wanted.CloseChoiceMade = true;
            wanted.SkipCloseWarning = true;
        }
        ApplySettings(wanted);
    }

    public bool DeviceBackupsEnabled => SyncSamurai.Receiver.ReceiverConfig.Load(_paths).Enabled;

    public void SetDeviceBackups(bool on)
    {
        var cfg = SyncSamurai.Receiver.ReceiverConfig.Update(_paths, c => c.Enabled = on);
        if (on)
        {
            try { Directory.CreateDirectory(cfg.BackupRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Couldn't create the device backup folder: " + ex.Message); }
        }
        if (!ServiceActive) _ = _receiver.CheckAsync(allowed: true);
        Log(on ? "Mobile & Remote Devices syncing and backing up is on." : "Mobile & Remote Devices syncing and backing up is off.");
    }

    public void OnHiddenToTray()
    {
        if (Settings.TrayHintShown) return;
        Settings.TrayHintShown = true;
        Settings.Save(_paths);
        Notify?.Invoke("SyncSamurai is still running",
            "Automatic jobs keep running from here. Right-click the tray icon to exit.", false);
    }

    public void Shutdown()
    {
        _cts?.Cancel();
        _pauseGate.Set();
        _timer.Stop();
        _serviceTimer.Stop();
        _scheduler.Dispose();
        _receiver.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(6));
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
                text += next.Date == now.Date ? $" · next {next:HH:mm}" : $" · next {next:ddd HH:mm}";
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
        ThemeManager.Apply(Settings.Theme); // shows the saved look again if a different one was only previewed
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
                Log(copy.StartWithWindows ? "SyncSamurai will start with Windows (in the tray)." : "SyncSamurai will no longer start with Windows.");
            }
            catch (Exception ex)
            {
                ThemedBox.Show("Couldn't change the Windows startup setting:\n\n" + ex.Message, "SyncSamurai",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                copy.StartWithWindows = StartupRegistration.IsEnabled();
            }
        }
        copy.DonationVisited |= Settings.DonationVisited; // may have been opened from inside Settings
        copy.LaunchCount = Settings.LaunchCount;
        copy.TrayHintShown |= Settings.TrayHintShown;
        copy.CloseChoiceMade |= Settings.CloseChoiceMade;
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
        ThemeManager.Apply(Settings.Theme);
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

    public ICommand NewJobCommand { get; }
    public ICommand EditJobCommand { get; }
    public ICommand CloneJobCommand { get; }
    public ICommand RenameJobCommand { get; }
    public ICommand DeleteJobCommand { get; }
    public ICommand ToggleTagModeCommand { get; }
    public ICommand TagAllCommand { get; }
    public ICommand TagNoneCommand { get; }
    public ICommand DeleteTaggedCommand { get; }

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
    public ICommand AnalyzeCommand { get; }
    public ICommand SyncCommand { get; }
    public ICommand ApplyChangesCommand { get; }
    public ICommand DiscardChangesCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand UseLeftCommand { get; }
    public ICommand UseRightCommand { get; }
    public ICommand SkipCommand { get; }
    public ICommand OpenLeftCommand { get; }
    public ICommand OpenRightCommand { get; }
    public ICommand ClearLogCommand { get; }

    // ---------------- analyze / sync ----------------

    private async Task<bool> AnalyzeAsync(JobItemViewModel job, bool partOfSync = false)
    {
        if (!partOfSync && !BeginRun(job, "Analyzing")) return false;
        job.State = JobState.Busy;
        job.Activity = JobActivity.Analyzing;
        MarkUsed(job);
        job.StatusText = "Analyzing…";
        Log($"Analyze started: {job.Job}");
        try
        {
            var ct = _cts!.Token;
            var (analysis, rows) = await Task.Run(() =>
            {
                var a = _engine.Analyze(job.Job, ct);
                return (a, RowViewModel.Build(a));
            }, ct);

            job.SetAnalysis(analysis, rows);
            var p = analysis.Plan;
            foreach (var e in analysis.Left.Errors.Concat(analysis.Right.Errors).Take(50)) Log("WARN " + e);
            if (analysis.StateWasReset) Log("Job folders changed since last run: treating this as a first sync (nothing will be deleted).");

            job.StatusText = p.Actions.Count == 0 && p.Conflicts.Count == 0
                ? "In sync"
                : Plural(p.Actions.Count, "change") + ", " + Plural(p.Conflicts.Count, "conflict");
            job.State = p.SafetyBlock is not null || p.Conflicts.Count > 0 ? JobState.Warning
                : p.Actions.Count == 0 ? JobState.Ok : JobState.Idle;
            Log($"Analyze done in {analysis.Elapsed.TotalSeconds:N1}s: {Describe(p)}");
            if (p.SafetyBlock is not null) Log("SAFETY STOP: " + p.SafetyBlock);
            if (Selected == job) { Filter = p.Actions.Count + p.Conflicts.Count > 0 ? RowFilter.Changes : RowFilter.All; ApplyFilter(); }
            RefreshSides();
            return true;
        }
        catch (OperationCanceledException)
        {
            job.StatusText = "Analyze stopped";
            job.State = JobState.Idle;
            Log("Analyze stopped.");
            return false;
        }
        catch (SideUnavailableException ex)
        {
            job.StatusText = "Not connected: " + ex.Side;
            job.State = JobState.Error;
            Log("NOT CONNECTED: " + ex.Message + ". Nothing was changed.");
            return false;
        }
        catch (Exception ex)
        {
            job.StatusText = "Error: " + ex.Message;
            job.State = JobState.Error;
            PlayResult(true);
            Log("ERROR " + ex.Message);
            return false;
        }
        finally
        {
            if (!partOfSync) EndRun();
        }
    }

    private async Task SyncAsync(JobItemViewModel job)
    {
        if (!BeginRun(job, "Syncing")) return;
        bool finished = false; // ran to the end (not stopped): "shut down the PC when done" applies
        try
        {
            if (!job.AnalysisIsFresh && !await AnalyzeAsync(job, partOfSync: true)) return;

            var analysis = job.Analysis!;
            var plan = analysis.Plan;
            if (plan.Actions.Count == 0 && !plan.HasWork)
            {
                Log("Everything is already in sync.");
                finished = true;
                job.StatusText = plan.Conflicts.Count > 0 ? $"{plan.Conflicts.Count} conflicts need a decision" : "In sync";
                return;
            }

            bool force = false;
            if (plan.SafetyBlock is not null)
            {
                var answer = ThemedBox.Show(
                    $"SAFETY STOP\n\n{plan.SafetyBlock}\n\nNothing has been changed. " +
                    "Check both folders first.\n\nSync anyway?",
                    "SyncSamurai", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    Log("Sync cancelled at the safety stop.");
                    return;
                }
                force = true;
            }

            job.State = JobState.Busy;
            job.Activity = JobActivity.Syncing;
            MarkUsed(job);
            job.StatusText = "Syncing…";
            RunTitle = $"Syncing {job.Name}";
            _runClock.Restart();

            using var log = _engine.CreateRunLog(job.Job, line => _logQueue.Enqueue(line));
            var hooks = new ExecutionHooks
            {
                PauseGate = _pauseGate,
                ActionCompleted = (a, o, m) => _outcomeQueue.Enqueue((a, o, m)),
            };
            var progress = new LatestProgress(p => _lastProgress = p);
            var ct = _cts!.Token;
            var result = await Task.Run(() => _engine.Sync(analysis, force, log, progress, ct, hooks));
            job.AnalysisIsFresh = false;
            Pump();

            string summary = $"{result.Copied:N0} copied ({Fmt.Bytes(result.BytesCopied)}), {result.Moved:N0} renamed, " +
                             $"{result.Deleted:N0} deleted, {result.Skipped:N0} skipped, {result.Errors:N0} errors";
            Log((result.Cancelled ? "Sync STOPPED: " : "Sync done: ") + summary + $" in {Fmt.Duration(result.Elapsed)}");
            job.StatusText = result.Cancelled ? "Stopped" : $"Synced {DateTime.Now:HH:mm}: {result.Copied + result.Moved + result.Deleted:N0} changes";
            job.State = result.Errors > 0 ? JobState.Error
                : result.Cancelled || result.Skipped > 0 || plan.Conflicts.Count > 0 ? JobState.Warning
                : JobState.Ok;
            if (plan.Conflicts.Count > 0) Log($"{plan.Conflicts.Count} conflicts were left alone: open the Conflicts filter to choose a side.");
            RecountAndRefilter();
            RefreshSides();
            finished = !result.Cancelled;
            if (!result.Cancelled) PlayResult(result.Errors > 0);
        }
        catch (OperationCanceledException)
        {
            Log("Sync stopped.");
            job.StatusText = "Stopped";
            job.State = JobState.Warning;
        }
        catch (Exception ex)
        {
            Log("ERROR " + ex.Message);
            job.StatusText = "Error: " + ex.Message;
            job.State = JobState.Error;
            PlayResult(true);
        }
        finally
        {
            EndRun();
        }
        if (finished) MaybeShutDown(job.Job);
    }

    private bool BeginRun(JobItemViewModel job, string title)
    {
        if (!_scheduler.TryClaim(job.Job.Id))
        {
            ThemedBox.Show($"'{job.Name}' is running automatically right now. Try again when it has finished.",
                "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        _claimedJobId = job.Job.Id;
        _runningJob = job;
        _cts = new CancellationTokenSource();
        _pauseGate.Set();
        IsPaused = false;
        _lastProgress = null;
        Percent = 0;
        ProgressText = "";
        SpeedText = "";
        RunTitle = $"{title} {job.Name}";
        _runClock.Restart();
        IsBusy = true;
        IsLogOpen = true;
        Raise(nameof(TrayText));
        return true;
    }

    private void EndRun()
    {
        if (_claimedJobId is { } id) _scheduler.Release(id);
        _claimedJobId = null;
        _runClock.Stop();
        Pump();
        IsBusy = false;
        IsPaused = false;
        _pauseGate.Set();
        AfterRun();
        RunTitle = "";
        StatusBar = "Ready";
        _cts?.Dispose();
        _cts = null;
        Raise(nameof(TrayText));
    }

    private void TogglePause()
    {
        if (IsPaused) { _pauseGate.Set(); IsPaused = false; Log("Resumed."); }
        else { _pauseGate.Reset(); IsPaused = true; Log("Paused: files already being copied will finish first."); }
    }

    private void Stop()
    {
        _cts?.Cancel();
        _pauseGate.Set();
        Log("Stopping…");
    }

    /// <summary>Moves queued log lines and per-file outcomes onto the UI, and refreshes progress (5x a second).</summary>
    private void Pump()
    {
        int n = 0;
        while (n++ < 2000 && _logQueue.TryDequeue(out var line)) LogLines.Add(line);
        while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);

        bool any = false;
        while (_outcomeQueue.TryDequeue(out var o))
        {
            any = true;
            _runningJob?.FindRow(o.Action.RelPath)?.SetOutcome(o.Outcome, o.Message);
            if (o.Action.FromRelPath is { } from) _runningJob?.FindRow(from)?.SetOutcome(o.Outcome, o.Message);
        }
        if (any) RecountProblems();
        if (++_pumpCount % 25 == 0) { RefreshAutoTexts(); RefreshRecords(); CheckConnections(); } // every ~5 s
        UpdateSignals.SetBusy(IsAnythingRunning);      // lets Setup see a running job before an update

        if (!IsBusy) return;
        var t = _runClock.Elapsed;
        if (_lastProgress is { } p)
        {
            Percent = p.Total == 0 ? 100 : p.Done * 100.0 / p.Total;
            ProgressText = $"{p.Done:N0} of {p.Total:N0} items · {Fmt.Bytes(p.BytesDone)} of {Fmt.Bytes(p.BytesTotal)}";
            double secs = Math.Max(0.5, t.TotalSeconds);
            double rate = p.BytesDone / secs;
            string eta = rate > 0 && p.BytesTotal > p.BytesDone
                ? Fmt.Duration(TimeSpan.FromSeconds((p.BytesTotal - p.BytesDone) / rate))
                : "—";
            SpeedText = $"{Fmt.Bytes((long)rate)}/s · elapsed {Fmt.Duration(t)} · left {eta}";
            StatusBar = IsPaused ? "Paused" : p.Current is null ? "Working…" : $"Copying: {p.Current}";
        }
        else
        {
            SpeedText = $"elapsed {Fmt.Duration(t)}";
            StatusBar = IsPaused ? "Paused" : RunTitle + "…";
        }
    }

    // ---------------- per-file decisions ----------------

    private void Override(object? param, OverrideChoice choice)
    {
        if (Selected?.Analysis is not { } analysis || param is not IList items) return;
        var rows = items.OfType<RowViewModel>().ToList();
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            // A detected move spans two rows; refresh both.
            var related = analysis.Plan.Actions.FirstOrDefault(a =>
                a.RelPath.Equals(row.RelPath, StringComparison.OrdinalIgnoreCase)
                || (a.FromRelPath?.Equals(row.RelPath, StringComparison.OrdinalIgnoreCase) ?? false));
            if (related?.FromRelPath is { } from) { touched.Add(from); touched.Add(related.RelPath); }

            PlanEditor.Override(analysis.Plan, row.RelPath, choice, row.Left, row.Right);
            touched.Add(row.RelPath);
        }
        Selected.RefreshRows(touched);
        string what = choice switch
        {
            OverrideChoice.UseLeft => "use the Left version",
            OverrideChoice.UseRight => "use the Right version",
            _ => "skip this time",
        };
        Log($"{rows.Count} item(s) set to: {what}");
        RecountAndRefilter(keepList: true);
    }

    // ---------------- filtering ----------------

    private void ApplyFilter()
    {
        var job = Selected;
        if (job is null) { VisibleRows = new List<RowViewModel>(); RecountAndRefilter(keepList: true); return; }
        string q = _search.Trim();
        var list = job.Rows.Where(r => r.Matches(_filter)
                                       && (q.Length == 0 || r.RelPath.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        VisibleRows = Arrange(job, list);
        RecountAndRefilter(keepList: true);
    }

    private void RecountAndRefilter(bool keepList = false)
    {
        var rows = Selected?.Rows ?? new List<RowViewModel>();
        string C(RowFilter f) => rows.Count(r => r.Matches(f)).ToString("N0");
        CountAll = rows.Count.ToString("N0");
        CountChanges = C(RowFilter.Changes);
        CountToRight = C(RowFilter.ToRight);
        CountToLeft = C(RowFilter.ToLeft);
        CountDeletes = C(RowFilter.Deletes);
        CountConflicts = C(RowFilter.Conflicts);
        CountProblems = C(RowFilter.Problems);
        CountDone = C(RowFilter.Done);
        CountEqual = C(RowFilter.Equal);
        Raise(nameof(CountDone)); Raise(nameof(CountEqual));
        PlanSummary = Selected?.Analysis is { } a
            ? $"{Fmt.Bytes(a.Plan.BytesToCopy)} to copy" + (Selected.AnalysisIsFresh ? "" : " · results of last sync")
            : Selected is { ResultsUtc: { } when, Record: { } record }
                ? $"Results from {when.ToLocalTime():g} · {record.Summary}"
                : "Press Analyze to compare the two sides";
        foreach (var name in new[] { nameof(CountAll), nameof(CountChanges), nameof(CountToRight), nameof(CountToLeft),
                     nameof(CountDeletes), nameof(CountConflicts), nameof(CountProblems), nameof(PlanSummary) })
            Raise(name);
        if (!keepList) ApplyFilter();
    }

    private void RecountProblems()
    {
        var rows = Selected?.Rows;
        if (rows is null) return;
        CountProblems = rows.Count(r => r.HasProblem).ToString("N0");
        Raise(nameof(CountProblems));
    }

    // ---------------- job management ----------------

    private void NewJob()
    {
        var job = new JobDefinition { Name = UniqueName("New Job"), Filters = Settings.DefaultFilters.Clone() };
        var wizard = NewJobWindow.Ask(job, Jobs.Select(j => j.Name));
        if (wizard == NewJobWindow.Result.Cancel) return;
        if (wizard == NewJobWindow.Result.MoreOptions && !JobEditorWindow.Edit(job, Jobs.Select(j => j.Name), isNew: true)) return;
        _store.Save(job);
        var vm = new JobItemViewModel(job);
        Jobs.Add(vm);
        Raise(nameof(HasJobs));
        UpdateSnapshot();
        RefreshAutoTexts();
        Log($"Created job '{job.Name}'.");
        ShowJob(vm);
    }

    private bool GuardAutoRunning(JobItemViewModel vm)
    {
        if (!_scheduler.IsActive(vm.Job.Id)) return false;
        ThemedBox.Show($"'{vm.Name}' is running automatically right now. Try again when it has finished.",
            "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    /// <summary>Opens a folder of a job in Explorer (right-click menu). Label paths are resolved first.</summary>
    public void OpenJobFolder(JobItemViewModel vm, bool left)
    {
        string path = left ? vm.Job.LeftPath : vm.Job.RightPath;
        string real = VolumePath.TryResolve(path) ?? path;
        if (!Directory.Exists(real))
        {
            ThemedBox.Show($"That folder can't be reached right now:\n{path}", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{real}\"") { UseShellExecute = true });
    }

    /// <summary>
    /// "Change folder" on the main screen (and in the right-click menu): pick a new Left or Right folder for an existing job,
    /// by browsing or by typing/pasting a path (\\NAS\Share\Folder, [LABEL]:\Folder). Held until Apply Changes, with the usual checks.
    /// </summary>
    public void ChangeFolder(JobItemViewModel vm, bool left, bool typePath)
    {
        string side = left ? "Left" : "Right";
        string current = left ? vm.Shown.LeftPath : vm.Shown.RightPath;
        string other = left ? vm.Shown.RightPath : vm.Shown.LeftPath;
        string? Check(string p) => JobRules.CheckFolders(left ? p : other, left ? other : p);

        string? chosen;
        if (typePath)
        {
            chosen = TextPrompt.Ask(null, $"Change {side} folder",
                $"Type or paste the new {side} folder for '{vm.Name}'.\n\n" +
                @"Examples: D:\Photos, \\NAS\Share\Photos, or [DRIVELABEL]:\Photos for a USB drive found by its label, whatever its letter.",
                current, "Change", p => Check(JobRules.CleanPath(p)));
            if (chosen is null) return;
            chosen = JobRules.CleanPath(chosen);
        }
        else
        {
            string? real = VolumePath.TryResolve(current);
            string? browsed = FolderBrowserWindow.Choose(Application.Current.MainWindow, $"Choose the {side} folder for '{vm.Name}'",
                real is not null && Directory.Exists(real) ? real : "");
            if (browsed is null) return;
            chosen = KeepLabelStyle(current, JobRules.CleanPath(browsed));
            if (Check(chosen) is { } problem)
            {
                ThemedBox.Show(problem, $"Change {side} folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        if (chosen.Equals(current, StringComparison.OrdinalIgnoreCase)) return;

        if (!(VolumePath.TryResolve(chosen) is { } now && Directory.Exists(now)) &&
            ThemedBox.Show($"That folder can't be reached right now:\n{chosen}\n\n" +
                            "That's fine if it's a drive that isn't plugged in or a NAS that's offline: SyncSamurai will wait until " +
                            "it's available. Use it anyway?", $"Change {side} folder", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
            return;

        string saved = left ? vm.Job.LeftPath : vm.Job.RightPath;
        if (ChangeJob(vm, $"{side} folder: {saved} → {chosen}",
                j => { if (left) j.LeftPath = chosen; else j.RightPath = chosen; }))
            ShowJob(vm);
    }

    /// <summary>Opens the folder tree of one side of the job; the unticked folders become exclude rules (staged like other changes).</summary>
    public void ChooseFolders(JobItemViewModel vm, bool left)
    {
        string side = left ? "Left" : "Right";
        string path = left ? vm.Shown.LeftPath : vm.Shown.RightPath;
        string? real = string.IsNullOrWhiteSpace(path) ? null : VolumePath.TryResolve(path) ?? path;
        if (real is null || !Directory.Exists(real))
        {
            ThemedBox.Show($"The {side} folder can't be reached right now:\n{path}\n\nConnect it first, then choose its folders.",
                "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var result = FolderPickerWindow.Choose(Application.Current.MainWindow, $"{side}: {path}", real, vm.Shown.Filters.Exclude, vm.Shown.Filters.ExcludeHidden);
        if (result is null) return;
        var (picked, skipHidden) = result.Value;
        var before = FolderRules.Excluded(vm.Shown.Filters.Exclude);
        if (before.SetEquals(picked) && skipHidden == vm.Shown.Filters.ExcludeHidden) return;
        string now = picked.Count == 0 ? "all folders included" : picked.Count == 1 ? "1 folder left out" : $"{picked.Count} folders left out";
        if (skipHidden != vm.Shown.Filters.ExcludeHidden) now += skipHidden ? ", hidden items left out" : ", hidden items included";
        if (ChangeJob(vm, "Folders: " + now, j => { j.Filters.Exclude = FolderRules.Merge(j.Filters.Exclude, picked); j.Filters.ExcludeHidden = skipHidden; }))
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
            string label = new DriveInfo(root).VolumeLabel;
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
                            "Turn those off in Job Options first.", "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            ThemedBox.Show($"'{vm.Name}' is busy right now. Apply the changes when it has finished.", "SyncSamurai",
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
            ThemedBox.Show($"'{vm.Name}' is busy right now. Rename it when it has finished.", "SyncSamurai",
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
    public void DeleteJobs(IReadOnlyList<JobItemViewModel> items)
    {
        if (items.Count == 0) return;
        if (IsBusy)
        {
            ThemedBox.Show("A sync is running right now. Delete jobs when it has finished.", "SyncSamurai",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var skipped = items.Where(v => _scheduler.IsActive(v.Job.Id)).ToList();
        if (skipped.Count > 0)
        {
            ThemedBox.Show("These jobs are running automatically right now, so they can't be deleted yet:\n\n" +
                string.Join("\n", skipped.Select(v => "•  " + v.Name)) + "\n\nTry again when they have finished.",
                "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Information);
            items = items.Except(skipped).ToList();
            if (items.Count == 0) return;
        }
        var choice = DeleteJobsWindow.Ask(items.Select(v => v.Job).ToList(), _paths);
        if (choice is null) return;

        int problems = 0;
        foreach (var vm in items)
        {
            var job = vm.Job;
            _store.Delete(job.Name);
            foreach (var f in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(_paths.StateDb(job) + f); } catch { /* not important */ }
            }
            if (choice.Logs) problems += JobCleanup.DeleteLogs(_paths, job);
            if (choice.History) problems += JobCleanup.DeleteHistory(job);
            Settings.JobLastUsedUtc.Remove(job.Id);
            RunRecords.Delete(_paths, job.Id);
            int i = Jobs.IndexOf(vm);
            Jobs.Remove(vm);
            if (Selected == vm || Selected is null) Selected = Jobs.Count == 0 ? null : Jobs[Math.Min(i, Jobs.Count - 1)];
            Log($"Deleted job '{vm.Name}'" + (choice.Logs ? ", its logs" : "") + (choice.History ? " and its saved history" : "") + ".");
        }
        try { Settings.Save(_paths); } catch { /* not important */ }
        if (Jobs.Count == 0) SetTagMode(false);
        Raise(nameof(HasJobs));
        Raise(nameof(TaggedCount));
        Raise(nameof(TaggedText));
        UpdateSnapshot();
        if (problems > 0)
            ThemedBox.Show($"{problems} item(s) couldn't be deleted (a file may be in use). The jobs themselves were deleted.",
                "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Deletes only the logs and/or saved history of a job that is kept (from its Job Options).</summary>
    public void CleanJob(JobDefinition job, bool logs, bool history)
    {
        int problems = 0;
        if (logs) problems += JobCleanup.DeleteLogs(_paths, job);
        if (history) problems += JobCleanup.DeleteHistory(job);
        Log($"Cleaned up '{job.Name}': " + (logs ? "logs " : "") + (history ? "saved history" : "") + (problems > 0 ? $" ({problems} could not be deleted)" : ""));
    }

    public AppPaths DataPaths => _paths;

    private void Export()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export jobs",
            FileName = $"SyncSamurai-jobs-{DateTime.Now:yyyy-MM-dd}.json",
            Filter = "SyncSamurai jobs (*.json)|*.json",
        };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(Jobs.Select(j => j.Job).ToList(), JobStore.Json));
        Log($"Exported {Jobs.Count} job(s) to {dlg.FileName}");
    }

    private void Import()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import jobs",
            Filter = "SyncSamurai or GoodSync jobs (*.json;*.tix)|*.json;*.tix|SyncSamurai jobs (*.json)|*.json|" +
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
            ThemedBox.Show("That file couldn't be imported:\n\n" + ex.Message, "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportGoodSync(string file)
    {
        List<JobDefinition> saved;
        try { saved = Views.GoodSyncImportWindow.Run(Application.Current.MainWindow, file, _store); }
        catch (Exception ex)
        {
            ThemedBox.Show("That GoodSync file couldn't be read:\n\n" + ex.Message, "SyncSamurai", MessageBoxButton.OK, MessageBoxImage.Warning);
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

    // ---------------- helpers ----------------

    private void RefreshSides()
    {
        var job = Selected?.Job;
        Raise(nameof(Selected));
        if (job is null) { LeftSpace = RightSpace = ""; return; }
        LeftSpace = RightSpace = "checking…";
        string l = job.LeftPath, r = job.RightPath;
        Task.Run(() => (DiskSpace.Get(l), DiskSpace.Get(r))).ContinueWith(t =>
        {
            if (Selected?.Job != job) return;
            LeftSpace = SpaceText(t.Result.Item1);
            RightSpace = SpaceText(t.Result.Item2);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static string SpaceText((long Free, long Total)? s) =>
        s is { } v ? $"{Fmt.Bytes(v.Free)} free of {Fmt.Bytes(v.Total)}" : "not connected";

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
