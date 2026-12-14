using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace SyncSamurai.AgentApp;

/// <summary>The agent's Settings: one section each, saved on its own, as in the PC app.</summary>
public sealed class SettingsWindow : Window
{
    private static readonly string[] Notify = { "all", "problems", "never" };
    internal static readonly string[] Units = { "none", "seconds", "minutes", "hours", "days", "weekly", "biweekly", "monthly", "yearly" };
    internal static readonly string[] UnitNames = { "only when I click", "every … seconds", "every … minutes", "every … hours", "every … days", "weekly", "every two weeks", "monthly", "yearly" };
    internal static readonly string[] After = { "none", "shutdown", "restart" };
    internal static readonly string[] AfterNames = { "leave the computer on", "shut the computer down", "restart the computer" };

    /// <summary>A schedule in words, for example "every 6 hours".</summary>
    internal static string Describe(string unit, int every) => Array.IndexOf(Units, unit) switch
    {
        >= 1 and <= 4 => every == 1 ? "every " + unit[..^1] : $"every {every} {unit}",
        var i => UnitNames[Math.Max(0, i)],
    };

    private readonly MainWindow _main;
    private readonly App _app;
    private readonly AgentLink _link;
    private AgentState _s;
    private readonly Dictionary<string, Expander> _sections = new();
    private readonly StackPanel _panel = new() { Margin = new Thickness(16), Spacing = 10 };

    public SettingsWindow(MainWindow main, App app, AgentState state)
    {
        _main = main;
        _app = app;
        _link = app.Link;
        _s = state;
        Title = $"{App.Name} Settings  (v{App.Version})";
        Icon = App.Icon();
        Width = 620;
        Height = 660;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Scroll.Around(_panel, 560);
        Notifications();
        Options();
        Startup();
        Connection();
        _ = SavedJobsSection();
        Uninstall();
    }

    public void Expand(string? name)
    {
        if (name is null || !_sections.TryGetValue(name, out var e)) return;
        foreach (var other in _sections.Values) other.IsExpanded = other == e;
        e.BringIntoView();
    }

    // ---------- building blocks ----------

