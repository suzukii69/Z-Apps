using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.ViewModels;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.Views;

/// <summary>Where the Device Monitor is shown. It is never remembered: SyncSamurai always starts in its normal view.</summary>
public enum MonitorMode { None, Window, Left, Right, Full }

/// <summary>
/// The Device Monitor: the paired devices listed on the left (grouped, each with a status icon and its jobs underneath, like the jobs on
/// the main window) and, on the right, what the picked device is doing. It reads what the receiver (this app, or the background service)
/// wrote down about each device, once a second. The same control is shown in its own window, docked on either half of the main window,
/// or across all of it.
/// </summary>
public partial class DeviceMonitorView : UserControl
{
    private readonly Dictionary<string, MonitorDevice> _models = new();
    private readonly Dictionary<string, MonitorEntry> _entries = new();
    private readonly ObservableCollection<MonitorEntry> _list = new();
    private readonly ObservableCollection<MonitorDevice> _details = new();
    private readonly HashSet<string> _collapsed = new();
    private AppPaths? _paths;
    private DispatcherTimer? _timer;
    private bool _syncing;
    private MonitorMode _mode;
    private AppSettings? _settings;

    /// <summary>Once a second, whether the monitor is shown or not: device backups switched on, and how many devices are backing up.</summary>
    public event Action<bool, int>? Status;
    /// <summary>The user asked for another place (or to close it).</summary>
    public event Action<MonitorMode>? Moved;

    public DeviceMonitorView()
    {
        InitializeComponent();
        EntryList.ItemsSource = _list;
        DetailList.ItemsSource = _details;
        Mode = MonitorMode.None;
    }

