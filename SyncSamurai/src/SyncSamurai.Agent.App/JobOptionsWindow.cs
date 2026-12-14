using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SyncSamurai.Protocol;

namespace SyncSamurai.AgentApp;

/// <summary>The settings of one job, when adding it and later. Anything left "as for all jobs" follows the agent's Settings.</summary>
public sealed class JobOptionsWindow : Window
{
    private static readonly string[] Units = ["", .. SettingsWindow.Units];
    private static readonly string[] After = ["", .. SettingsWindow.After];
    private static readonly DayOfWeek[] Week = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    private JobOptionsWindow(AgentState state, Resource job, bool adding)
    {
        Title = adding ? $"New job — {App.Name}" : $"Options of “{job.Name}” — {App.Name}";
        Icon = App.Icon();
        Width = 660;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        bool fromPc = job.Type.Length > 0;
        var auto = job.Auto ?? new();
        var name = new TextBox { Text = job.Name };
        var enabled = new CheckBox { Content = "Back this up", IsChecked = job.Enabled };
        var mirror = new CheckBox { Content = "Mirror deletes: files deleted here move to the PC's Recycle folder", IsChecked = job.MirrorDeletes, IsEnabled = !fromPc };
        var exclude = new TextBox { Text = string.Join(", ", job.Exclude), Watermark = "for example *.tmp, Cache/" };

        // ---------- auto start ----------
        var byItself = new CheckBox { Content = "Run this job by itself (the agent must be running)", IsChecked = !auto.Off, FontWeight = FontWeight.SemiBold };
        var unit = Combo(Array.IndexOf(Units, job.ScheduleUnit),
            [$"as for all jobs ({SettingsWindow.Describe(state.ScheduleUnit, state.ScheduleEvery)})", "no repeating", .. SettingsWindow.UnitNames.Skip(1)]);
        var every = Number(Math.Max(1, job.ScheduleEvery), 1, 86400, 1);
        bool Counted() => unit.SelectedIndex >= 2 && unit.SelectedIndex <= 5;
        unit.SelectionChanged += (_, _) => every.IsVisible = Counted();
        every.IsVisible = Counted();

        var times = new TextBox { Text = string.Join(", ", auto.DailyTimes), Watermark = "24-hour times, for example 02:00, 13:30", Width = 320 };
        var days = Week.Select(d => new CheckBox
        {
            Content = d.ToString()[..3], Tag = d, Margin = new Thickness(0, 0, 12, 0),
            IsChecked = auto.Days.Count == 0 || auto.Days.Contains(d),
        }).ToList();
        var dayRow = new WrapPanel();
        dayRow.Children.AddRange(days);

        var watch = Combo(job.WatchChanges is { } w ? (w ? 1 : 2) : 0, [$"as for all jobs ({(state.WatchChanges ? "yes" : "no")})", "yes", "no"]);
        var quiet = Number(auto.ChangeDelaySeconds > 0 ? auto.ChangeDelaySeconds : JobAuto.DefaultChangeDelaySeconds, 1, 86400, 5);
        var onConnect = new CheckBox { Content = "When the folder and the PC become available (drive plugged in, PC back on the network)", IsChecked = auto.OnConnect };
        var onStart = new CheckBox { Content = "When the agent starts (at sign-in), after", IsChecked = auto.OnStart };
        var startDelay = Number(auto.OnStart ? auto.StartDelaySeconds : 60, 0, 86400, 10);
        var onSignOut = new CheckBox { Content = "When I sign out or shut down (the computer waits until the backup finishes)", IsChecked = auto.OnSignOut };
        var settle = Number(auto.WaitBeforeSyncSeconds, 0, 3600, 5);
        var limit = Number(auto.MaxChangePercent, 0, 100, 5);

        var triggers = new StackPanel
        {
            Margin = new Thickness(22, 0, 0, 0), Spacing = 8,
            Children =
            {
                Row(Label("Repeat"), unit, every),
                Row(Label("At"), times), dayRow,
                Note("A time the computer slept through, or when the PC was away, is made up as soon as possible."),
                Row(Label("When files change"), watch), Row(Label("after things have been quiet for"), quiet, Label("seconds")),
                onConnect,
                Row(onStart, startDelay, Label("seconds")),
                onSignOut,
                Note("Signing out is noticed only while this program runs by the clock."),
            },
        };
        byItself.IsCheckedChanged += (_, _) => triggers.IsEnabled = byItself.IsChecked == true;
        triggers.IsEnabled = byItself.IsChecked == true;

        // ---------- the rest ----------
        var ownSpeed = new CheckBox { Content = "Own speed limit (KB/s, 0 = none)", IsChecked = job.SpeedLimitKBps is not null };
        var speed = Number(job.SpeedLimitKBps ?? state.SpeedLimitKBps, 0, 10_000_000, 100);
        speed.IsEnabled = ownSpeed.IsChecked == true;
        ownSpeed.IsCheckedChanged += (_, _) => speed.IsEnabled = ownSpeed.IsChecked == true;
        var after = Combo(Array.IndexOf(After, job.AfterBackup),
            [$"as for all jobs ({SettingsWindow.AfterNames[Math.Max(0, Array.IndexOf(SettingsWindow.After, state.AfterBackup))]})", .. SettingsWindow.AfterNames]);

        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        var save = new Button { Content = adding ? "Add job" : "Save", MinWidth = 90, IsDefault = true, Classes = { "primary" } };
        save.Click += async (_, _) =>
        {
            var at = (times.Text ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (at.FirstOrDefault(t => JobAuto.ParseTime(t) is null) is { } wrong)
            {
                await Dialogs.Message(this, $"“{wrong}” isn't a time. Use 24-hour times such as 02:00 or 13:30.");
                return;
            }
            var picked = days.Where(d => d.IsChecked == true).Select(d => (DayOfWeek)d.Tag!).ToList();
            if (at.Count > 0 && picked.Count == 0) { await Dialogs.Message(this, "Tick at least one day for the times."); return; }
            if (adding && (name.Text ?? "").Trim() is var typed && (typed.Length == 0
                || state.Resources.Any(r => r.Name.Equals(typed, StringComparison.OrdinalIgnoreCase))))
            {
                await Dialogs.Message(this, "Give the job a name that no other job has.");
                return;
            }
            string then = After[Math.Max(0, after.SelectedIndex)];
            if (then is "shutdown" or "restart" && then != job.AfterBackup && !state.SkipPowerIfSignedIn
                && !await Dialogs.Confirm(this, "The computer will shut down or restart after this job finishes cleanly, even while you are using it (after a two-minute warning). Unsaved work in other programs would be lost. Continue?", "Continue")) return;
            if (adding) job.Name = name.Text!.Trim();
            job.Enabled = enabled.IsChecked == true;
            job.MirrorDeletes = mirror.IsChecked == true;
            job.Exclude = (exclude.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            job.ScheduleUnit = Units[Math.Max(0, unit.SelectedIndex)];
            job.ScheduleEvery = Counted() ? (int)(every.Value ?? 1) : 0;
            job.SpeedLimitKBps = ownSpeed.IsChecked == true ? (int)(speed.Value ?? 0) : null;
            job.WatchChanges = watch.SelectedIndex switch { 1 => true, 2 => false, _ => null };
            job.AfterBackup = then;
            job.Auto = JobAuto.Clean(new JobAuto
            {
                Off = byItself.IsChecked != true,
                DailyTimes = at,
                Days = picked.Count == Week.Length ? new() : picked,
                ChangeDelaySeconds = (int)(quiet.Value ?? 0) is var q && q != JobAuto.DefaultChangeDelaySeconds ? q : 0,
                OnConnect = onConnect.IsChecked == true,
                OnStart = onStart.IsChecked == true,
                StartDelaySeconds = onStart.IsChecked == true ? (int)(startDelay.Value ?? 0) : 0,
                OnSignOut = onSignOut.IsChecked == true,
                WaitBeforeSyncSeconds = (int)(settle.Value ?? 0),
                MaxChangePercent = (int)(limit.Value ?? 0),
            });
            Close(true);
        };

        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = job.Path, TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
        if (adding) panel.Children.AddRange(new Control[] { Head("Name on the PC"), name });
        panel.Children.AddRange(new Control[] { enabled, mirror, Head("Leave out"), exclude, Head("Auto start"), byItself, triggers });
        if (!fromPc)
            panel.Children.AddRange(new Control[]
            {
                Head("Advanced auto options"),
                Row(Label("Wait"), settle, Label("seconds after listing the files, then list again")),
                Row(Label("No automatic backup if changed files are more than"), limit, Label("% (0 = never stop)")),
                Note("A backup you start by hand copies anyway."),
            });
        panel.Children.AddRange(new Control[] { Head("Speed"), Row(ownSpeed, speed), Head("When this job's backup finishes"), after });
        if (fromPc) panel.Children.Add(Note("This job was set up on the PC: its folder, kind and deleting are changed there."));
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(18, 8, 18, 14), Children = { cancel, save },
        };
        DockPanel.SetDock(buttons, Dock.Bottom);
        Content = new DockPanel { Children = { buttons, Scroll.Around(panel, 560) } };
    }

    private static TextBlock Head(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
    private static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "caption" } };
    private static ComboBox Combo(int selected, string[] items) => new() { ItemsSource = items, SelectedIndex = Math.Max(0, selected), MinWidth = 260 };
    private static NumericUpDown Number(int value, int min, int max, int step) =>
        new() { Minimum = min, Maximum = max, Increment = step, FormatString = "0", Value = Math.Clamp(value, min, max), Width = 130 };
    private static WrapPanel Row(params Control[] items)
    {
        var p = new WrapPanel();
        foreach (var item in items)
        {
            item.Margin = new Thickness(0, 0, 8, 0);
            p.Children.Add(item);
        }
        return p;
    }

    /// <summary>Changes <paramref name="job"/> and says true when Save was pressed.</summary>
    /// <param name="adding">A new job: it is named here too.</param>
    public static Task<bool> Ask(Window owner, AgentState state, Resource job, bool adding = false) =>
        new JobOptionsWindow(state, job, adding).ShowDialog<bool>(owner);
}
