using System.Windows;
using System.Windows.Controls;
using SyncSamurai.Core;
using SyncSamurai.Protocol;
using SyncSamurai.Receiver;

namespace SyncSamurai.App.Views;

/// <summary>
/// The settings of a job that was made on a paired computer itself. What is saved here waits on this PC until the
/// computer next checks in; its name, folder and extra targets are changed on the computer.
/// </summary>
internal sealed class LocalJobEditor : Window
{
    private static readonly string[] Units = ["", "none", "seconds", "minutes", "hours", "days", "weekly", "biweekly", "monthly", "yearly"];
    private static readonly string[] UnitNames = ["as set on the computer for all jobs", "no repeating", "every … seconds", "every … minutes",
        "every … hours", "every … days", "weekly", "every two weeks", "monthly", "yearly"];

    private readonly CheckBox _enabled = new() { Content = "Back this up" };
    private readonly CheckBox _mirror = new() { Content = "Also remove from the backup what was deleted on the computer (kept in Recycle)" };
    private readonly TextBox _exclude = new() { Margin = new Thickness(0, 4, 0, 12) };
    private readonly ComboBox _unit = new() { ItemsSource = UnitNames, MinWidth = 260 };
    private readonly TextBox _every = new() { Width = 80, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _ownSpeed = new() { Content = "Own speed limit (KB/s, 0 = none):", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _speed = new() { Width = 100, Margin = new Thickness(8, 0, 0, 0) };
    private readonly ComboBox _watch = new() { ItemsSource = new[] { "as set on the computer for all jobs", "yes", "no" }, MinWidth = 260 };
    private readonly CheckBox _byItself = new() { Content = "Run this job by itself (its agent must be running)", FontWeight = FontWeights.SemiBold };
    private readonly TextBox _times = new() { Width = 240, Margin = new Thickness(8, 0, 0, 0) };
    private readonly List<CheckBox> _days = Week.Select(d => new CheckBox { Content = d.ToString()[..3], Tag = d, Margin = new Thickness(0, 0, 12, 0) }).ToList();
    private readonly TextBox _quiet = Small();
    private readonly CheckBox _onConnect = new() { Content = "When the folder and the PC become available" };
    private readonly CheckBox _onStart = new() { Content = "When the agent starts (at sign-in), after", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _startDelay = Small();
    private readonly CheckBox _onSignOut = new() { Content = "When the user signs out or shuts down" };
    private readonly TextBox _wait = Small();
    private readonly TextBox _limit = Small();
    /// <summary>Null from an agent too old to have these choices: they are not offered then.</summary>
    private readonly JobAuto? _auto;
    private DeviceJobSettings? _result;

    private static readonly DayOfWeek[] Week = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];
    private static TextBox Small() => new() { Width = 70, Margin = new Thickness(8, 0, 8, 0) };

    private LocalJobEditor(DeviceRecord device, LocalJob job, DeviceJobSettings s)
    {
        Title = $"Options of “{job.Name}” on {device.Name}";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        _enabled.IsChecked = s.Enabled;
        _mirror.IsChecked = s.MirrorDeletes;
        _exclude.Text = string.Join(", ", s.Exclude);
        _unit.SelectedIndex = Math.Max(0, Array.IndexOf(Units, s.ScheduleUnit));
        _every.Text = Math.Max(1, s.ScheduleEvery).ToString();
        _ownSpeed.IsChecked = s.SpeedLimitKBps is not null;
        _speed.Text = (s.SpeedLimitKBps ?? 0).ToString();
        _watch.SelectedIndex = s.WatchChanges is { } w ? (w ? 1 : 2) : 0;
        void Shown()
        {
            _every.Visibility = _unit.SelectedIndex is >= 2 and <= 5 ? Visibility.Visible : Visibility.Collapsed;
            _speed.IsEnabled = _ownSpeed.IsChecked == true;
        }
        _unit.SelectionChanged += (_, _) => Shown();
        _ownSpeed.Click += (_, _) => Shown();
        Shown();

        _auto = s.Auto;
        var a = JobAuto.Clean(s.Auto);
        _byItself.IsChecked = !a.Off;
        _times.Text = string.Join(", ", a.DailyTimes);
        foreach (var d in _days) d.IsChecked = a.Days.Count == 0 || a.Days.Contains((DayOfWeek)d.Tag);
        _quiet.Text = (a.ChangeDelaySeconds > 0 ? a.ChangeDelaySeconds : JobAuto.DefaultChangeDelaySeconds).ToString();
        _onConnect.IsChecked = a.OnConnect;
        _onStart.IsChecked = a.OnStart;
        _startDelay.Text = (a.OnStart ? a.StartDelaySeconds : 60).ToString();
        _onSignOut.IsChecked = a.OnSignOut;
        _wait.Text = a.WaitBeforeSyncSeconds.ToString();
        _limit.Text = a.MaxChangePercent.ToString();

        static StackPanel Row(params UIElement[] items)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
            foreach (var i in items) row.Children.Add(i);
            return row;
        }
        static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold };
        var folder = new TextBlock { Text = $"Folder on {device.Name}: {job.Path}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        folder.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        cancel.SetResourceReference(StyleProperty, "SoftButton");
        save.Click += (_, _) => Save();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);

        static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
        var dayRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var d in _days) dayRow.Children.Add(d);
        var triggers = new StackPanel { Margin = new Thickness(22, 4, 0, 0) };
        foreach (var c in new UIElement[] { Row(Label("Repeat"), Spaced(_unit), _every), Row(Label("At (24-hour, e.g. 02:00, 13:30)"), _times), dayRow,
                     Row(Label("When files change"), Spaced(_watch)), Row(Label("after things have been quiet for"), _quiet, Label("seconds")),
                     _onConnect, Row(_onStart, _startDelay, Label("seconds")), _onSignOut })
            triggers.Children.Add(c);
        static UIElement Spaced(FrameworkElement e) { e.Margin = new Thickness(8, 0, 0, 0); return e; }
        if (_auto is null)
        {
            // An older agent: only the schedule and "when files change" can be set from here.
            foreach (var c in new UIElement[] { _times, _quiet, _onConnect, _onStart, _startDelay, _onSignOut, _wait, _limit, _byItself }) c.IsEnabled = false;
            foreach (var d in _days) d.IsEnabled = false;
        }
        else
        {
            _byItself.Click += (_, _) => triggers.IsEnabled = _byItself.IsChecked == true;
            triggers.IsEnabled = !a.Off;
        }

        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        foreach (var c in new UIElement[] { folder, _enabled, _mirror, Heading("Leave out (for example *.tmp, Cache/)"), _exclude,
                     Heading("Auto start"), _byItself, triggers, Heading("Advanced auto options"),
                     Row(Label("Wait"), _wait, Label("seconds after listing the files, then list again")),
                     Row(Label("No automatic backup if changed files are more than"), _limit, Label("% (0 = never stop)")),
                     Heading("Speed"), Row(_ownSpeed, _speed), buttons })
            panel.Children.Add(c);
        _enabled.Margin = new Thickness(0, 0, 0, 6);
        _mirror.Margin = new Thickness(0, 0, 0, 12);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private void Save()
    {
        string unit = Units[Math.Max(0, _unit.SelectedIndex)];
        int every = 0, speed = 0;
        if (_unit.SelectedIndex is >= 2 and <= 5 && (!int.TryParse(_every.Text, out every) || every < 1))
        {
            ThemedBox.Show(this, "Type how often, as a whole number.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_ownSpeed.IsChecked == true && (!int.TryParse(_speed.Text, out speed) || speed < 0))
        {
            ThemedBox.Show(this, "Type the speed limit in KB/s, as a whole number.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        JobAuto? auto = null;
        if (_auto is not null)
        {
            var at = (_times.Text ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (at.FirstOrDefault(t => JobAuto.ParseTime(t) is null) is { } wrong)
            {
                ThemedBox.Show(this, $"\"{wrong}\" isn't a time. Use 24-hour times such as 02:00 or 13:30.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var picked = _days.Where(d => d.IsChecked == true).Select(d => (DayOfWeek)d.Tag).ToList();
            if (at.Count > 0 && picked.Count == 0)
            {
                ThemedBox.Show(this, "Tick at least one day for the times.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            int quiet = 0, delay = 0, wait = 0, limit = 0;
            foreach (var (box, set) in new (TextBox, Action<int>)[] { (_quiet, v => quiet = v), (_startDelay, v => delay = v), (_wait, v => wait = v), (_limit, v => limit = v) })
            {
                if (!int.TryParse(box.Text, out int v) || v < 0)
                {
                    ThemedBox.Show(this, "Type the seconds and percentages as whole numbers.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                set(v);
            }
            auto = JobAuto.Clean(new JobAuto
            {
                Off = _byItself.IsChecked != true,
                DailyTimes = at,
                Days = picked.Count == Week.Length ? new() : picked,
                ChangeDelaySeconds = quiet == JobAuto.DefaultChangeDelaySeconds ? 0 : quiet,
                OnConnect = _onConnect.IsChecked == true,
                OnStart = _onStart.IsChecked == true,
                StartDelaySeconds = _onStart.IsChecked == true ? delay : 0,
                OnSignOut = _onSignOut.IsChecked == true,
                WaitBeforeSyncSeconds = wait,
                MaxChangePercent = limit,
            });
        }
        _result = new DeviceJobSettings(_enabled.IsChecked == true, _mirror.IsChecked == true,
            (_exclude.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            unit, every, _ownSpeed.IsChecked == true ? speed : null, _watch.SelectedIndex switch { 1 => true, 2 => false, _ => null }, auto);
        DialogResult = true;
    }

    /// <summary>Why this computer's own jobs can't be changed from here right now, or null.</summary>
    public static string? WhyNot(DeviceRecord device, DeviceStatus? s)
    {
        if (ReceiverConfig.IsMobile(device.Platform)) return "Jobs of phones and tablets are changed in the app on the device.";
        if (s is null || !DeviceMonitor.IsOnline(s, DateTime.UtcNow)) return $"'{device.Name}' isn't connected right now.";
        return s.AllowPcJobs ? null
            : $"'{device.Name}' doesn't let this PC change its jobs yet. In its agent, under Settings, tick \"Let the SyncSamurai Pro PC set up jobs on this computer\" and save.";
    }

    /// <summary>Shows one job made on a computer and keeps what is saved until the computer takes it.</summary>
    public static void Edit(Window owner, AppPaths paths, string deviceId, string name)
    {
        if (ReceiverConfig.Load(paths).Devices.FirstOrDefault(d => d.Id == deviceId) is not { } device) return;
        var status = DeviceMonitor.Load(paths, deviceId);
        if (WhyNot(device, status) is { } why) { ThemedBox.Show(owner, why, "Job options"); return; }
        if (status!.LocalJobs.FirstOrDefault(j => j.Name == name) is not { } job)
        {
            ThemedBox.Show(owner, $"'{device.Name}' hasn't sent the settings of '{name}'. Its agent needs to be version 1.2.5 or later.", "Job options");
            return;
        }
        var now = device.Changes.LastOrDefault(c => c.Name == name)?.Settings ?? job.Settings;
        var editor = new LocalJobEditor(device, job, now) { Owner = owner };
        if (editor.ShowDialog() != true || editor._result is not { } made) return;
        ReceiverConfig.Update(paths, c =>
        {
            if (c.Devices.FirstOrDefault(d => d.Id == deviceId) is not { } d) return;
            d.Changes.RemoveAll(x => x.Name == name);
            d.Changes.Add(new JobChange(Guid.NewGuid().ToString("N"), name, made));
        });
    }
}
