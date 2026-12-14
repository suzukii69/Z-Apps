using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.Views;

/// <summary>
/// The jobs of one paired computer: those set up here and those made on the computer itself. New jobs and changes need
/// the device to be connected and to allow them; it picks them up at its next check-in.
/// </summary>
public sealed class DeviceJobsWindow : Window
{
    /// <param name="Id">The PC job's id; empty for a job made on the device.</param>
    private sealed record Row(string Id, string Name, string Kind, string DevicePath, string PcPath, string State);

    private readonly AppPaths _paths;
    private readonly string _deviceId;
    private readonly TextBlock _connection = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ListView _list = new() { BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent };
    private readonly Button _new = new() { Content = "New job…", Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _edit = new() { Content = "Edit…", Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _run = new() { Content = "Run jobs now", Margin = new Thickness(0, 0, 8, 0), ToolTip = "Ask the device to run its jobs at its next check-in (within about a minute)" };
    private readonly DispatcherTimer _timer;

    private DeviceJobsWindow(AppPaths paths, DeviceRecord device)
    {
        _paths = paths;
        _deviceId = device.Id;
        Title = $"Jobs on {device.Name}";
        Width = 880;
        Height = 460;
        MinWidth = 640;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var view = new GridView();
        foreach (var (header, property, width) in new[] { ("Job", "Name", 120), ("Kind", "Kind", 150), ("Folder on the device", "DevicePath", 180), ("Folder on this PC", "PcPath", 175), ("State", "State", 165) })
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(property));
            text.SetBinding(ToolTipProperty, new Binding(property));
            text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            view.Columns.Add(new GridViewColumn { Header = header, Width = width, CellTemplate = new DataTemplate { VisualTree = text } });
        }
        _list.View = view;
        _list.MouseDoubleClick += (_, _) => { if (_edit.IsEnabled) Edit(_list.SelectedItem as Row); };

        var remove = new Button { Content = "Remove job", Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 80 };
        _new.SetResourceReference(StyleProperty, "PrimaryButton");
        foreach (var b in new[] { _edit, _run, remove, close }) b.SetResourceReference(StyleProperty, "SoftButton");
        _new.Click += (_, _) => Edit(null);
        _edit.Click += (_, _) => { if (_list.SelectedItem is Row r) Edit(r); else ThemedBox.Show(this, "Select a job first.", Title); };
        _run.Click += (_, _) => Run();
        remove.Click += (_, _) => Remove();

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, -8, -8) };
        foreach (var b in new[] { _new, _edit, _run, remove, close }) { b.Margin = new Thickness(0, 0, 8, 8); buttons.Children.Add(b); }
        var top = new StackPanel();
        top.Children.Add(_connection);
        _note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _note.Text = "A new or changed job runs as soon as the device picks it up. After that it follows the schedule set in the device's agent " +
                     "(\"Run jobs now\" runs them in between). Files that a job replaces or deletes are kept: on the PC in the device's backup folder (_ssync\\Recycle), " +
                     "on the device in the agent's Recycle folder. Jobs made on the device are listed too: Edit… changes their options.";

        var card = new Border { Child = _list };
        card.SetResourceReference(StyleProperty, "Card");
        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(_note, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(buttons);
        root.Children.Add(_note);
        root.Children.Add(card);
        Content = root;

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    public static void Show(Window owner, AppPaths paths, DeviceRecord device) => new DeviceJobsWindow(paths, device) { Owner = owner }.ShowDialog();

    public static string KindText(string type) => type switch
    {
        PcJob.ToDevice => "One-way sync: PC → device",
        PcJob.TwoWay => "Two-way sync",
        _ => "Backup: device → PC",
    };

    /// <summary>Why jobs can't be set up on this device right now, or null.</summary>
    private static string? NotReady(DeviceRecord d, DeviceStatus? s)
    {
        if (s is null) return $"'{d.Name}' hasn't checked in yet. Open its agent and make sure it is running and on this network.";
        if (!DeviceMonitor.IsOnline(s, DateTime.UtcNow)) return $"'{d.Name}' isn't connected right now (last seen {s.SeenUtc.ToLocalTime():g}).";
        if (s.AllowPcJobs) return null;
        return ReceiverConfig.IsMobile(d.Platform)
            ? "Jobs can't be set up from the PC for phones and tablets yet; choose what to back up in the app on the device."
            : $"'{d.Name}' doesn't accept jobs from this PC yet. In its agent, tick \"Let the SyncSamurai Pro PC set up jobs on this computer\" and save. (The agent needs to be version 7.1 or later.)";
    }

    private DeviceRecord? Device() => ReceiverConfig.Load(_paths).Devices.FirstOrDefault(d => d.Id == _deviceId);

    private void Refresh()
    {
        if (Device() is not { } d) { Close(); return; }
        var s = DeviceMonitor.Load(_paths, d.Id);
        string? why = NotReady(d, s);
        _connection.Text = why ?? $"'{d.Name}' is connected and accepts jobs.";
        _connection.SetResourceReference(TextBlock.ForegroundProperty, why is null ? "OkBrush" : "ConflictBrush");
        _new.IsEnabled = _edit.IsEnabled = _run.IsEnabled = why is null;

        var rows = d.Jobs.Select(j => new Row(j.Id, j.Name, KindText(j.Type), j.DevicePath,
            j.Type == PcJob.Backup ? "(the device's backup folder)" : j.PcPath, StateText(s, j.Id))).ToList();
        rows.AddRange((s?.LocalJobs ?? new()).Select(j => new Row("", j.Name, "Backup, made on the device", j.Path, "(the device's backup folder)",
            d.Changes.Any(c => c.Name == j.Name) ? "your changes are waiting for the device" : j.Settings.Enabled ? "set up on the device" : "paused")));
        if (_list.ItemsSource is List<Row> old && old.SequenceEqual(rows)) return;
        var selected = _list.SelectedItem as Row;
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(r => r.Id == selected?.Id && r.Name == selected?.Name);
    }

    private static string StateText(DeviceStatus? s, string jobId) => s?.PcJobs.FirstOrDefault(x => x.Id == jobId) switch
    {
        { State: "ready" } => "set up on the device",
        { State: "declined" } => "deleted on the device",
        { } x => x.Message,
        null => "waiting for the device to pick it up",
    };

    private void Edit(Row? row)
    {
        if (Device() is not { } d) return;
        if (row is { Id: "" }) { LocalJobEditor.Edit(this, _paths, d.Id, row.Name); Refresh(); return; }
        var status = DeviceMonitor.Load(_paths, d.Id);
        var existing = row is null ? null : d.Jobs.FirstOrDefault(j => j.Id == row.Id);
        if (row is not null && existing is null) return;
        if (DeviceJobEditor.Show(this, _paths, d, status?.Places ?? new(), existing) is not { } job) return;
        // A job the device's user deleted comes back only as a new one, which they see arrive.
        if (existing is not null && status?.PcJobs.Any(x => x.Id == job.Id && x.State == "declined") == true) job.Id = Guid.NewGuid().ToString("N");
        ReceiverConfig.Update(_paths, c =>
        {
            if (c.Devices.FirstOrDefault(x => x.Id == _deviceId) is not { } device) return;
            int at = existing is null ? -1 : device.Jobs.FindIndex(j => j.Id == existing.Id);
            if (at < 0) device.Jobs.Add(job); else device.Jobs[at] = job;
        });
        Refresh();
    }

    private void Run()
    {
        var s = DeviceMonitor.Load(_paths, _deviceId);
        if (s is { AllowRequests: false })
        {
            ThemedBox.Show(this, "The device doesn't accept \"run now\" requests from this PC. Turn that on in its agent.", Title);
            return;
        }
        DeviceMonitor.RequestBackup(_paths, _deviceId);
        ThemedBox.Show(this, "Asked the device to run its jobs. It starts at its next check-in; the Device Monitor shows its progress.", Title);
    }

    private void Remove()
    {
        if (_list.SelectedItem is not Row r) { ThemedBox.Show(this, "Select a job first.", Title); return; }
        if (r.Id.Length == 0) { ThemedBox.Show(this, "This job was made on the device; delete it there. Edit… can switch it off from here.", Title); return; }
        if (ThemedBox.Show(this, $"Remove the job '{r.Name}'? The device drops it at its next check-in.\n\nThe files stay where they are, on both sides.",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        ReceiverConfig.Update(_paths, c => c.Devices.FirstOrDefault(d => d.Id == _deviceId)?.Jobs.RemoveAll(j => j.Id == r.Id));
        Refresh();
    }
}

/// <summary>Name, kind and the two folders of one job for a paired computer.</summary>
internal sealed class DeviceJobEditor : Window
{
    private readonly TextBox _name = new() { Margin = new Thickness(0, 4, 0, 12) };
    private readonly RadioButton _backup = Choice("Backup: device → PC");
    private readonly RadioButton _toDevice = Choice("One-way sync: PC → device");
    private readonly RadioButton _twoWay = Choice("Two-way sync: both ways");
    private readonly ComboBox _devicePath = new() { IsEditable = true, Margin = new Thickness(0, 4, 0, 10) };
    private readonly TextBox _pcPath = new() { Margin = new Thickness(0, 0, 6, 0) };
    private readonly StackPanel _pcSide = new() { Margin = new Thickness(0, 0, 0, 10) };
    private readonly CheckBox _mirror = new();
    private readonly TextBlock _mirrorText = new() { TextWrapping = TextWrapping.Wrap };
    private PcJobRecord? _result;

    private static RadioButton Choice(string text) => new() { GroupName = "kind", Content = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };

    private DeviceJobEditor(AppPaths paths, DeviceRecord device, List<DevicePlace> places, PcJobRecord? job)
    {
        Title = job is null ? "New job" : "Edit job";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        panel.Children.Add(Heading("Job name"));
        panel.Children.Add(_name);
        panel.Children.Add(Heading("Kind of job"));
        panel.Children.Add(_backup);
        panel.Children.Add(Hint("Copies the device's folder into its backup folder on this PC. Nothing on the device is changed."));
        panel.Children.Add(_toDevice);
        panel.Children.Add(Hint("Copies a folder of this PC to the device. Changes made on the device to those files are replaced."));
        panel.Children.Add(_twoWay);
        panel.Children.Add(Hint("New and changed files go both ways. A file changed on both sides is kept twice."));

        var h = Heading($"Folder on {device.Name}");
        h.Margin = new Thickness(0, 14, 0, 0);
        panel.Children.Add(h);
        foreach (var p in places) _devicePath.Items.Add(p.Path);
        panel.Children.Add(_devicePath);

        _pcSide.Children.Add(Heading("Folder on this PC"));
        var browse = new Button { Content = "Browse…" };
        browse.SetResourceReference(StyleProperty, "SoftButton");
        browse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Folder on this PC" };
            if (Infrastructure.FolderThere.Now(_pcPath.Text)) dlg.InitialDirectory = _pcPath.Text;
            if (dlg.ShowDialog(this) == true) _pcPath.Text = dlg.FolderName;
        };
        var line = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        line.Children.Add(browse);
        line.Children.Add(_pcPath);
        _pcSide.Children.Add(line);
        panel.Children.Add(_pcSide);

        _mirror.Content = _mirrorText;
        panel.Children.Add(_mirror);

        panel.Children.Add(Buttons(paths, device, job));
        Content = panel;

        _name.Text = job?.Name ?? "";
        _devicePath.Text = job?.DevicePath ?? "";
        _pcPath.Text = job?.PcPath ?? "";
        foreach (var r in new[] { _backup, _toDevice, _twoWay }) r.Checked += (_, _) => KindChanged();
        (job?.Type switch { PcJob.ToDevice => _toDevice, PcJob.TwoWay => _twoWay, _ => _backup }).IsChecked = true;
        _mirror.IsChecked = job?.MirrorDeletes ?? false;
        Loaded += (_, _) => _name.Focus();
    }

    private StackPanel Buttons(AppPaths paths, DeviceRecord device, PcJobRecord? job)
    {
        var save = new Button { Content = "Save job", IsDefault = true, MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        cancel.SetResourceReference(StyleProperty, "SoftButton");
        save.Click += (_, _) =>
        {
            var made = new PcJobRecord
            {
                Name = _name.Text,
                Type = _twoWay.IsChecked == true ? PcJob.TwoWay : _toDevice.IsChecked == true ? PcJob.ToDevice : PcJob.Backup,
                DevicePath = _devicePath.Text,
                PcPath = _pcPath.Text,
                MirrorDeletes = _mirror.IsChecked == true,
            };
            if (job is not null) made.Id = job.Id;
            if (made.Problem(device.Jobs, paths) is { } why) { ThemedBox.Show(this, why, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (made.Type != PcJob.Backup && !System.IO.Directory.Exists(made.PcPath))
            {
                if (made.Type == PcJob.ToDevice) { ThemedBox.Show(this, "That folder doesn't exist on this PC.", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                try { System.IO.Directory.CreateDirectory(made.PcPath); }
                catch (Exception ex) { ThemedBox.Show(this, $"The folder couldn't be created: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            }
            _result = made;
            DialogResult = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        return buttons;
    }

    public static PcJobRecord? Show(Window owner, AppPaths paths, DeviceRecord device, List<DevicePlace> places, PcJobRecord? job)
    {
        var w = new DeviceJobEditor(paths, device, places, job) { Owner = owner };
        return w.ShowDialog() == true ? w._result : null;
    }

    private void KindChanged()
    {
        _pcSide.Visibility = _backup.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        _mirrorText.Text = _backup.IsChecked == true ? "Also remove from the backup what was deleted on the device (kept in Recycle)"
            : _toDevice.IsChecked == true ? "Also delete on the device what was deleted on this PC (only files this job copied there; kept in Recycle)"
            : "Deletions go both ways too (deleted files are kept in Recycle)";
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold };

    private static TextBlock Hint(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(20, 1, 0, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return t;
    }
}
