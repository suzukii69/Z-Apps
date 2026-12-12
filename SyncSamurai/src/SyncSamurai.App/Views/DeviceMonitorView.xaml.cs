using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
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

    public void Start(AppPaths paths)
    {
        _paths = paths;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _timer.Start();
    }

    private void DockLeft_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Left);
    private void DockRight_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Right);
    private void Fill_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Full);
    private void Window_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.Window);
    private void Close_Click(object sender, RoutedEventArgs e) => Moved?.Invoke(MonitorMode.None);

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
                model.HighlightJob = selected is { Kind: MonitorEntryKind.Job } j && j.DeviceId == d.Id ? j.JobName : "";
                model.Update(d, DeviceMonitor.Load(_paths, d.Id), progress[d.Id], now);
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