    private StackPanel Section(string name, string title)
    {
        var body = new StackPanel { Spacing = 8 };
        var header = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold };
        header[!TextBlock.ForegroundProperty] = header.GetResourceObservable("Info").ToBinding();
        var e = new Expander { Header = header, Content = body };
        _sections[name] = e;
        _panel.Children.Add(e);
        return body;
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private static TextBlock Caption(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "caption" } };
    private static ComboBox Combo(int selected, params string[] items) => new() { ItemsSource = items, SelectedIndex = Math.Max(0, selected), MinWidth = 260 };
    private static StackPanel Row(params Control[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        p.Children.AddRange(items);
        return p;
    }
    private static Button Btn(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text };
        if (primary) b.Classes.Add("primary");
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A Save button that stays quiet until <paramref name="dirty"/>, then calls for attention.</summary>
    private static Button SaveButton(Func<bool> dirty, Func<Task> save, params Control[] watched)
    {
        var b = new Button { Content = "Save", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Right };
        void Refresh() => MainWindow.Attention(b, dirty(), "Save");
        foreach (var c in watched)
            c.PropertyChanged += (_, e) =>
            {
                if (e.Property.Name is "SelectedIndex" or "IsChecked" or "Text" or "Value") Refresh();
            };
        b.Click += async (_, _) => { await save(); Refresh(); };
        return b;
    }

    private async Task Reload()
    {
        await _main.Try(async () => _s = await _link.GetAsync<AgentState>("/api/state"));
    }

    // ---------- the sections ----------

    private void Notifications()
    {
        var body = Section("NotifySection", "Notifications and Logs");
        var level = Combo(Array.IndexOf(Notify, _s.Notify), "after every run that changed something", "only when something needs my attention", "never");
        var tip = new CheckBox { Content = "Show a notice when the agent starts", IsChecked = _s.ShowStartTip };
        var days = new NumericUpDown { Minimum = 1, Maximum = 3650, Increment = 1, FormatString = "0", Value = _s.KeepLogsDays, Width = 130 };
        body.Children.Add(Row(Label("Show a tray notification"), level));
        body.Children.Add(Caption("A bubble by the tray icon, shown when this window is minimized, closed or behind other windows. A warning that the computer is about to shut down is always shown."));
        body.Children.Add(tip);
        body.Children.Add(Row(Label("Keep run logs for"), days, Label("days")));
        body.Children.Add(Row(Btn("Show a sample notice", () => _app.Bubble(App.Name, "This is how a notice from the agent looks."))));
        body.Children.Add(SaveButton(
            () => Notify[level.SelectedIndex] != _s.Notify || tip.IsChecked != _s.ShowStartTip || (int)(days.Value ?? 60) != _s.KeepLogsDays,
            async () =>
            {
                await _main.Try(() => _link.PostAsync("/api/notifications", new { notify = Notify[level.SelectedIndex], keepLogsDays = (int)(days.Value ?? 60), showStartTip = tip.IsChecked == true }));
                await Reload();
            }, level, tip, days));
    }

    private void Options()
    {
        var body = Section("OptionsSection", "Defaults for all jobs");
        body.Children.Add(Caption("Every job uses these unless you give it its own: right-click the job, then Options."));
        var unit = Combo(Array.IndexOf(Units, _s.ScheduleUnit), UnitNames);
        var every = new NumericUpDown { Minimum = 1, Maximum = 86400, Increment = 1, FormatString = "0", Value = Math.Max(1, _s.ScheduleEvery), Width = 130 };
        unit.SelectionChanged += (_, _) => every.IsVisible = unit.SelectedIndex is >= 1 and <= 4;
        every.IsVisible = unit.SelectedIndex is >= 1 and <= 4;
        var speed = new NumericUpDown { Minimum = 0, Maximum = 10_000_000, Increment = 100, FormatString = "0", Value = _s.SpeedLimitKBps, Width = 150 };
        var watch = new CheckBox { Content = "Also sync automatically when files change", IsChecked = _s.WatchChanges };
        var allow = new CheckBox { Content = "Let the SyncSamurai Pro PC ask this computer to back up", IsChecked = _s.AllowPcRequests };
        var jobs = new CheckBox { Content = "Let the SyncSamurai Pro PC set up jobs on this computer", IsChecked = _s.AllowPcJobs };
        var after = Combo(Array.IndexOf(After, _s.AfterBackup), AfterNames);
        var skip = new CheckBox { Content = "but not while someone is signed in", IsChecked = _s.SkipPowerIfSignedIn };
        body.Children.Add(Row(Label("Back up"), unit, every));
        body.Children.Add(Row(Label("Speed limit"), speed, Label("KB/s (0 = none)")));
        body.Children.Add(watch);
        body.Children.Add(allow);
        body.Children.Add(jobs);
        body.Children.Add(Row(Label("When a backup finishes"), after));
        body.Children.Add(skip);
        body.Children.Add(Caption("Shutting down or restarting happens only after a backup with no errors, two minutes after a warning you can cancel. Programs still open are closed."));
        body.Children.Add(SaveButton(
            () => Units[unit.SelectedIndex] != _s.ScheduleUnit || unit.SelectedIndex is >= 1 and <= 4 && (int)(every.Value ?? 1) != _s.ScheduleEvery
                  || (int)(speed.Value ?? 0) != _s.SpeedLimitKBps || watch.IsChecked != _s.WatchChanges || allow.IsChecked != _s.AllowPcRequests
                  || jobs.IsChecked != _s.AllowPcJobs || After[after.SelectedIndex] != _s.AfterBackup || skip.IsChecked != _s.SkipPowerIfSignedIn,
            async () =>
            {
                if (jobs.IsChecked == true && !_s.AllowPcJobs && !await Dialogs.Confirm(this, $"Whoever uses SyncSamurai Pro on {_s.ServerName} will be able to choose folders on this computer to copy from, copy into and keep in step, and to change the options of jobs made here. Files they replace or delete are kept for 30 days. Allow this?", "Allow")) return;
                if (After[after.SelectedIndex] != "none" && skip.IsChecked != true && !await Dialogs.Confirm(this, "The computer will shut down or restart after every clean backup, even while you are using it (after a two-minute warning). Unsaved work in other programs would be lost. Continue?", "Continue")) return;
                await _main.Try(() => _link.PostAsync("/api/settings", new
                {
                    deviceName = _s.DeviceName, scheduleUnit = Units[unit.SelectedIndex], scheduleEvery = (int)(every.Value ?? 1), speedLimitKBps = (int)(speed.Value ?? 0),
                    afterBackup = After[after.SelectedIndex], skipPowerIfSignedIn = skip.IsChecked == true, watchChanges = watch.IsChecked == true,
                    allowPcRequests = allow.IsChecked == true, allowPcJobs = jobs.IsChecked == true,
                }));
                await Reload();
            }, unit, every, speed, watch, allow, jobs, after, skip));
    }

    private void Startup()
    {
        var body = Section("StartSection", "Start-up");
        var modes = _s.AllUsersStart ? new[] { "off", "signin", "allusers", "boot" } : new[] { "off", "signin", "boot" };
        var names = modes.Select(m => m switch
        {
            "off" => "never: I will start it myself",
            "signin" => "when I sign in to this account",
            "allusers" => "when anyone signs in to this PC (asks for approval)",
            _ => "when the computer starts, even before anyone signs in",
        }).ToArray();
        var mode = Combo(Array.IndexOf(modes, _s.Autostart), names);
        body.Children.Add(Row(Label("Start the agent"), mode));
        body.Children.Add(Caption(_s.Platform == "Windows"
            ? "Starting before anyone signs in asks for administrator approval, then your Windows account password (not the PIN), which Windows itself stores."
            : "Starting before anyone signs in needs your administrator password once: after saving, run the command shown in a terminal."));
        body.Children.Add(SaveButton(() => modes[mode.SelectedIndex] != _s.Autostart, async () =>
        {
            // Windows: done from here, on the desktop, where Windows can show its approval (an agent started with Windows has none).
            await _main.Try(async () =>
            {
                if (!OperatingSystem.IsWindows()) await _link.PostAsync("/api/autostart", new { mode = modes[mode.SelectedIndex], showStartTip = (bool?)null });
                else if (await AgentLink.RunAsync("autostart", modes[mode.SelectedIndex]) is { } problem) throw new InvalidOperationException(problem);
            });
            await Reload();
        }, mode));
    }

    private void Connection()
    {
        var body = Section("ConnectionSection", "Connection to the PC");
        if (!_s.Paired) { body.Children.Add(Label("Not connected yet: use the main window.")); return; }
        var name = new TextBox { Text = _s.DeviceName, Width = 260 };
        body.Children.Add(Label($"Connected to {_s.ServerName} ({_s.Server}), certificate {_s.Fingerprint}."));
        body.Children.Add(Row(Label("Name for this computer"), name));
        body.Children.Add(SaveButton(() => (name.Text ?? "").Trim().Length > 0 && name.Text!.Trim() != _s.DeviceName, async () =>
        {
            await _main.Try(() => _link.PostAsync("/api/settings", new
            {
                deviceName = name.Text, scheduleUnit = _s.ScheduleUnit, scheduleEvery = _s.ScheduleEvery, speedLimitKBps = _s.SpeedLimitKBps,
            }));
            await Reload();
        }, name));
        body.Children.Add(Row(Btn("Disconnect from this PC", async () =>
        {
            if (!await Dialogs.Confirm(this, "Disconnect from this PC? Backups stop until you connect again; the backup on the PC is kept.", "Disconnect")) return;
            if (await _main.Try(() => _link.PostAsync("/api/unpair"))) Close();
        })));
    }

    private async Task SavedJobsSection()
    {
        var body = Section("JobsSection", "Saved jobs");
        body.Children.Add(Caption("Jobs are the folders chosen and the schedule. A saved copy stays in your Documents folder through an uninstall or reinstall. It never holds the pairing secret."));
        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var saved = new List<SavedJob>();
        async Task Load() => await _main.Try(async () =>
        {
            saved = (await _link.GetAsync<SavedJobs>("/api/jobs")).Saved;
            list.ItemsSource = saved.Count == 0 ? new[] { "No saved jobs found" }
                : saved.Select(s => $"{s.SavedAt} — {s.DeviceName}: {string.Join(", ", s.Jobs)}").ToArray();
            list.SelectedIndex = 0;
        });
        SavedJob? Chosen() => list.SelectedIndex >= 0 && list.SelectedIndex < saved.Count ? saved[list.SelectedIndex] : null;
        body.Children.Add(list);
        body.Children.Add(Row(
            Btn("Save my jobs now", async () => { await _main.Try(() => _link.PostAsync("/api/jobs/save")); await Load(); }),
            Btn("Import", async () =>
            {
                if (Chosen() is not { } s || _s.Resources.Count > 0 && !await Dialogs.Confirm(this, $"Replace the jobs set up now with the ones saved {s.SavedAt}?", "Replace them")) return;
                if (await _main.Try(() => _link.PostAsync("/api/jobs/import", new { file = s.File }))) await Dialogs.Message(this, "Jobs imported.");
                await Reload();
            }),
            Btn("Delete copy", async () =>
            {
                if (Chosen() is not { } s || !await Dialogs.Confirm(this, $"Delete the saved copy from {s.SavedAt}? Your current jobs are not affected.", "Delete copy")) return;
                await _main.Try(() => _link.PostAsync("/api/jobs/delete-copy", new { file = s.File }));
                await Load();
            })));
        await Load();
    }

    private void Uninstall()
    {
        var body = Section("UninstallSection", "Uninstall");
        var keep = new RadioButton { GroupName = "un", Content = "Keep my jobs and settings (they are used again if I reinstall)", IsChecked = true };
        var copy = new RadioButton { GroupName = "un", Content = "Save my jobs to my Documents folder, then remove the settings" };
        var remove = new RadioButton { GroupName = "un", Content = "Remove them without a copy" };
        var everyone = new CheckBox { Content = "Also remove the settings of every account on this PC (asks for approval)", IsVisible = _s.AllUsersStart };
        foreach (var c in new Control[] { keep, copy, remove, everyone, Caption("Backups already stored on the PC are never touched.") }) body.Children.Add(c);
        body.Children.Add(Row(Btn("Uninstall now", async () =>
        {
            if (!await Dialogs.Confirm(this, "Uninstall the SyncSamurai Pro agent from this computer?\n\nBackups already stored on the PC are kept.", "Uninstall")) return;
            string how = remove.IsChecked == true ? "remove" : copy.IsChecked == true ? "copy" : "keep";
            if (await _main.Try(() => _link.PostAsync("/api/uninstall", new { settings = how, allAccounts = everyone.IsChecked == true })))
                await Dialogs.Message(this, "The agent is being removed. If Windows asks for approval, choose Yes.");
        }, primary: true)));
    }
}
