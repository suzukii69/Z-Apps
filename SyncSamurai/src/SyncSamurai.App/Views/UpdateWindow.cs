using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.ViewModels;

namespace SyncSamurai.App.Views;

/// <summary>Preferences → Check for updates: manual check, the update location, and the automatic-update choices.</summary>
public sealed class UpdateWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly TextBox _source = new() { MinWidth = 330 };
    private readonly CheckBox _auto = new() { Content = "Check for updates automatically (about once a day)", Margin = new Thickness(0, 10, 0, 4) };
    private readonly CheckBox _autoInstall = new() { Content = "Also install them automatically, only when no job is running", Margin = new Thickness(18, 0, 0, 10) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock _notes = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
    private readonly ProgressBar _bar = new() { Height = 8, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed, Maximum = 1 };
    private readonly Button _check = new() { Content = "Check now", MinWidth = 110 };
    private readonly Button _install = new() { Content = "Download and install", MinWidth = 150, Visibility = Visibility.Collapsed };
    private readonly Button _skip = new() { Content = "Skip this version", MinWidth = 120, Visibility = Visibility.Collapsed };
    private UpdateInfo? _found;
    private bool _busy;

    private UpdateWindow(MainViewModel vm, UpdateInfo? preset)
    {
        _vm = vm;
        Title = "Updates";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Updates", FontSize = 15, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = $"You have SyncSamurai Pro v{Updater.Display(Updater.Current)}.", Margin = new Thickness(0, 4, 0, 10) });

        panel.Children.Add(new TextBlock { Text = "Where updates come from", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        var row = new DockPanel();
        var browse = new Button { Content = "Browse…", MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
        browse.SetResourceReference(StyleProperty, "SoftButton");
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(_source);
        panel.Children.Add(row);
        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
            Text = "An https:// address, or a folder or network share, that holds the newest SyncSamurai-Setup file " +
                   "(and its latest.json, which tools\\Build-Dist.ps1 creates next to every setup). " +
                   "The libraries and .NET are inside every setup, so installing an update refreshes them too."
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(hint);

        panel.Children.Add(_auto);
        panel.Children.Add(_autoInstall);
        panel.Children.Add(_status);
        panel.Children.Add(_notes);
        panel.Children.Add(_bar);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var b in new[] { _check, _install, _skip }) { b.Margin = new Thickness(8, 0, 0, 0); b.SetResourceReference(StyleProperty, "SoftButton"); buttons.Children.Add(b); }
        _install.SetResourceReference(StyleProperty, "PrimaryButton");
        var done = new Button { Content = "Close", MinWidth = 80, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        done.SetResourceReference(StyleProperty, "SoftButton");
        done.Click += (_, _) => Close();
        buttons.Children.Add(done);
        panel.Children.Add(buttons);
        Content = panel;

        var s = vm.Settings;
        _source.Text = s.UpdateSource;
        _auto.IsChecked = s.AutoCheckUpdates;
        _autoInstall.IsChecked = s.AutoInstallUpdates;
        _autoInstall.IsEnabled = s.AutoCheckUpdates;
        _auto.Click += (_, _) => { _autoInstall.IsEnabled = _auto.IsChecked == true; Save(); };
        _autoInstall.Click += (_, _) => Save();
        _source.LostFocus += (_, _) => Save();
        browse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder that holds the SyncSamurai Pro setup files" };
            if (dlg.ShowDialog(this) == true) { _source.Text = dlg.FolderName; Save(); }
        };
        _check.Click += async (_, _) => await CheckAsync();
        _install.Click += async (_, _) => await InstallAsync();
        _skip.Click += (_, _) =>
        {
            if (_found is null) return;
            _vm.Settings.SkippedVersion = _found.Text;
            _vm.SaveUpdateSettings();
            SetStatus($"v{_found.Text} will be skipped. Newer versions will still be offered.");
            ShowFound(null);
        };
        Closed += (_, _) => Save();

        if (preset is not null) { _found = preset; ShowFound(preset); }
        else SetStatus(s.UpdateSource.Length == 0 ? "Choose where updates come from, then click Check now." : "Click Check now to look for a newer version.");
    }

    public static void Show(Window? owner, MainViewModel vm, UpdateInfo? found = null)
    {
        new UpdateWindow(vm, found) { Owner = owner }.ShowDialog();
    }

    private void Save()
    {
        var s = _vm.Settings;
        s.UpdateSource = _source.Text.Trim();
        s.AutoCheckUpdates = _auto.IsChecked == true;
        s.AutoInstallUpdates = _autoInstall.IsChecked == true && s.AutoCheckUpdates;
        _vm.SaveUpdateSettings();
    }

    private void SetStatus(string text) => _status.Text = text;

    private void ShowFound(UpdateInfo? info)
    {
        _found = info;
        _install.Visibility = _skip.Visibility = info is null ? Visibility.Collapsed : Visibility.Visible;
        _notes.Visibility = info is null || info.Notes.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (info is null) return;
        SetStatus($"SyncSamurai Pro v{info.Text} is available.");
        _notes.Text = "What's new:\n" + info.Notes;
    }

    private async Task CheckAsync()
    {
        if (_busy) return;
        Save();
        _busy = true; _check.IsEnabled = false; ShowFound(null);
        SetStatus("Looking for updates…");
        try
        {
            var info = await Updater.CheckAsync(_vm.Settings.UpdateSource);
            _vm.Settings.LastUpdateCheckUtc = DateTime.UtcNow;
            _vm.SaveUpdateSettings();
            if (info is null) SetStatus("You have the newest version.");
            else ShowFound(info);
        }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally { _busy = false; _check.IsEnabled = true; }
    }

    private async Task InstallAsync()
    {
        if (_busy || _found is null) return;
        if (_vm.IsAnythingRunning &&
            ThemedBox.Show(this, "A job is running right now. Installing the update stops it (what was already copied is kept and the rest is picked up on the next run).\n\nInstall anyway?",
                "SyncSamurai Pro", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _busy = true; _check.IsEnabled = _install.IsEnabled = _skip.IsEnabled = false;
        _bar.Visibility = Visibility.Visible; _bar.Value = 0;
        SetStatus($"Getting v{_found.Text}…");
        try
        {
            string path = await Updater.FetchAsync(_found, new Progress<double>(p => _bar.Value = p));
            SetStatus("Installing: SyncSamurai Pro will close and reopen by itself, with all your settings kept.");
            Updater.StartSetup(path);
        }
        catch (Exception ex)
        {
            SetStatus("The update wasn't installed: " + ex.Message);
            _busy = false; _check.IsEnabled = _install.IsEnabled = _skip.IsEnabled = true; _bar.Visibility = Visibility.Collapsed;
        }
    }
}

/// <summary>The automatic part: a check shortly after start-up and then about once a day, never while the user isn't looking.</summary>
public static class AutoUpdate
{
    public static void Start(MainWindow window, MainViewModel vm)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(45) };
        timer.Tick += async (_, _) => await Tick(window, vm);
        timer.Start();
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };   // let the window settle first
        first.Tick += async (_, _) => { first.Stop(); await Tick(window, vm); };
        first.Start();
    }

    private static bool _asking;

    private static async Task Tick(MainWindow window, MainViewModel vm)
    {
        var s = vm.Settings;
        if (!s.AutoCheckUpdates || s.UpdateSource.Length == 0 || _asking) return;
        if (DateTime.UtcNow - s.LastUpdateCheckUtc < TimeSpan.FromHours(20)) return;
        try
        {
            var info = await Updater.CheckAsync(s.UpdateSource);
            s.LastUpdateCheckUtc = DateTime.UtcNow;
            vm.SaveUpdateSettings();
            if (info is null || info.Text == s.SkippedVersion) return;
            if (s.AutoInstallUpdates && vm.NothingRunning)
            {
                string path = await Updater.FetchAsync(info, null);
                if (vm.NothingRunning) { Updater.StartSetup(path); return; }   // a job started meanwhile: ask instead
            }
            if (!window.IsVisible)
            {
                // Sitting in the tray: a quiet balloon, not a window in the user's face.
                vm.Announce("SyncSamurai Pro update", $"v{info.Text} is available. Open SyncSamurai Pro and choose Preferences > Check for updates.");
                return;
            }
            _asking = true;
            UpdateWindow.Show(window, vm, info);
        }
        catch { /* no network or location unreachable: try again at the next tick */ }
        finally { _asking = false; }
    }
}
