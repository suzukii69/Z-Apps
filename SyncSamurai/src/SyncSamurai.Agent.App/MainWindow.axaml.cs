using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SyncSamurai.Protocol;

namespace SyncSamurai.AgentApp;

public sealed partial class MainWindow : Window
{
    private readonly App _app;
    private readonly AgentLink _link;
    private readonly Dictionary<int, FileRow> _byId = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Queue<(double Seconds, long Bytes)> _samples = new();
    private AgentState? _state;
    private RunView? _run;
    private string _runId = "", _selected = "", _jobsShown = "", _logShown = "";
    private long _seq, _noticeSeen = -1;
    private int _ticks;
    private bool _busy, _offeredImport;
    private FileRow? _current;
    private readonly ActiveJobView _activeJob;
    private SettingsWindow? _settings;

    public MainWindow() : this((App)Avalonia.Application.Current!) { }   // for the XAML previewer

    public MainWindow(App app)
    {
        _app = app;
        _link = app.Link;
        InitializeComponent();
        Title = App.Title;
        ShowLogo();
        VersionText.Text = "v" + App.Version;
        _activeJob = new ActiveJobView(Files, KeepInViewBox, ColumnsButton);
        StartFileList();
        KeepInViewBox.IsCheckedChanged += (_, _) => { LayOut(); Follow(); };
        NameBox.Text = Environment.MachineName;
        var fit = Scroll.Fit(RightScroll, RightPane, 700, () => LogPanel.IsExpanded ? 730 : 570);
        LogPanel.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) fit(); };
        JobList.AddHandler(ContextRequestedEvent, JobList_ContextRequested);
        TotalBar.AddHandler(ContextRequestedEvent, Bar_ContextRequested);
        _timer.Tick += async (_, _) => await Tick();
        Render();
    }

    /// <summary>On a small or heavily scaled screen the normal size would put the bottom of the window out of reach.</summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        double width = screen.WorkingArea.Width / screen.Scaling, height = screen.WorkingArea.Height / screen.Scaling - 40; // title bar
        if (Width <= width && Height <= height) return;
        (MinWidth, MinHeight) = (Math.Min(MinWidth, width), Math.Min(MinHeight, height));
        (Width, Height) = (Math.Min(Width, width), Math.Min(Height, height));
        Position = screen.WorkingArea.Position;
    }

    public void Start()
    {
        _timer.Start();
        _ = Tick();
    }

    // ---------------- keeping up to date ----------------

    private async Task Tick()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            _ticks++;
            if (_state is null || _ticks % 4 == 0 || (_state.Running && _ticks % 2 == 0))
            {
                _state = await _link.GetAsync<AgentState>("/api/state");
                Render();
                await TakeNotices();
                if (Program.ShowSettings)
                {
                    Program.ShowSettings = false;
                    OpenSettings("NotifySection");
                }
            }
            else if (_ticks % 2 == 0) await TakeNotices();
            if (_state.Paired) await TakeRun();
            Follow();
            ErrorBanner.IsVisible = false;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or IOException or System.Text.Json.JsonException)
        {
            ErrorText.Text = "The background agent isn't answering. Starting it again…  (" + ex.Message + ")";
            ErrorBanner.IsVisible = true;
            _state = null;
            if (_ticks % 20 == 1) AgentLink.StartAgent();
        }
        finally { _busy = false; }
    }

    private async Task TakeRun()
    {
        for (int round = 0; round < 10; round++)
        {
            var run = await _link.GetAsync<RunView>($"/api/run?run={_runId}&since={_seq}");
            ShowRun(run);
            if (run.Items.Count < 2000) break;
        }
    }

    private async Task TakeNotices()
    {
        if (_state is null) return;
        // Whatever happened before this program started is old news.
        if (_noticeSeen < 0 || _state.LastNotice < _noticeSeen) { _noticeSeen = _state.LastNotice; return; }
        if (_state.LastNotice == _noticeSeen) return;
        foreach (var n in await _link.GetAsync<List<Notice>>($"/api/notices?after={_noticeSeen}"))
        {
            _noticeSeen = n.Id;
            bool wanted = n.Kind == "important" || _state.Notify == "all" || _state.Notify == "problems" && n.Kind == "problem";
            if (wanted && _app.WindowOutOfView) _app.Bubble(n.Title, n.Text);
        }
    }

    // ---------------- drawing ----------------

    private Resource? Selected => _state?.Resources.FirstOrDefault(r => r.Name == _selected);

    private void Render()
    {
        var s = _state;
        bool paired = s?.Paired == true;
        PairView.IsVisible = s is not null && !paired;
        JobView.IsVisible = paired;
        bool running = s?.Running == true;
        BackupButton.IsEnabled = paired && !running;
        PauseButton.IsEnabled = StopButton.IsEnabled = running;
        PauseButton.Content = _run?.Paused == true ? "Resume" : "Pause";
        AutoButton.IsEnabled = s is not null;
        AutoButton.Content = s?.AutomationPaused == true ? "⏸ Auto: Off" : "⏱ Auto: On";
        AutoButton.Classes.Set("attn", s?.AutomationPaused == true);
        RestoreButton.IsEnabled = paired;
        SettingsButton.IsEnabled = s is not null;
        PowerBanner.IsVisible = s is { PowerPending.Length: > 0 };
        if (PowerBanner.IsVisible)
            PowerText.Text = $"Backup complete. This computer will {(s!.PowerPending == "restart" ? "restart" : "shut down")} in {s.PowerSeconds} seconds.";
        if (s is null) { StatusText.Text = "Connecting to the background agent…"; return; }

        if (!paired)
        {
            if (string.IsNullOrEmpty(ServerBox.Text) && s.Server.Length > 0) ServerBox.Text = s.Server;
            StatusText.Text = "Not connected to a PC yet.";
            return;
        }

        RenderJobs(s);
        RenderSides(s);
        string log = string.Join("\n", s.Log);
        if (log != _logShown)
        {
            _logShown = log;
            LogList.ItemsSource = s.Log;
            if (s.Log.Count > 0) LogList.ScrollIntoView(s.Log[^1]);
        }
        StatusText.Text = $"Connected to {s.ServerName} ({s.Server}), certificate {s.Fingerprint}  ·  Last backup: " +
                          (s.LastRun is { Length: > 0 } last ? $"{last}, {s.LastResult}" : "not yet") +
                          (running ? "" : s.AutomationPaused ? "  ·  Automatic jobs are paused" : s.NextRun.Length == 0 ? "" : $"  ·  Next backup: {s.NextRun}") +
                          (s.Changed.Count > 0 ? "  ·  Changed since then: " + string.Join(", ", s.Changed) : "");
        if (!_offeredImport && s.Resources.Count == 0 && IsVisible) _ = OfferImport();
    }

    private sealed record JobEntry(string Name, string Label, int Targets = 1, bool Busy = false)
    {
        public override string ToString() => Label;
    }

    /// <summary>A multi-target job is marked with the fan-out icon and the number of places it goes to.</summary>
    private static readonly Avalonia.Controls.Templates.FuncDataTemplate<JobEntry> JobRow = new((e, _) =>
    {
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        if (e is null) return row;
        // On white pills, so the mark reads on the red of a selected row too.
        if (e.Targets > 1) row.Children.Add(Pill(TargetsWindow.FanOut()));
        // A job at work swaps its still arrow for the spinning green pair.
        string text = e.Label;
        if (e.Busy)
        {
            row.Children.Add(new ChaseArrows());
            if (text.Length > 3 && "→←⇆☰".Contains(text[0])) text = text[3..];
        }
        row.Children.Add(new TextBlock { Text = text });
        if (e.Targets > 1) row.Children.Add(Pill(new TextBlock { Text = $"×{e.Targets}", FontSize = 11, FontWeight = Avalonia.Media.FontWeight.Bold, Foreground = Avalonia.Media.Brush.Parse("#C026D3") }));
        return row;
    });

    /// <summary>The jobs at work right now.</summary>
    private HashSet<string> Busy()
    {
        var busy = new HashSet<string>();
        if (_run is not { State: BackupProgress.Running, Paused: false }) return busy;
        foreach (var j in _run.Jobs)
            if (j.State is JobProgress.Scanning or JobProgress.Sending) busy.Add(j.Name);
        foreach (var r in _rows)
            if (r.IsCopying) busy.Add(r.Job);
        return busy;
    }

    private static Border Pill(Control inside) => new()
    {
        Child = inside, Background = Avalonia.Media.Brushes.White, CornerRadius = new Avalonia.CornerRadius(4),
        Padding = new Avalonia.Thickness(3, 1), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
    };

    private void RenderJobs(AgentState s)
    {
        var busy = Busy();
        string key = string.Join("|", s.Resources.Select(r => r.Name + r.Enabled + r.Type + r.ExtraTargets.Count + busy.Contains(r.Name))) + s.AutomationPaused + busy.Count;
        JobList.ItemTemplate = JobRow;
        if (key != _jobsShown)
        {
            _jobsShown = key;
            var entries = new List<JobEntry> { new("", "☰  All Jobs", Busy: busy.Count > 0) };
            entries.AddRange(s.Resources.Select(r => new JobEntry(r.Name,
                $"{(r.ExtraTargets.Count > 0 ? "" : r.Type == "twoway" ? "⇆  " : r.Type == "todevice" ? "←  " : "→  ")}{r.Name}{(r.Enabled ? "" : "  (paused)")}",
                1 + r.ExtraTargets.Count, busy.Contains(r.Name))));
            JobList.ItemsSource = entries;
            JobList.SelectedItem = entries.FirstOrDefault(e => e.Name == _selected) ?? entries[0];
        }
        var add = new List<MenuItem>();
        foreach (var sug in s.Suggestions.Where(x => s.Resources.All(r => r.Path != x.Path)))
        {
            var item = new MenuItem { Header = $"{sug.Name}   ({sug.Path})" };
            item.Click += async (_, _) => await AddFolder(sug.Name, sug.Path, sug.Kind);
            add.Add(item);
        }
        var other = new MenuItem { Header = "Choose another folder…" };
        other.Click += async (_, _) => await ChooseFolder();
        add.Add(other);
        // Only rebuilt while the menu is closed, so it doesn't jump under the pointer.
        if (AddButton.Flyout is MenuFlyout { IsOpen: false } menu)
        {
            menu.Items.Clear();
            foreach (var m in add) menu.Items.Add(m);
        }
    }

    private void RenderSides(AgentState s)
    {
        var job = Selected;
        JobCard.IsVisible = job is not null;
        LeftPath.Text = job?.Path ?? $"{s.Resources.Count(r => r.Enabled)} folder(s) on {s.DeviceName}";
        ToolTip.SetTip(LeftPath, job?.Path);
        int more = job?.ExtraTargets.Count ?? 0;
        RightPath.Text = job is null ? s.ServerName : $"{s.ServerName} · {job.Name}" + (more > 0 ? $"  + {more} more target{(more == 1 ? "" : "s")}" : "");
        ToolTip.SetTip(RightPath, more > 0 ? string.Join("\n", job!.ExtraTargets.Prepend(s.ServerName)) : null);
        TargetsButton.IsVisible = job is { Type: "" };
        ArrowGlyph.Text = job?.Type == "twoway" ? "⇆" : job?.Type == "todevice" ? "←" : "→";
        ArrowText.Text = job?.Type == "twoway" ? "Two-way sync" : job?.Type == "todevice" ? "PC to this computer" : "Backup to the PC";
        LeftSpace.Text = "";
        try
        {
            string? path = job?.Path ?? s.Resources.FirstOrDefault()?.Path;
            if (path is { Length: > 0 } && Path.GetPathRoot(path) is { Length: > 0 } root && OperatingSystem.IsWindows())
            {
                var d = new DriveInfo(root);
                if (d.IsReady) LeftSpace.Text = $"{Text.Bytes(d.AvailableFreeSpace)} free of {Text.Bytes(d.TotalSize)}";
            }
            else if (path is { Length: > 0 } && Directory.Exists(path))
            {
                var d = new DriveInfo(path);
                LeftSpace.Text = $"{Text.Bytes(d.AvailableFreeSpace)} free of {Text.Bytes(d.TotalSize)}";
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        if (job is null) return;
        JobSummary.Text = Summary(s, job) + (s.AutomationPaused ? " · all automatic jobs are paused" : "");
        JobBackupButton.IsEnabled = job.Enabled && !s.Running;
    }

    /// <summary>A job's settings in one line.</summary>
    private static string Summary(AgentState s, Resource job)
    {
        bool own = job.ScheduleUnit.Length > 0;
        var auto = job.Auto ?? new();
        string unit = own ? job.ScheduleUnit : s.ScheduleUnit;
        var parts = new List<string>();
        if (!job.Enabled) parts.Add("Paused: not backed up");
        else if (auto.Off) parts.Add("Backed up only when you start it");
        else
        {
            var more = auto.Describe().ToList();
            if (unit != "none" || more.Count == 0)
                parts.Add("Backs up " + SettingsWindow.Describe(unit, own ? job.ScheduleEvery : s.ScheduleEvery) + (own ? "" : " (as for all jobs)"));
            else parts.Add("Backs up");
            parts.AddRange(more);
            if (job.WatchChanges ?? s.WatchChanges) parts.Add("syncs when files change");
        }
        if ((job.SpeedLimitKBps ?? s.SpeedLimitKBps) is > 0 and var limit) parts.Add($"at most {limit:N0} KB/s");
        if (job.MirrorDeletes) parts.Add("mirrors deletes");
        if (job.Exclude.Count > 0) parts.Add("leaves out " + string.Join(", ", job.Exclude));
        string then = job.AfterBackup.Length > 0 ? job.AfterBackup : s.AfterBackup;
        if (then is "shutdown" or "restart") parts.Add(then == "shutdown" ? "then shuts the computer down" : "then restarts the computer");
        return string.Join(" · ", parts);
    }

    public static void Attention(Button button, bool on, string label)
    {
        button.Classes.Set("attn", on);
        button.Content = on ? "● Save changes" : label;
        button.IsEnabled = on;
    }

    private void ShowRun(RunView run)
    {
        if (run.RunId != _runId)
        {
            _runId = run.RunId;
            _rows.Clear();
            _byId.Clear();
            _headers.Clear();
            _lines.Clear();
            _current = null;
            _samples.Clear();
        }
        bool changed = false, ran = _run?.State == BackupProgress.Running;
        _run = run;
        _seq = run.Seq;
        foreach (var item in run.Items.OrderBy(i => i.Id))   // listed in the order the files were planned
        {
            if (_byId.TryGetValue(item.Id, out var row))
            {
                if (row.State != item.State) changed = true;
                row.Apply(item);
            }
            else
            {
                row = new FileRow(item);
                _byId[item.Id] = row;
                _rows.Add(row);
                changed = true;
            }
            if (row.IsCopying) _current = row;
        }
        // A new or finished file changes the tree; so does the end of the run, which puts everything back in its own order.
        if (changed || ran != (run.State == BackupProgress.Running)) _stale = true;
        Follow();
        if (_state is not null) RenderJobs(_state);
        EmptyText.IsVisible = _lines.Count == 0;
        EmptyText.Text = _rows.Count > 0 ? "No files match."
            : _state?.Running == true ? "Comparing this computer with the PC…"
            : run.RunId.Length > 0 ? "Everything was already up to date: nothing needed copying."
            : "Press “Back up now”. The files being copied appear here with their progress.";

        ProgressCard.IsVisible = run.RunId.Length > 0;
        if (!ProgressCard.IsVisible) return;
        long total = run.Jobs.Sum(j => j.BytesToSend), sent = Math.Min(total, run.Jobs.Sum(j => j.BytesSent));
        int files = run.Jobs.Sum(j => j.FilesToSend), done = run.Jobs.Sum(j => j.FilesSent), errors = run.Jobs.Sum(j => j.Errors);
        bool running = run.State == BackupProgress.Running;
        double percent = total > 0 ? sent * 100.0 / total : files > 0 ? done * 100.0 / files : running ? 0 : 100;
        TotalBar.Value = percent;
        RunTitle.Text = !running ? (run.State == BackupProgress.Failed ? "Stopped early" : "Finished") : run.Paused ? "Paused" : "Backing up";
        ProgressText.Text = $"{Math.Floor(percent):0}% · {done:N0} of {files:N0} items · {Text.Bytes(sent)} of {Text.Bytes(total)}" + (errors > 0 ? $" · {errors} failed" : "");
        double secs = Math.Max(0.5, run.ElapsedMs / 1000.0), average = sent / secs;
        var elapsed = TimeSpan.FromMilliseconds(run.ElapsedMs);
        if (running)
        {
            _samples.Enqueue((secs, sent));
            while (_samples.Count > 2 && secs - _samples.Peek().Seconds > 4) _samples.Dequeue();
            var (since, before) = _samples.Peek();
            double current = secs - since < 0.5 ? average : Math.Max(0, sent - before) / (secs - since);
            string eta = average > 0 && total > sent ? Text.Duration(TimeSpan.FromSeconds((total - sent) / average)) : "—";
            SpeedText.Text = $"elapsed {Text.Duration(elapsed)} · remaining {eta} · current {Text.Bytes((long)current)}/s · average {Text.Bytes((long)average)}/s";
        }
        else SpeedText.Text = $"elapsed {Text.Duration(elapsed)} · average {Text.Bytes((long)average)}/s";
        CurrentText.Text = running ? run.Current : run.Message;
        RightSpace.Text = running && total > sent ? $"Required: {Text.Bytes(total - sent)}" : "";
    }

    private void JobList_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (JobList.SelectedItem is not JobEntry entry || entry.Name == _selected) return;
        _selected = entry.Name;
        if (_state is not null) RenderSides(_state);
        Filter_Changed(null, new RoutedEventArgs());
    }

    // ---------------- actions ----------------

    /// <summary>Does something with the background agent and says so if it can't.</summary>
    public async Task<bool> Try(Func<Task> what)
    {
        try
        {
            await what();
            _ticks = 3;    // look again straight away
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or IOException)
        {
            _app.Open();
            await Dialogs.Message(this, ex.Message);
            return false;
        }
    }

    public async void BackUpNow() => await Try(() => _link.PostAsync("/api/backup"));
    public async void TogglePause() => await Try(() => _link.PostAsync("/api/pause", new { paused = _run?.Paused != true }));
    public async void StopRun() => await Try(() => _link.PostAsync("/api/stop"));
    private async void StopJob(string name) => await Try(() => _link.PostAsync("/api/stop?job=" + Uri.EscapeDataString(name)));
    public async void ToggleAutomation() => await Try(() => _link.PostAsync("/api/automation", new { paused = _state?.AutomationPaused != true }));
    private void Auto_Click(object? sender, RoutedEventArgs e) => ToggleAutomation();

    /// <summary>The chosen logo, on the title bar and beside the name.</summary>
    public void ShowLogo()
    {
        Icon = App.Icon();
        using var s = App.Picture(".png");
        Logo.Source = Bitmap.DecodeToWidth(s, 128);
    }

    private void Logos_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || e.Source != menu) return;   // not its own groups opening
        menu.Items.Clear();
        foreach (var item in Appearance.LogoMenu()) menu.Items.Add(item);
    }

    /// <summary>The Appearance menu under Settings is filled when it opens, so the ticks are current.</summary>
    private void Appearance_Opened(object? sender, RoutedEventArgs e)
    {
        if (e.Source != sender || sender is not MenuItem menu) return;
        menu.Items.Clear();
        foreach (var item in Appearance.Menu()) menu.Items.Add(item);
    }

    /// <summary>Right-click on a progress bar picks its colour, as in the PC app.</summary>
    private void Bar_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var item in Appearance.BarMenu()) menu.Items.Add(item);
        menu.ShowAt((Control)sender!, showAtPointer: true);
        e.Handled = true;
    }

    /// <summary>Jobs waiting to run before the computer signs this user out.</summary>
    public int SignOutJobs => _state is { AutomationPaused: false } s ? s.SignOutJobs : 0;
    public async void CancelPower() => await Try(() => _link.PostAsync("/api/cancel-power"));

    private void Backup_Click(object? sender, RoutedEventArgs e) => BackUpNow();
    private void Pause_Click(object? sender, RoutedEventArgs e) => TogglePause();
    private void Stop_Click(object? sender, RoutedEventArgs e) => StopRun();
    private void CancelPower_Click(object? sender, RoutedEventArgs e) => CancelPower();

    private async void Pair_Click(object? sender, RoutedEventArgs e)
    {
        string server = (ServerBox.Text ?? "").Trim(), code = (CodeBox.Text ?? "").Trim();
        if (server.Length == 0 || code.Length == 0) { PairStatus.Text = "Type the PC's address and the code it shows."; return; }
        PairButton.IsEnabled = false;
        PairStatus.Text = "Contacting the PC…";
        await Try(async () =>
        {
            var p = await _link.PostAsync<ProbeAnswer>("/api/probe", new { server });
            if (!await Dialogs.Confirm(this, $"Found “{p.ServerName}”.\n\nCheck that the PC shows this certificate:\n\n{p.ShortFingerprint}\n\nDo they match?", "They match"))
            {
                PairStatus.Text = "Cancelled.";
                return;
            }
            await _link.PostAsync("/api/pair", new { server, code, deviceName = NameBox.Text ?? "", fingerprint = p.Fingerprint });
            PairStatus.Text = "Connected.";
        });
        PairButton.IsEnabled = true;
    }

    private sealed record ProbeAnswer(string ServerName, string Fingerprint, string ShortFingerprint, bool PairingOpen);

    private Task SaveResources(List<Resource> resources) => _link.PostAsync("/api/resources", resources);

    private static List<string> ExcludesFor(string kind) => kind switch
    {
        "home" => ["*.tmp", "Cache/", "Caches/", ".cache/", "node_modules/", ".Trash/", "AppData/Local/Temp/", "Library/Caches/"],
        "drive" => ["$RECYCLE.BIN/", "System Volume Information/", "*.tmp"],
        _ => ["*.tmp", "~$*", "Thumbs.db", ".DS_Store"],
    };

    private async Task AddFolder(string name, string path, string kind)
    {
        if (_state is null) return;
        string unique = name;
        for (int n = 2; _state.Resources.Any(r => r.Name.Equals(unique, StringComparison.OrdinalIgnoreCase)); n++) unique = $"{name} {n}";
        var job = new Resource { Name = unique, Path = path, Exclude = ExcludesFor(kind) };
        if (!await JobOptionsWindow.Ask(this, _state, job, adding: true) || _state is null) return;
        var all = _state.Resources.ToList();
        all.Add(job);
        await Try(() => SaveResources(all));
    }

    private async Task ChooseFolder()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to back up" });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path) return;
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        await AddFolder(name.Length > 0 ? name : "Drive " + path.TrimEnd('\\', '/', ':'), path, "folder");
    }

    /// <summary>Right-click on a job (or the keyboard's menu key): what can be done with that job.</summary>
    private void JobList_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not JobEntry entry || _state is null) return;
        JobList.SelectedItem = entry;
        var menu = new MenuFlyout();
        void Item(string header, Action click, bool enabled = true)
        {
            var i = new MenuItem { Header = header, IsEnabled = enabled };
            i.Click += (_, _) => click();
            menu.Items.Add(i);
        }
        if (Selected is not { } job)
        {
            Item("Back up all jobs now", BackUpNow, !_state.Running);
            Item("Stop the running backup", StopRun, _state.Running);
            Item(_state.AutomationPaused ? "Resume all automatic jobs" : "Pause all automatic jobs", ToggleAutomation);
            Item("Settings for all jobs…", () => OpenSettings("OptionsSection"));
        }
        else
        {
            Item("Options…", () => Options_Click(null, new RoutedEventArgs()));
            if (job.Type.Length == 0) Item("Targets…", () => Targets_Click(null, new RoutedEventArgs()));
            Item("Back up this job now", () => JobBackup_Click(null, new RoutedEventArgs()), job.Enabled && !_state.Running);
            Item("Stop this job", () => StopJob(job.Name), _state.Running);
            Item(job.Enabled ? "Pause this job" : "Resume this job", () => _ = ChangeJob(job.Name, r => r.Enabled = !job.Enabled));
            Item("Open folder", () => _ = TopLevel.GetTopLevel(this)!.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(job.Path)), Directory.Exists(job.Path));
            menu.Items.Add(new Separator());
            Item("Delete job…", () => DeleteJob_Click(null, new RoutedEventArgs()));
        }
        menu.ShowAt(item, showAtPointer: true);
        e.Handled = true;
    }

    /// <summary>Changes one job in the list as it is now and saves it.</summary>
    private async Task ChangeJob(string name, Action<Resource> change)
    {
        if (_state is null) return;
        var all = _state.Resources.ToList();
        if (all.FirstOrDefault(r => r.Name == name) is not { } job) return;
        change(job);
        _jobsShown = "";
        await Try(() => SaveResources(all));
    }

    private async void JobBackup_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected is { } job) await Try(() => _link.PostAsync("/api/backup?job=" + Uri.EscapeDataString(job.Name)));
    }

    private async void Options_Click(object? sender, RoutedEventArgs e)
    {
        if (_state is null || Selected is not { } job) return;
        string name = job.Name;
        var edited = job.Copy();
        if (!await JobOptionsWindow.Ask(this, _state, edited)) return;
        await ChangeJob(name, r => r.TakeSettings(edited));
    }

    private async void Targets_Click(object? sender, RoutedEventArgs e)
    {
        if (_state is null || Selected is not { } job) return;
        if (await TargetsWindow.Ask(this, _link, _state, job) is not { } targets) return;
        var all = _state.Resources.ToList();
        if (all.FirstOrDefault(r => r.Name == job.Name) is not { } current) return;
        current.ExtraTargets = targets;
        current.MaxFillPercent = job.MaxFillPercent;
        _jobsShown = "";
        await Try(() => SaveResources(all));
    }

    private async void DeleteJob_Click(object? sender, RoutedEventArgs e)
    {
        if (_state is null || Selected is not { } job) return;
        if (!await Dialogs.Confirm(this, $"Delete the job “{job.Name}”? This computer stops backing it up. The folder itself and the copy already on the PC are not touched.", "Delete job")) return;
        var rest = _state.Resources.Where(r => r.Name != job.Name).ToList();
        if (await Try(() => SaveResources(rest))) _selected = "";
    }

    private void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (_state is not null) _ = new RestoreWindow(this, _link, _state).ShowDialog(this);
    }

    private void Settings_Click(object? sender, RoutedEventArgs e) => OpenSettings((sender as MenuItem)?.Tag as string);

    public void OpenSettings(string? section)
    {
        if (_state is null) return;
        if (_settings is null)
        {
            _settings = new SettingsWindow(this, _app, _state);
            _settings.Closed += (_, _) => _settings = null;
            _settings.Show(this);
        }
        _settings.Activate();
        _settings.Expand(section);
    }

    /// <summary>Jobs saved by an earlier installation: offered once when this one has none.</summary>
    private async Task OfferImport()
    {
        _offeredImport = true;
        await Try(async () =>
        {
            var jobs = await _link.GetAsync<SavedJobs>("/api/jobs");
            if (jobs.Saved.FirstOrDefault() is not { } newest) return;
            if (await Dialogs.Confirm(this, $"Jobs from an earlier installation were found (saved {newest.SavedAt} on {newest.DeviceName}): {string.Join(", ", newest.Jobs)}.\n\nImport them?", "Import them", "Not now"))
                await _link.PostAsync("/api/jobs/import", new { file = newest.File });
        });
    }

    // ---------------- testing ----------------

    /// <summary>Fills the window with a made-up run and saves a picture of it (no agent needed).</summary>
    public void RunDemo(string picture, Action done)
    {
        _offeredImport = true;
        _state = new AgentState(true, "192.168.1.20:47321", "STUDY-PC", "1A2B 3C4D", "Laptop", new()
        {
            new Resource { Name = "Documents", Path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Exclude = new() { "*.tmp" } },
            new Resource { Name = "Pictures", Path = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) },
        }, "hours", 6, 0, "", "today", "3 file(s) checked", true, new(), new() { "2026-01-01 10:00:00 [Documents] 3 files, 3 to send" },
            "Windows", App.Version, "signin", true, true, "none", true, "", false, true, false, new(), "", "", 0, "all", 60, 0);
        Render();
        var items = new List<RunItem>
        {
            new(0, "Documents", "Reports/Annual report.docx", 4_200_000, 1_760_000_000_000, "send", "done", 100, "", 1),
            new(1, "Documents", "Reports/Budget.xlsx", 58_000_000, 1_760_000_000_000, "send", "copying", 38, "", 2),
            new(2, "Documents", "Video/Holiday.mp4", 61_000_000, 1_760_000_000_000, "send", "waiting", 0, "", 3),
        };
        ShowRun(new RunView("demo", BackupProgress.Running, false, 9000, "Reports/Budget.xlsx", "",
            new() { new JobProgress("Documents", JobProgress.Sending, 12, 130_000_000, 3, 123_200_000, 1, 26_240_000, 0, 9000) }, items, 3));
        DispatcherTimer.RunOnce(() =>
        {
            var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
            using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
            bitmap.Render(this);
            bitmap.Save(picture);
            done();
        }, TimeSpan.FromSeconds(2));
    }
}

public sealed record SavedJob(string File, string SavedAt, string DeviceName, string PcName, List<string> Jobs);
public sealed record SavedJobs(string Folder, List<SavedJob> Saved);
