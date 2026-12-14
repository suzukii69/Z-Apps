using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.Views;

public partial class DevicesWindow : Window
{
    public const string AgentsFolderName = "SyncSamurai Pro Device Backup Agents";

    private readonly AppPaths _paths;
    private readonly ReceiverSupervisor _receiver;
    private readonly Func<bool> _serviceActive;
    private readonly DispatcherTimer _timer;
    private DateTime? _pairUntil;
    private int _devicesAtPairing;
    private bool _loading;

    private sealed record Row(string Id, string Name, string Platform, string Now, string LastBackup, string Result, string Folder, Tick Tick);

    /// <summary>Whether a device is ticked for removal; one object per device, so a refreshed list keeps its ticks.</summary>
    private sealed class Tick
    {
        public bool On { get; set; }
    }

    private readonly Dictionary<string, Tick> _ticks = new();

    private DevicesWindow(AppPaths paths, ReceiverSupervisor receiver, Func<bool> serviceActive)
    {
        _paths = paths;
        _receiver = receiver;
        _serviceActive = serviceActive;
        InitializeComponent();
        LoadSettings();
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_pairUntil is not null) ReceiverConfig.StopPairing(_paths);
        };
        Refresh();
    }

    public static void Show(AppPaths paths, ReceiverSupervisor receiver, Func<bool> serviceActive)
    {
        var w = new DevicesWindow(paths, receiver, serviceActive);
        if (Application.Current.MainWindow is { IsVisible: true } owner) w.Owner = owner;
        w.ShowDialog();
    }

    private void LoadSettings()
    {
        _loading = true;
        var cfg = ReceiverConfig.Load(_paths);
        EnabledBox.IsChecked = cfg.Enabled;
        RootBox.Text = cfg.BackupRoot;
        PortBox.Text = cfg.Port.ToString();
        KeepBox.Text = cfg.KeepDays.ToString();
        FillBox.Text = StorageLimit.Percent(cfg.MaxFillPercent).ToString("0.#");
        PcFolderBox.Text = cfg.PcFolderName;
        MobileFolderBox.Text = cfg.MobileFolderName;
        MonitorBox.IsChecked = cfg.MonitorDevices;
        if (OverdueUnitBox.Items.Count == 0)
            foreach (var (_, label) in OverduePeriods.Units) OverdueUnitBox.Items.Add(label);
        // A file saved by an older version only has hours.
        OverdueBox.Text = (cfg.OverdueAmount ?? Math.Max(0, cfg.OverdueHours)).ToString();
        OverdueUnitBox.SelectedIndex = (int)cfg.OverdueUnit;
        _loading = false;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e) => SaveSettings(announce: false);

    private void SaveRoot_Click(object sender, RoutedEventArgs e) => SaveSettings(announce: true);

    private static string CleanFolderName(string text, string fallback)
    {
        string t = text.Trim().Trim('"');
        foreach (char c in Path.GetInvalidFileNameChars()) t = t.Replace(c.ToString(), "");
        t = t.Trim().TrimEnd('.');
        return t.Length == 0 ? fallback : t[..Math.Min(80, t.Length)];
    }

    private static string PairingAddress(int port) =>
        LanAddresses.List().FirstOrDefault() is { } ip ? $"{ip}:{port}" : $"{Environment.MachineName}:{port}";

    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(PairAddress.Text); } catch { /* clipboard busy: the address is on screen anyway */ }
    }

    /// <summary>Checks and saves the settings; creates the backup folder when it isn't there yet.</summary>
    private void SaveSettings(bool announce)
    {
        if (_loading) return;
        string root = RootBox.Text.Trim().Trim('"');
        if (!int.TryParse(PortBox.Text, out int port) || port is < 1024 or > 65535)
        {
            ThemedBox.Show(this, "Please use a port between 1024 and 65535.", "Device backups", MessageBoxButton.OK, MessageBoxImage.Warning);
            LoadSettings();
            return;
        }
        if (!Path.IsPathFullyQualified(root))
        {
            ThemedBox.Show(this, @"The backup folder needs a full path, like D:\Device Backups.", "Device backups", MessageBoxButton.OK, MessageBoxImage.Warning);
            LoadSettings();
            return;
        }
        bool created = !Directory.Exists(root);
        try { Directory.CreateDirectory(root); }
        catch (Exception ex)
        {
            ThemedBox.Show(this, $"The folder '{root}' couldn't be created: {ex.Message}\n\nPick another folder, or check that the drive is connected.",
                "Device backups", MessageBoxButton.OK, MessageBoxImage.Warning);
            LoadSettings();
            return;
        }
        string pc = CleanFolderName(PcFolderBox.Text, ReceiverConfig.DefaultPcFolder);
        string mobile = CleanFolderName(MobileFolderBox.Text, ReceiverConfig.DefaultMobileFolder);
        int keep = int.TryParse(KeepBox.Text, out int k) ? Math.Clamp(k, 0, 3650) : 30;
        bool enabled = EnabledBox.IsChecked == true;
        double fill = StorageLimit.Percent(double.TryParse(FillBox.Text.Trim().TrimEnd('%'), out double typed) ? typed : 0);
        FillBox.Text = fill.ToString("0.#");
        ReceiverConfig.Update(_paths, c =>
        {
            c.Enabled = enabled; c.BackupRoot = root; c.Port = port; c.KeepDays = keep; c.MaxFillPercent = fill; c.PcFolderName = pc; c.MobileFolderName = mobile;
        });
        _loading = true; PcFolderBox.Text = pc; MobileFolderBox.Text = mobile; _loading = false;
        if (!_serviceActive()) _ = _receiver.CheckAsync(allowed: true);
        if (announce || created)
        {
            SavedText.Text = (created ? $"Created the folder {root} and saved. " : "Saved. ") +
                             $"Phones and tablets will back up into {Path.Combine(root, mobile)}\\<device name>, PCs into {Path.Combine(root, pc)}\\<device name>.";
            SavedText.Visibility = Visibility.Visible;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Where should device backups be saved?" };
        if (Directory.Exists(RootBox.Text)) dlg.InitialDirectory = RootBox.Text;
        if (dlg.ShowDialog(this) != true) return;
        RootBox.Text = dlg.FolderName;
        SaveSettings(announce: true);
    }

    private void Refresh()
    {
        var cfg = ReceiverConfig.Load(_paths);
        bool service = _serviceActive();
        string fp = _receiver.Fingerprint ?? ReceiverCertificate.FingerprintIfExists(_paths) ?? "";
        StatusText.Text = !cfg.Enabled ? "Off: devices can't back up to this PC."
            : service ? "On, run by the background service (devices can back up even when nobody is signed in)."
            : _receiver.IsRunning ? "On: devices can back up to this PC while SyncSamurai Pro is running (or in the tray)."
            : "Not running: " + (_receiver.LastError ?? "starting…");
        AddressText.Text = cfg.Enabled
            ? $"Address for devices: {Environment.MachineName}:{cfg.Port}  or  {string.Join(", ", LanAddresses.List().Select(a => $"{a}:{cfg.Port}"))}" +
              (fp.Length > 0 ? $"\nCertificate the device should show: {Api.ShortFingerprint(fp)}" : "") +
              "\nThe first time, Windows may ask whether SyncSamurai Pro may use the network: allow it on private networks."
            : "";

        var rows = cfg.Devices.Select(d => new Row(d.Id, d.Name, d.Platform, Describe(cfg, d),
            d.LastBackupUtc is { } t ? t.ToLocalTime().ToString("g") : "never", d.LastResult, d.Folder, TickFor(d.Id))).ToList();
        string? selected = (DeviceList.SelectedItem as Row)?.Id;
        if (DeviceList.ItemsSource is not List<Row> old || !old.SequenceEqual(rows))
        {
            DeviceList.ItemsSource = rows;
            DeviceList.SelectedItem = rows.FirstOrDefault(r => r.Id == selected);
        }
        ShowList(rows);

        if (_pairUntil is { } until)
        {
            if (cfg.Devices.Count > _devicesAtPairing)
            {
                _pairUntil = null;
                CodeText.Text = "Paired ✓";
                PairAddress.Text = "";
                PairInfo.Text = $"'{cfg.Devices[^1].Name}' is paired. Now, in the agent on that device, choose the folders to back up and press Back up now.";
                PairButton.IsEnabled = true;
            }
            else if (DateTime.UtcNow > until || !cfg.PairingOpen)
            {
                _pairUntil = null;
                PairCard.Visibility = Visibility.Collapsed;
                PairButton.IsEnabled = true;
            }
            else
            {
                var left = until - DateTime.UtcNow;
                PairAddress.Text = PairingAddress(cfg.Port);
                PairInfo.Text = $"The agent shows a short security code. It must read  {Api.ShortFingerprint(fp)}  here too. If it matches, confirm in the agent; if it doesn't, stop.\n" +
                                "Then choose the folders to back up in the agent.\n" +
                                $"Other names that work for this PC: {Environment.MachineName}:{cfg.Port}" +
                                string.Concat(LanAddresses.List().Skip(1).Select(a => $", {a}:{cfg.Port}")) +
                                $".  The code works once, for {left.Minutes}:{left.Seconds:00} more.";
            }
        }
    }

    private Tick TickFor(string id) => _ticks.TryGetValue(id, out var t) ? t : _ticks[id] = new Tick();

    private List<Row> Rows => DeviceList.ItemsSource as List<Row> ?? new();

    private List<Row> Ticked => Rows.Where(r => r.Tick.On).ToList();

    /// <summary>One device is shown as it is; with more, the list sits in a drop-down with Select All and None.</summary>
    private void ShowList(List<Row> rows)
    {
        bool many = rows.Count > 1;
        if (many && ReferenceEquals(InlineHost.Child, DeviceList)) { InlineHost.Child = null; PopupHost.Child = DeviceList; }
        else if (!many && ReferenceEquals(PopupHost.Child, DeviceList)) { DevicePopup.IsOpen = false; PopupHost.Child = null; InlineHost.Child = DeviceList; }
        DropButton.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
        ShowTicks();
    }

    private void ShowTicks()
    {
        int ticked = Ticked.Count;
        DeviceCount.Text = Rows.Count switch { 0 => "none yet", 1 => "1 device", var n => $"{n} devices" };
        DropText.Text = (DeviceList.SelectedItem is Row r ? r.Name : "Choose a device") + (ticked > 0 ? $"   ({ticked} ticked for removal)" : "");
        RemoveButton.IsEnabled = Rows.Count > 0;
    }

    private void DeviceList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => ShowTicks();

    private void Tick_Click(object sender, RoutedEventArgs e) => ShowTicks();

    private void SelectAll_Click(object sender, RoutedEventArgs e) => TickAll(true);

    private void SelectNone_Click(object sender, RoutedEventArgs e) => TickAll(false);

    private void TickAll(bool on)
    {
        foreach (var r in Rows) r.Tick.On = on;
        DeviceList.Items.Refresh();
        ShowTicks();
    }

    private void Drop_Click(object sender, RoutedEventArgs e)
    {
        DevicePopup.IsOpen = true;
        DropButton.IsHitTestVisible = false; // a click on it while open only closes the list
    }

    private void DevicePopup_Closed(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => DropButton.IsHitTestVisible = true, DispatcherPriority.Input);
    }

    private void Popup_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        DevicePopup.IsOpen = false;
        e.Handled = true; // not the window's Close
    }

    private string Describe(ReceiverConfig cfg, DeviceRecord d)
    {
        var s = DeviceMonitor.Load(_paths, d.Id);
        string text = s is null ? "no check-in yet"
            : !DeviceMonitor.IsOnline(s, DateTime.UtcNow) ? $"not seen since {s.SeenUtc.ToLocalTime():g}"
            : s.Running ? "backing up"
            : s.Jobs.Any(j => j.Changed) ? "online, files changed"
            : "online";
        if (DeviceMonitor.IsRequested(_paths, d.Id)) text += " · backup asked for";
        if (cfg.MonitorDevices && !d.Watch) text += " · not watched";
        return text;
    }

    private void Monitor_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        int amount = int.TryParse(OverdueBox.Text, out int h) ? Math.Clamp(h, 0, OverduePeriods.MaxAmount) : 24;
        var unit = (OverdueUnit)Math.Max(0, OverdueUnitBox.SelectedIndex);
        bool on = MonitorBox.IsChecked == true;
        ReceiverConfig.Update(_paths, c => { c.MonitorDevices = on; c.OverdueAmount = amount; c.OverdueUnit = unit; });
        OverdueBox.Text = amount.ToString();
        Refresh();
    }

    private void Jobs_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not Row r) { ThemedBox.Show(this, "Select a device first.", "Device backups"); return; }
        if (ReceiverConfig.Load(_paths).Devices.FirstOrDefault(d => d.Id == r.Id) is { } device) DeviceJobsWindow.Show(this, _paths, device);
        Refresh();
    }

    private void DeviceList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        for (var o = e.OriginalSource as DependencyObject; o is System.Windows.Media.Visual; o = System.Windows.Media.VisualTreeHelper.GetParent(o))
            if (o is System.Windows.Controls.CheckBox) return; // ticking twice quickly isn't opening the device
        if (DeviceList.SelectedItem is null) return;
        DevicePopup.IsOpen = false;
        Jobs_Click(sender, e);
    }

    private void Request_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not Row r) { ThemedBox.Show(this, "Select a device first.", "Device backups"); return; }
        var s = DeviceMonitor.Load(_paths, r.Id);
        if (s is { AllowRequests: false })
        {
            ThemedBox.Show(this, $"'{r.Name}' doesn't accept requests from this PC. Turn that on in its agent.", "Device backups");
            return;
        }
        DeviceMonitor.RequestBackup(_paths, r.Id);
        SavedText.Text = DeviceMonitor.IsOnline(s, DateTime.UtcNow)
            ? $"Asked '{r.Name}' to back up. It starts at its next check-in (a minute for computers, up to about 15 for phones)."
            : $"'{r.Name}' isn't online right now. It will back up if it checks in within 24 hours.";
        SavedText.Visibility = Visibility.Visible;
        Refresh();
    }

    private void Watch_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not Row r) { ThemedBox.Show(this, "Select a device first.", "Device backups"); return; }
        bool now = true;
        ReceiverConfig.Update(_paths, c => { if (c.Devices.FirstOrDefault(d => d.Id == r.Id) is { } d) now = d.Watch = !d.Watch; });
        SavedText.Text = now ? $"'{r.Name}' is watched." : $"You won't be asked about '{r.Name}'.";
        SavedText.Visibility = Visibility.Visible;
        Refresh();
    }

    private void Pair_Click(object sender, RoutedEventArgs e)
    {
        var cfg = ReceiverConfig.Load(_paths);
        if (!cfg.Enabled)
        {
            if (ThemedBox.Show(this, "Device backups are off. Turn them on now?", "Device backups", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes) return;
            EnabledBox.IsChecked = true;
            Setting_Changed(sender, e);
        }
        ReceiverCertificate.LoadOrCreate(_paths);
        string code = ReceiverConfig.StartPairing(_paths);
        _devicesAtPairing = ReceiverConfig.Load(_paths).Devices.Count;
        _pairUntil = DateTime.UtcNow + ReceiverConfig.PairingLifetime;
        CodeText.Text = $"{code[..3]} {code[3..]}";
        PairCard.Visibility = Visibility.Visible;
        PairCard.BringIntoView();
        PairButton.IsEnabled = false;
        Refresh();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var cfg = ReceiverConfig.Load(_paths);
        string dir = DeviceList.SelectedItem is Row r ? Path.Combine(cfg.BackupRoot, r.Folder) : cfg.BackupRoot;
        if (!Directory.Exists(dir)) dir = cfg.BackupRoot;
        if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var gone = Ticked;
        if (gone.Count == 0 && DeviceList.SelectedItem is Row selected) gone.Add(selected);
        if (gone.Count == 0) { ThemedBox.Show(this, "Tick the devices to remove, or select one.", "Device backups"); return; }
        string ask = gone.Count == 1
            ? $"Unpair '{gone[0].Name}'? It won't be able to back up to this PC any more.\n\nIts backup stays in the backup folder."
            : $"Unpair these {gone.Count} devices? They won't be able to back up to this PC any more.\n\n" +
              string.Join("\n", gone.Take(12).Select(r => "• " + r.Name)) + (gone.Count > 12 ? $"\n…and {gone.Count - 12} more" : "") +
              "\n\nTheir backups stay in the backup folder.";
        if (ThemedBox.Show(this, ask, "Device backups", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        foreach (var r in gone)
        {
            DeviceMonitor.RemoveDevice(_paths, r.Id);
            _ticks.Remove(r.Id);
        }
        Refresh();
    }

    private void SavePairings_Click(object sender, RoutedEventArgs e)
    {
        if (!PairingBackup.HasSomethingToSave(_paths))
        {
            ThemedBox.Show(this, "There are no paired devices to save yet. Pair a device first.", "Save paired devices", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save paired devices", Filter = "SyncSamurai Pro paired devices (*" + PairingBackup.Extension + ")|*" + PairingBackup.Extension,
            FileName = "SyncSamurai Pro paired devices " + DateTime.Now.ToString("yyyy-MM-dd") + PairingBackup.Extension, DefaultExt = PairingBackup.Extension,
        };
        if (dlg.ShowDialog(this) != true) return;
        string? pass = PassphraseWindow.Ask(this, "Protect the file",
            "The file holds this PC's security certificate with its private key, which is what your devices trust. " +
            "Anyone with the file AND the passphrase could pose as this PC to them.\n\n" +
            "Choose a passphrase of your own (at least " + PairingBackup.MinPassphrase + " characters) and keep it somewhere safe: " +
            "without it the file can't be opened, and it can't be recovered. Keep the file itself somewhere private too.", confirm: true, PairingBackup.MinPassphrase);
        if (pass is null) return;
        try
        {
            PairingBackup.Export(_paths, pass, dlg.FileName);
            ThemedBox.Show(this, $"The paired devices were saved to:\n{dlg.FileName}\n\n" +
                "Use Load paired devices… on this PC after a reinstall, or on a new PC, to bring them back.", "Save paired devices",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is PairingBackupException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            ThemedBox.Show(this, "The paired devices could not be saved:\n\n" + ex.Message, "Save paired devices", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void LoadPairings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load paired devices", Filter = "SyncSamurai Pro paired devices (*" + PairingBackup.Extension + ")|*" + PairingBackup.Extension,
        };
        if (dlg.ShowDialog(this) != true) return;
        string? pass = PassphraseWindow.Ask(this, "Open the file", "Type the passphrase this file was saved with.", confirm: false, 1);
        if (pass is null) return;
        try
        {
            var payload = PairingBackup.Open(dlg.FileName, pass);
            bool same = string.Equals(PairingBackup.CurrentThumbprint(_paths), PairingBackup.Thumbprint(payload), StringComparison.OrdinalIgnoreCase);
            int have = ReceiverConfig.Load(_paths).Devices.Count;
            string names = string.Join(", ", payload.Devices.Take(8).Select(d => d.Name)) + (payload.Devices.Count > 8 ? ", …" : "");
            string ask = same
                ? $"The file has {payload.Devices.Count} paired device(s): {names}.\n\nIt belongs to this PC's own certificate, so they are added to the {have} already paired. Continue?"
                : $"The file has {payload.Devices.Count} paired device(s): {names}.\n\n" +
                  (have > 0 ? $"This PC has {have} paired device(s) that trust a different certificate. They will be REPLACED by the ones in the file and would need pairing again. " : "") +
                  "This PC takes over the certificate in the file, so the devices in the file keep working without pairing again. " +
                  "Your present settings are first copied to receiver.before-import.json / .pfx in the data folder.\n\nContinue?";
            if (ThemedBox.Show(this, ask, "Load paired devices", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var r = PairingBackup.Apply(_paths, payload);
            await _receiver.RestartAsync(allowed: !_serviceActive());
            Refresh();
            ThemedBox.Show(this, $"{r.DevicesImported} paired device(s) were loaded." +
                (_serviceActive() ? "\n\nThe background service runs the receiver: restart the SyncSamurai Pro service (or sign out and in) so it uses the loaded certificate." : "") +
                "\n\nEach device finds this PC again by itself when it is on the same network. If a computer's agent still points to the old address, enter this PC's address in the agent.",
                "Load paired devices", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is PairingBackupException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            ThemedBox.Show(this, ex.Message, "Load paired devices", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Agents_Click(object sender, RoutedEventArgs e)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, AgentsFolderName);
        if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        else ThemedBox.Show(this, $"The '{AgentsFolderName}' folder comes with the SyncSamurai Pro installer. " +
                                   "Copy the agent for each device from there.", "Device backups", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();


}