    public MonitorMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            DockLeftButton.Visibility = value is MonitorMode.Left ? Visibility.Collapsed : Visibility.Visible;
            DockRightButton.Visibility = value is MonitorMode.Right ? Visibility.Collapsed : Visibility.Visible;
            FillButton.Visibility = value is MonitorMode.Full ? Visibility.Collapsed : Visibility.Visible;
            WindowButton.Visibility = value is MonitorMode.Window ? Visibility.Collapsed : Visibility.Visible;
            CloseButton.Visibility = value is MonitorMode.Window ? Visibility.Collapsed : Visibility.Visible;
            if (value != MonitorMode.None) Refresh();
        }
    }

    public void Start(AppPaths paths, AppSettings settings)
    {
        _paths = paths;
        _settings = settings;
        SortBox.ItemsSource = MonitorSort.Choices;
        SortBox.SelectedItem = MonitorSort.Choices.FirstOrDefault(c => c.Key == settings.MonitorSort) ?? MonitorSort.Choices[0];
        SortBox.SelectionChanged += (_, _) =>
        {
            if (SortBox.SelectedItem is not MonitorSort.Choice choice) return;
            settings.MonitorSort = choice.Key;
            try { settings.Save(paths); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* kept until the app closes */ }
            Refresh();
        };
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _timer.Start();
    }

    private void DockLeft_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Left);
    private void DockRight_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Right);
    private void Fill_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Full);
    private void Window_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Window);
    private void Close_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.None);

    private void Jobs_Click(object sender, RoutedEventArgs e) => EditJobs((sender as FrameworkElement)?.Tag as string);

    private void EditJobs(string? deviceId)
    {
        if (_paths is null || Window.GetWindow(this) is not { } owner) return;
        if (ReceiverConfig.Load(_paths).Devices.FirstOrDefault(d => d.Id == deviceId) is { } device) DeviceJobsWindow.Show(owner, _paths, device);
    }

    private void Start_Click(object sender, RoutedEventArgs e) => Control((sender as FrameworkElement)?.Tag as string, DeviceCommand.Start, "");
    private void Stop_Click(object sender, RoutedEventArgs e) => Control((sender as FrameworkElement)?.Tag as string, DeviceCommand.Stop, "");

    /// <summary>Starts or stops one job of a device ("" = all of them). The device takes it at its next check-in.</summary>
    private void Control(string? deviceId, string action, string job)
    {
        if (_paths is null || Window.GetWindow(this) is not { } owner) return;
        if (ReceiverConfig.Load(_paths).Devices.FirstOrDefault(d => d.Id == deviceId) is not { } device) return;
        var status = DeviceMonitor.Load(_paths, device.Id);
        bool running = DeviceMonitor.LoadProgress(_paths, device.Id) is { Report.State: BackupProgress.Running } p
                       && DateTime.UtcNow - p.ReceivedUtc < MonitorDevice.LostAfter;
        string? why = !DeviceMonitor.IsOnline(status, DateTime.UtcNow) && !running ? $"'{device.Name}' isn't connected right now."
            : status is { AllowRequests: false } ? $"'{device.Name}' doesn't let this PC start or stop its backups. Its own settings allow that."
            // Older agents only know "back up everything".
            : (action == DeviceCommand.Stop || job.Length > 0) && !AgentVersions.CanStartAndStop(device.AgentVersion)
                ? $"'{device.Name}' needs agent version 1.2.6 or later for this."
            : null;
        if (why is not null) { ThemedBox.Show(owner, why, "Device Monitor"); return; }
        if (action == DeviceCommand.Start && job.Length == 0) DeviceMonitor.RequestBackup(_paths, device.Id);
        else DeviceMonitor.Send(_paths, device.Id, action, job);
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => RemoveDevice((sender as FrameworkElement)?.Tag as string);

    /// <summary>Takes a device that is gone off the list. Nothing it backed up is deleted.</summary>
    private void RemoveDevice(string? deviceId)
    {
        if (_paths is null || Window.GetWindow(this) is not { } owner) return;
        if (ReceiverConfig.Load(_paths).Devices.FirstOrDefault(d => d.Id == deviceId) is not { } device) return;
        if (DeviceMonitor.IsOnline(DeviceMonitor.Load(_paths, device.Id), DateTime.UtcNow))
        {
            ThemedBox.Show(owner, $"'{device.Name}' is connected, so it stays. To unpair it anyway, use Mobile & Remote Devices.", "Device Monitor");
            return;
        }
        if (ThemedBox.Show(owner, $"Remove '{device.Name}' and its jobs from this PC?\n\nIt is unpaired: to back up here again it has to be paired again. " +
                "Everything it has backed up stays in the backup folder.", "Device Monitor", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        DeviceMonitor.RemoveDevice(_paths, device.Id);
        Refresh();
    }

    private void RemoveJob(string deviceId, string job)
    {
        if (_paths is null || Window.GetWindow(this) is not { } owner) return;
        if (ReceiverConfig.Load(_paths).Devices.FirstOrDefault(d => d.Id == deviceId) is not { } device) return;
        if (DeviceMonitor.WhyKeepJob(device, DeviceMonitor.Load(_paths, deviceId), DeviceMonitor.LoadProgress(_paths, deviceId), job, DateTime.UtcNow) is { } why)
        {
            ThemedBox.Show(owner, why, "Device Monitor");
            return;
        }
        if (ThemedBox.Show(owner, $"Remove the job '{job}' of '{device.Name}' from the list?\n\nWhat it backed up stays in the backup folder. " +
                "If the device still has the job when it comes back, it shows again after its next backup.", "Device Monitor",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        DeviceMonitor.RemoveJob(_paths, deviceId, job);
        Refresh();
    }

    private static MonitorEntry? Under(object source)
    {
        for (var e = source as DependencyObject; e is not null; e = e is Visual ? VisualTreeHelper.GetParent(e) : LogicalTreeHelper.GetParent(e))
            if (e is ListBoxItem item) return item.DataContext as MonitorEntry;
        return null;
    }

    /// <summary>Right-click on a device or one of its jobs: a menu to change them.</summary>
    private void EntryList_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_paths is null || Under(e.OriginalSource) is not { Kind: MonitorEntryKind.Device or MonitorEntryKind.Job } entry) return;
        EntryList.SelectedItem = entry;
        var menu = new ContextMenu();
        void Item(string header, Action click)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        bool one = entry.Kind == MonitorEntryKind.Job;
        string job = one ? entry.JobName : "";
        Item(one ? "Start this job" : "Start backup", () => Control(entry.DeviceId, DeviceCommand.Start, job));
        Item(one ? "Stop this job" : "Stop the backup", () => Control(entry.DeviceId, DeviceCommand.Stop, job));
        if (_models.TryGetValue(entry.DeviceId, out var model) && model.IsComputer)
        {
            menu.Items.Add(new Separator());
            if (one) Item("Job options…", () => EditJob(entry));
            Item("All jobs on this device…", () => EditJobs(entry.DeviceId));
        }
        menu.Items.Add(new Separator());
        if (one) Item("Remove this job from the list…", () => RemoveJob(entry.DeviceId, job));
        else Item("Remove this device…", () => RemoveDevice(entry.DeviceId));
        menu.PlacementTarget = EntryList;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void EntryList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Under(e.OriginalSource) is { Kind: MonitorEntryKind.Job } entry) EditJob(entry);
    }

    /// <summary>A job made on the computer opens straight in its options; one made here is in the device's job list.</summary>
    private void EditJob(MonitorEntry entry)
    {
        if (_paths is null || Window.GetWindow(this) is not { } owner) return;
        if (DeviceMonitor.Load(_paths, entry.DeviceId)?.LocalJobs.Any(j => j.Name == entry.JobName) == true)
            LocalJobEditor.Edit(owner, _paths, entry.DeviceId, entry.JobName);
        else EditJobs(entry.DeviceId);
    }

    private const string MobileGroup = "Phones and tablets", PcGroup = "Computers";

    private void Refresh()
    {
        if (_paths is null) return;
        try
        {
            var config = ReceiverConfig.Load(_paths);
            var devices = config.Devices;
            var now = DateTime.UtcNow;
            var progress = devices.ToDictionary(d => d.Id, d => DeviceMonitor.LoadProgress(_paths, d.Id));
            Status?.Invoke(config.Enabled, !config.Enabled ? 0 : progress.Values.Count(p =>
                p is { Report.State: BackupProgress.Running } && now - p.ReceivedUtc < MonitorDevice.LostAfter));
            if (_mode == MonitorMode.None) return;   // nothing is showing: just the status above

            var selected = EntryList.SelectedItem as MonitorEntry;
            foreach (var gone in _models.Keys.Where(k => devices.All(d => d.Id != k)).ToList()) _models.Remove(gone);
            foreach (var d in devices)
            {
                if (!_models.TryGetValue(d.Id, out var model)) _models[d.Id] = model = new MonitorDevice { Id = d.Id };
                model.Sort = _settings?.MonitorSort ?? "";
                model.HighlightJob = selected is { Kind: MonitorEntryKind.Job } j && j.DeviceId == d.Id ? j.JobName : "";
                var status = DeviceMonitor.Load(_paths, d.Id);
                model.Update(d, status, progress[d.Id], now);
                var run = model.Run ??= new RemoteRun(_paths, d.Id);
                run.Update(model.IsRunning, !model.HasReport ? "No backup yet."
                    : !AgentVersions.ReportsFiles(d.AgentVersion)
                        ? $"'{d.Name}' runs agent {(d.AgentVersion.Length > 0 ? d.AgentVersion : "?")}, which doesn't send its file list. Install agent 1.3.1 or later on it."
                    : model.IsRunning ? "Counting files…" : "The last backup had nothing to copy.");
                string job = selected is { Kind: MonitorEntryKind.Job } s && s.DeviceId == d.Id ? s.JobName : "";
                run.Ends = Sides(config, d, status, job.Length > 0 ? new[] { job } : model.Jobs.Select(j => j.Name).ToArray());
                run.Job = job;
            }

            // The wanted list, in order: All Devices, then each group with its devices and their jobs.
            var wanted = new List<MonitorEntry>();
            MonitorEntry Entry(string key, MonitorEntryKind kind, string deviceId = "", string jobName = "")
            {
                if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new MonitorEntry { Key = key, Kind = kind, DeviceId = deviceId, JobName = jobName };
                wanted.Add(e);
                return e;
            }
            const string grey = "#8B919A";
            Entry("all", MonitorEntryKind.All).Set("All Devices", "Every paired device with what it is doing", "", grey);
            foreach (var (group, mobile) in new[] { (MobileGroup, true), (PcGroup, false) })
            {
                var members = _models.Values.Where(m => m.IsMobile == mobile)
                    .OrderByDescending(m => m.IsRunning).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                if (members.Count == 0) continue;
                bool open = !_collapsed.Contains(group);
                Entry("g:" + group, MonitorEntryKind.Heading).Set(group, "Show these devices in an overview", "", grey, $" ({members.Count})", open, members.Any(m => m.IsRunning));
                if (!open) continue;
                foreach (var m in members)
                {
                    Entry("d:" + m.Id, MonitorEntryKind.Device, m.Id).Set(m.Name, m.Tip, m.IconGlyph, m.IconBrush);
                    foreach (var job in m.Jobs)
                        Entry($"j:{m.Id}:{job.Name}", MonitorEntryKind.Job, m.Id, job.Name).Set(job.Name, $"{job.Name}: {job.Status}", job.IconGlyph, job.IconBrush);
                }
            }
            _syncing = true;
            try
            {
                if (!_list.SequenceEqual(wanted))
                {
                    _list.Clear();
                    foreach (var e in wanted) _list.Add(e);
                    if (selected is not null && wanted.Contains(selected)) EntryList.SelectedItem = selected;
                }
                if (EntryList.SelectedItem is null && _list.Count > 0) EntryList.SelectedItem = _list[0];
            }
            finally { _syncing = false; }
            foreach (var key in _entries.Keys.Where(k => wanted.All(w => w.Key != k)).ToList()) _entries.Remove(key);

            ShowDetails();
            Empty.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            int running = _models.Values.Count(m => m.IsRunning);
            Summary.Text = _models.Count == 0 ? "" : running == 0 ? $"{_models.Count} device(s), none backing up" : $"{running} of {_models.Count} backing up";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a file being written: next second */ }
    }

    /// <summary>The right-hand side: the picked device, or all of them (or one group) for All Devices and the headings.</summary>
    private void ShowDetails()
    {
        var pick = EntryList.SelectedItem as MonitorEntry;
        IEnumerable<MonitorDevice> shown = pick switch
        {
            { Kind: MonitorEntryKind.Device or MonitorEntryKind.Job } => _models.Values.Where(m => m.Id == pick.DeviceId),
            { Kind: MonitorEntryKind.Heading } => _models.Values.Where(m => m.IsMobile == (pick.Key == "g:" + MobileGroup)),
            _ => _models.Values,
        };
        var list = shown.OrderByDescending(m => m.IsRunning).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (!_details.SequenceEqual(list))
        {
            _details.Clear();
            foreach (var m in list) _details.Add(m);
        }
        // One device or job picked: its files fill the lower part. In an overview each busy device shows its own.
        var one = pick is { Kind: MonitorEntryKind.Device or MonitorEntryKind.Job } && list.Count == 1
                  && list[0] is { HasReport: true } only ? only : null;
        foreach (var m in _models.Values) m.ShowFiles(one is null && m.IsRunning && list.Contains(m));
        ShowPanel(one?.Run);
        SizeCardFiles();
    }

    private void ShowPanel(RemoteRun? run)
    {
        bool show = run is not null;
        if (!ReferenceEquals(FilesPanel.DataContext, run)) FilesPanel.DataContext = run;
        if (show == (FilesPanel.Visibility == Visibility.Visible)) return;   // leaves a height the user dragged alone
        FilesPanel.Visibility = FilesSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CardsRow.Height = show ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        FilesRow.Height = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LimitCards();
    }

    /// <summary>With the files below, the cards take what they need, but never more than half.</summary>
    private void LimitCards() => CardsRow.MaxHeight = FilesPanel.Visibility == Visibility.Visible && Cards.Parent is FrameworkElement { ActualHeight: > 0 } area
        ? area.ActualHeight / 2 : double.PositiveInfinity;

    private void Right_SizeChanged(object sender, SizeChangedEventArgs e) { LimitCards(); SizeCardFiles(); }

    /// <summary>The size of the file list inside a card: as wide as the view, and as tall when only one device is busy.</summary>
    private void SizeCardFiles()
    {
        if (Cards.Parent is not FrameworkElement area) return;
        Resources["CardFilesWidth"] = Math.Max(400, area.ActualWidth - 72);
        Resources["CardFilesHeight"] = _details.Count(m => m.ShowsFiles) == 1 ? Math.Max(340, area.ActualHeight - 270) : 340d;
    }

    /// <summary>Where a job's files are on the device and on this PC, and which way they go.</summary>
    private static RemoteRun.Sides Sides(ReceiverConfig config, DeviceRecord device, DeviceStatus? status, IReadOnlyList<string> jobs)
    {
        string root = Path.Combine(config.BackupRoot, device.Folder), left = "LEFT · " + device.Name.ToUpperInvariant();
        if (jobs.Count != 1)
            return new(left, $"{jobs.Count} job(s)", "→", "Backup to this PC", "RIGHT · THIS PC", root);
        string job = jobs[0];
        var made = device.Jobs.FirstOrDefault(j => j.Name == job);
        string there = status?.LocalJobs.FirstOrDefault(j => j.Name == job)?.Path ?? made?.DevicePath ?? job;
        var (glyph, way) = made?.Type == PcJob.ToDevice ? ("←", "Copy to the device")
            : made?.Type == PcJob.TwoWay ? ("↔", "Two-way sync") : ("→", "Backup to this PC");
        return new(left, there, glyph, way, "RIGHT · THIS PC", made?.PcPath ?? Path.Combine(root, PathMapper.SafeSegment(job)));
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (EntryList.SelectedItem is MonitorEntry { Kind: MonitorEntryKind.Heading } head)
        {
            // A heading both opens/closes its group and shows an overview of it.
            string group = head.Key[2..];
            if (!_collapsed.Remove(group)) _collapsed.Add(group);
        }
        Refresh();
    }
}
